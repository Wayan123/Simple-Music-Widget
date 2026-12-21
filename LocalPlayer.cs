using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Threading;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using Windows.Media;

namespace MusicWidget;

/// <summary>
/// Decodes local files and buffered FFmpeg audio through Media Foundation.
/// Gain is applied to decoded samples before shared-mode WASAPI output.
/// </summary>
public sealed class LocalPlayer : IDisposable
{
    private static readonly string[] DirectExtensions =
        [".mp3", ".wav", ".wma", ".m4a", ".aac"];

    public static readonly string[] SupportedExtensions =
    [
        ".mp3", ".wav", ".wma", ".m4a", ".aac", ".flac", ".ogg", ".oga", ".opus",
        ".mp4", ".m4v", ".mov", ".mkv", ".webm", ".avi", ".wmv", ".3gp", ".3g2"
    ];

    public static string OpenDialogFilter =>
        "Media audio/video|*.mp3;*.wav;*.wma;*.m4a;*.aac;*.flac;*.ogg;*.oga;*.opus;*.mp4;*.m4v;*.mov;*.mkv;*.webm;*.avi;*.wmv;*.3gp;*.3g2|" +
        "Audio umum|*.mp3;*.wav;*.flac;*.m4a;*.aac;*.ogg;*.opus;*.wma|" +
        "Video dengan audio|*.mp4;*.m4v;*.mov;*.mkv;*.webm;*.avi;*.wmv;*.3gp;*.3g2|" +
        "Semua file|*.*";

    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private WasapiOut? _player;
    private MediaFoundationReader? _reader;
    private LiveGain? _gain;
    private double _volume = 1;
    private sealed record Source(string Input, string Title, string Artist, bool Remote);
    private Source? _source;
    private TimeSpan _offset;
    private bool _announced;
    private readonly SystemMediaTransportControls _smtc;
    private Process? _ffmpeg;
    private string? _tempMedia;
    private TimeSpan? _sourceDuration;
    private bool _isPlaying;
    private int _sourceGeneration;

    /// <summary>When true, the current track restarts on end instead of advancing.</summary>
    public bool Loop { get; set; }
    internal Equalizer Equalizer { get; set; }

    public bool IsPlaying => _isPlaying;
    public TimeSpan Position => _offset + (_reader?.CurrentTime ?? TimeSpan.Zero);
    internal bool CanSeek => _announced && Duration > TimeSpan.Zero;
    public TimeSpan Duration => _sourceDuration ?? _reader?.TotalTime ?? TimeSpan.Zero;

    public double Volume
    {
        get => _volume;
        set
        {
            _volume = Math.Clamp(value, 0, 2);
            if (_gain is not null) _gain.Target = (float)_volume;
        }
    }

    internal void Seek(TimeSpan position)
    {
        if (!CanSeek) return;
        var relative = position - _offset;
        if (_source != null && (relative < TimeSpan.Zero || _reader == null ||
            _ffmpeg is { HasExited: false } || relative >= _reader.TotalTime))
        {
            _ = ReopenAsync(position);
            return;
        }
        if (_player is null || _reader is null) return;
        _player.PlaybackStopped -= OnPlaybackStopped;
        _player.Stop();
        _reader.CurrentTime = relative;
        _player.PlaybackStopped += OnPlaybackStopped;
        if (_isPlaying) _player.Play();
    }

    private async Task ReopenAsync(TimeSpan position)
    {
        if (_source is not { } source) return;
        _sourceDuration = Duration;
        CloseMedia();
        var generation = _sourceGeneration;
        try
        {
            _offset = position;
            await PlayViaFfmpegAsync(source.Input, source.Title, source.Artist, source.Remote);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
        {
            if (generation != _sourceGeneration) return;
            Stop();
            Failed?.Invoke(ex.Message);
        }
    }

    /// <summary>Raised on the UI thread when a track finishes (and Loop is off).</summary>
    public event Action? Ended;
    public event Action? Opened;
    public event Action? PreviousRequested;

    /// <summary>Raised if decoding or playback fails.</summary>
    public event Action<string>? Failed;

    public LocalPlayer(IntPtr hwnd)
    {
        _smtc = SystemMediaTransportControlsInterop.GetForWindow(hwnd);
        _smtc.IsEnabled = false;
        _smtc.IsPlayEnabled = true;
        _smtc.IsPauseEnabled = true;
        _smtc.IsNextEnabled = true;
        _smtc.IsPreviousEnabled = true;
        _smtc.PlaybackStatus = MediaPlaybackStatus.Closed;
        _smtc.ButtonPressed += OnButtonPressed;
    }

    private void OnPlaybackStopped(object? sender, StoppedEventArgs e)
    {
        if (sender != _player) return;
        if (e.Exception is { } error)
        {
            Stop();
            Failed?.Invoke(error.Message);
            return;
        }
        if (Loop) { Restart(); return; }
        _isPlaying = false;
        _smtc.PlaybackStatus = MediaPlaybackStatus.Stopped;
        Ended?.Invoke();
    }

    public async Task PlayFileAsync(string path)
    {
        if (!File.Exists(path)) throw new FileNotFoundException("File not found", path);

        var title = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);
        if (Equalizer == default && DirectExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase))
        {
            Play(path, title, "Local file");
            return;
        }

