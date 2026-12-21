using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Media;
using Windows.Media;

namespace MusicWidget;

/// <summary>
/// Plays local media and YouTube streams through WPF MediaPlayer. Unsupported or
/// video-container files are bridged through ffmpeg into a temporary MP3 so the
/// widget can play broad audio/video extensions without showing video UI.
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

    private MediaPlayer? _player;
    private double _volume = 1;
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
    public TimeSpan Position => _player?.Position ?? TimeSpan.Zero;
    // WPF estimates a growing MP3's length from the bytes available when it opens.
    public TimeSpan Duration => _sourceDuration ??
        (_player?.NaturalDuration is { HasTimeSpan: true } duration ? duration.TimeSpan : TimeSpan.Zero);

    public double Volume
    {
        get => _player?.Volume ?? _volume;
        set
        {
            _volume = Math.Clamp(value, 0, 1);
            if (_player is not null) _player.Volume = _volume;
        }
    }

    /// <summary>Raised on the UI thread when a track finishes (and Loop is off).</summary>
    public event Action? Ended;
    public event Action? Opened;
    public event Action? PreviousRequested;

    /// <summary>Raised when WPF MediaPlayer rejects a file or stream.</summary>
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

    private void OnMediaOpened(object? sender, EventArgs e)
    {
        if (sender == _player) Opened?.Invoke();
    }

    private void OnMediaEnded(object? sender, EventArgs e)
    {
        if (sender != _player) return;
        if (Loop) { Restart(); return; }

        _isPlaying = false;
        _smtc.PlaybackStatus = MediaPlaybackStatus.Stopped;
        Ended?.Invoke();
    }

    private void OnMediaFailed(object? sender, ExceptionEventArgs e)
    {
        if (sender != _player) return;
        var message = e.ErrorException?.Message ?? "Media format cannot be played";
        Stop();
        Failed?.Invoke(message);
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
    /// Plays a remote stream URL (e.g. YouTube) reliably: ffmpeg transcodes it to a
    /// growing local file which MediaPlayer plays progressively after a short buffer.
    /// WPF MediaPlayer cannot open googlevideo URLs directly, so ffmpeg is the bridge.
    /// </summary>
    public Task PlayStreamAsync(string streamUrl, TimeSpan duration, string title, string artist)
    {
        Stop();
        _sourceDuration = duration;
        return PlayViaFfmpegAsync(streamUrl, title, artist, isRemote: true);
    }

    public void TogglePlayPause()
    {
        if (_isPlaying) Pause();
        else PlayCurrent();
    }

    public void Pause()
    {
        if (_player is null) return;
        _player.Pause();
        _isPlaying = false;
        _smtc.PlaybackStatus = MediaPlaybackStatus.Paused;
    }

    public void PlayCurrent()
    {
        if (_player is null) return;
        _player.Play();
        _isPlaying = true;
        _smtc.PlaybackStatus = MediaPlaybackStatus.Playing;
    }

    public void Restart()
    {
        if (_player is null) return;
        _player.Position = TimeSpan.Zero;
        PlayCurrent();
    }

    public void Stop()
    {
        _sourceGeneration++;
        _isPlaying = false;
        _sourceDuration = null;
        if (_player is not null)
        {
            _player.MediaOpened -= OnMediaOpened;
            _player.MediaEnded -= OnMediaEnded;
            _player.MediaFailed -= OnMediaFailed;
            _player.Close();
            _player = null;
            _smtc.PlaybackStatus = MediaPlaybackStatus.Stopped;
            _smtc.IsEnabled = false;
        }
        ReleaseFfmpeg();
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

        foreach (var a in new[] { "-y", "-nostdin", "-hide_banner", "-nostats", "-loglevel", isRemote ? "error" : "info", "-i", input,
                                  "-vn", "-map", "0:a:0" })
            psi.ArgumentList.Add(a);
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
        _player = new MediaPlayer { Volume = _volume };
        _player.MediaOpened += OnMediaOpened;
        _player.MediaEnded += OnMediaEnded;
        _player.MediaFailed += OnMediaFailed;
        _player.Open(new Uri(path));
        _smtc.IsEnabled = true;
        PlayCurrent();

        var updater = _smtc.DisplayUpdater;
        updater.Type = MediaPlaybackType.Music;
        updater.MusicProperties.Title = string.IsNullOrWhiteSpace(title) ? Path.GetFileNameWithoutExtension(path) : title;
        updater.MusicProperties.Artist = string.IsNullOrWhiteSpace(artist) ? "Music Widget" : artist;
        updater.Update();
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