        Stop();
        _source = new(path, title, "Local file", false);
        var generation = _sourceGeneration;
        try
        {
            await PlayViaFfmpegAsync(path, title, "Local file", isRemote: false);
        }
        catch (Exception ex) when (generation == _sourceGeneration && Equalizer == default &&
            ex is FileNotFoundException or InvalidOperationException or TimeoutException &&
            SupportedExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase))
        {
            Play(path, title, "Local file");
        }
    }

    public void Play(string path, string? title = null, string? artist = null)
    {
        Stop();
        OpenMedia(path, title ?? Path.GetFileNameWithoutExtension(path), artist ?? "Local file");
    }

    /// <summary>
    /// FFmpeg buffers remote audio locally; the original duration remains authoritative.
    /// </summary>
    public Task PlayStreamAsync(string streamUrl, TimeSpan duration, string title, string artist)
    {
        Stop();
        _sourceDuration = duration;
        _source = new(streamUrl, title, artist, true);
        return PlayViaFfmpegAsync(streamUrl, title, artist, isRemote: true);
    }

    public void TogglePlayPause()
    {
        if (_isPlaying) Pause();
        else PlayCurrent();
    }

    public void Pause()
    {
        if (_player is null && !_announced) return;
        _player?.Pause();
        _isPlaying = false;
        _smtc.PlaybackStatus = MediaPlaybackStatus.Paused;
    }

    public void PlayCurrent()
    {
        if (_player is null && !_announced) return;
        _player?.Play();
        _isPlaying = true;
        _smtc.PlaybackStatus = MediaPlaybackStatus.Playing;
    }

    public void Restart()
    {
        if (CanSeek) Seek(TimeSpan.Zero);
        else if (_source is not null) _ = ReopenAsync(TimeSpan.Zero);
        PlayCurrent();
    }

    public void Stop()
    {
        _isPlaying = _announced = false;
        _source = null;
        _sourceDuration = null;
        CloseMedia();
        _smtc.PlaybackStatus = MediaPlaybackStatus.Stopped;
        _smtc.IsEnabled = false;
    }

    private void CloseMedia()
    {
        _sourceGeneration++;
        _offset = TimeSpan.Zero;
        CloseOutput();
        ReleaseFfmpeg();
    }

    private void CloseOutput()
    {
        if (_player is not null)
        {
            _player.PlaybackStopped -= OnPlaybackStopped;
            _player.Dispose();
            _player = null;
        }
        _gain = null;
        _reader?.Dispose();
        _reader = null;
    }

    private async Task PlayViaFfmpegAsync(string input, string title, string artist, bool isRemote)
    {
        var generation = _sourceGeneration;

        var ffmpeg = YouTubeService.ResolveFfmpeg();
        var temp = Path.Combine(Path.GetTempPath(), "mw_" + Guid.NewGuid().ToString("N") + ".mp3");
        var psi = new ProcessStartInfo
        {
            FileName = ffmpeg,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        foreach (var a in new[] { "-y", "-nostdin", "-hide_banner", "-nostats", "-loglevel", isRemote ? "error" : "info" })
            psi.ArgumentList.Add(a);
        if (_offset > TimeSpan.Zero)
        {
            psi.ArgumentList.Add("-ss");
            psi.ArgumentList.Add(_offset.TotalSeconds.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture));
        }
        foreach (var a in new[] { "-i", input, "-vn", "-map", "0:a:0" }) psi.ArgumentList.Add(a);
        if (Equalizer != default)
        {
            psi.ArgumentList.Add("-af");
            psi.ArgumentList.Add(Equalizer.Filter);
        }
        foreach (var a in new[] { "-c:a", "libmp3lame", "-q:a", "4", temp })
            psi.ArgumentList.Add(a);

        var proc = new Process { StartInfo = psi };
        try
        {
            if (!proc.Start()) throw new InvalidOperationException("ffmpeg failed to start");
        }
        catch (Exception ex)
        {
            proc.Dispose();
            throw new InvalidOperationException("ffmpeg is unavailable for this format", ex);
        }

        _ffmpeg = proc;
        _tempMedia = temp;
        var error = ReadFfmpegOutputAsync(proc.StandardError, generation, isRemote);
        var minBytes = isRemote ? 96 * 1024 : 32 * 1024;
        var started = Stopwatch.StartNew();
        try
        {
            while (generation == _sourceGeneration)
            {
                var exited = proc.HasExited;
                var file = new FileInfo(temp);
                if (exited && (proc.ExitCode != 0 || !file.Exists || file.Length == 0))
                {
                    var (message, rejected) = await error;
                    if (generation != _sourceGeneration) return;
                    if (rejected) throw new StreamRejectedException();
                    throw new InvalidOperationException(message);
                }
                if (exited || (file.Exists && file.Length >= minBytes))
                {
                    OpenMedia(temp, title, artist);
                    return;
                }
                if (started.Elapsed >= TimeSpan.FromSeconds(12))
                    throw new TimeoutException("ffmpeg buffering took too long; try another file or update ffmpeg");
                await Task.Delay(150);
            }
        }
        catch
        {
            if (generation == _sourceGeneration) ReleaseFfmpeg();
            throw;
        }
    }

    private async Task<(string Message, bool Rejected)> ReadFfmpegOutputAsync(StreamReader reader, int generation, bool isRemote)
    {
        var last = "ffmpeg could not read audio from this media";
        var rejected = false;
        using (reader)
        {
            while (await reader.ReadLineAsync() is { } line)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                if (isRemote)
                {
                    // Remote diagnostic lines can contain the entire signed address.
                    rejected |= line.Contains("Server returned 4") || line.Contains("HTTP error 4");
                    continue;
                }
                last = line;
                // Local containers expose their total length in the input header, before encoding.
                const string prefix = "  Duration: ";
                if (generation == _sourceGeneration && line.StartsWith(prefix, StringComparison.Ordinal)
                    && line.IndexOf(',') is var end && end > prefix.Length
                    && TimeSpan.TryParse(line.AsSpan(prefix.Length, end - prefix.Length),
                        System.Globalization.CultureInfo.InvariantCulture, out var duration) && duration > TimeSpan.Zero)
                    _sourceDuration = duration;
            }
        }
        return (last, rejected);
    }

    private void OpenMedia(string path, string title, string artist)
    {
        try
        {
            _reader = new MediaFoundationReader(path);
            _gain = new LiveGain(_reader.ToSampleProvider(), (float)_volume);
            _player = new WasapiOut(AudioClientShareMode.Shared, 60);
            _player.Init(_gain);
            _player.PlaybackStopped += OnPlaybackStopped;
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException
            or NotSupportedException or IOException or ArgumentException)
        {
            CloseOutput();
            throw new InvalidOperationException("Cannot open audio or output device", ex);
        }
        if (_announced)
        {
            if (_isPlaying) _player.Play();
            return;
        }
        _smtc.IsEnabled = true;
        PlayCurrent();

        var updater = _smtc.DisplayUpdater;
        updater.Type = MediaPlaybackType.Music;
        updater.MusicProperties.Title = string.IsNullOrWhiteSpace(title) ? Path.GetFileNameWithoutExtension(path) : title;
        updater.MusicProperties.Artist = string.IsNullOrWhiteSpace(artist) ? "Music Widget" : artist;
        updater.Update();
        var generation = _sourceGeneration;
        _dispatcher.BeginInvoke(() =>
        {
            if (generation != _sourceGeneration) return;
            _announced = true;
            Opened?.Invoke();
        });
    }

    private void ReleaseFfmpeg()
    {
        if (_ffmpeg is null) return;
        var proc = _ffmpeg;
        var path = _tempMedia!;
        _ffmpeg = null;
        _tempMedia = null;
        _ = CleanupAsync(proc, path);
    }

    private static async Task CleanupAsync(Process proc, string path)
    {
        using (proc)
        {
            try
            {
                if (!proc.HasExited)
                {
                    proc.Kill();
                    await proc.WaitForExitAsync().ConfigureAwait(false);
                }
            }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception ex) { Trace.WriteLine(ex.Message); }
        }
        try { File.Delete(path); }
        catch (IOException ex) { Trace.WriteLine(ex.Message); }
        catch (UnauthorizedAccessException ex) { Trace.WriteLine(ex.Message); }
    }

    private void OnButtonPressed(SystemMediaTransportControls sender,
                                 SystemMediaTransportControlsButtonPressedEventArgs args)
    {
        var generation = _sourceGeneration;
        var button = args.Button;
        System.Windows.Application.Current?.Dispatcher.InvokeAsync(() =>
        {
            if (generation != _sourceGeneration || _player is null) return;
            switch (button)
            {
                case SystemMediaTransportControlsButton.Play:
                    PlayCurrent();
                    break;
                case SystemMediaTransportControlsButton.Pause:
                    Pause();
                    break;
                case SystemMediaTransportControlsButton.Next:
                    Ended?.Invoke();
                    break;
                case SystemMediaTransportControlsButton.Previous:
                    PreviousRequested?.Invoke();
                    break;
            }
        });
    }

    public void Dispose()
    {
        _smtc.ButtonPressed -= OnButtonPressed;
        Stop();
    }
}
