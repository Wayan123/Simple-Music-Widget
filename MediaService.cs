using System;
using System.Diagnostics;
using System.IO;
using System.Windows.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using Windows.Media.Control;
using Windows.Storage.Streams;
using GSMTCSM = Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager;
using GSMTCS = Windows.Media.Control.GlobalSystemMediaTransportControlsSession;

namespace MusicWidget;

/// <summary>Immutable snapshot of the currently playing media across the whole system.</summary>
public record MediaSnapshot(
    string Title,
    string Artist,
    string SourceApp,
    bool IsPlaying,
    bool HasSession,
    BitmapImage? Thumbnail,
    TimeSpan Position,
    TimeSpan Duration);

/// <summary>
/// Wraps Windows System Media Transport Controls (SMTC). One service that surfaces
/// whatever app the user is most likely controlling (browser/YouTube, Spotify, etc.).
/// </summary>
public sealed class MediaService : IDisposable
{
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private GSMTCSM? _manager;
    private GSMTCS? _session;
    private int _revision;
    private bool _disposed;
    private MediaSnapshot? _metadata;
    private PlaybackTimeline _timeline = new();

    public event Action<MediaSnapshot>? Changed;

    public async Task InitializeAsync()
    {
        var manager = await GSMTCSM.RequestAsync();
        if (_disposed) return;
        _manager = manager;
        manager.CurrentSessionChanged += OnSessionChanged;
        HookCurrentSession();
    }

    private void OnSessionChanged(GSMTCSM sender, CurrentSessionChangedEventArgs args) =>
        _dispatcher.InvokeAsync(HookCurrentSession);

    private void DetachSession()
    {
        if (_session is null) return;
        _session.MediaPropertiesChanged -= OnMetadataChanged;
        _session.PlaybackInfoChanged -= OnPlaybackChanged;
        _session.TimelinePropertiesChanged -= OnTimelineChanged;
        _timeline = new PlaybackTimeline();
        CanSeek = false;
        _session = null;
        _metadata = null;
    }

    private void HookCurrentSession()
    {
        if (_disposed) return;
        DetachSession();
        _revision++;
        _session = _manager?.GetCurrentSession();
        if (_session is null)
        {
            Changed?.Invoke(new MediaSnapshot("", "", "", false, false, null, TimeSpan.Zero, TimeSpan.Zero));
            return;
        }

        _session.MediaPropertiesChanged += OnMetadataChanged;
        _session.PlaybackInfoChanged += OnPlaybackChanged;
        _session.TimelinePropertiesChanged += OnTimelineChanged;
        _ = RefreshMetadataAsync(_session);
    }

    private void OnMetadataChanged(GSMTCS sender, MediaPropertiesChangedEventArgs args) =>
        _dispatcher.InvokeAsync(() => RefreshMetadataAsync(sender));

    private void OnPlaybackChanged(GSMTCS sender, PlaybackInfoChangedEventArgs args) =>
        _dispatcher.InvokeAsync(() =>
        {
            if (sender == _session) PublishPlayback();
        });

    private void OnTimelineChanged(GSMTCS sender, TimelinePropertiesChangedEventArgs args) =>
        _dispatcher.InvokeAsync(() =>
        {
            if (sender == _session) PublishPlayback();
        });
    private async Task RefreshMetadataAsync(GSMTCS session)
    {
        if (session != _session) return;
        var revision = ++_revision;
        string source = "";
        GlobalSystemMediaTransportControlsSessionMediaProperties? props = null;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                source = FriendlyName(session.SourceAppUserModelId);
                props = await session.TryGetMediaPropertiesAsync();
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"SMTC metadata unavailable: {ex.GetType().Name}");
            }
            if (revision != _revision) return;
            if (!string.IsNullOrWhiteSpace(props?.Title) || attempt == 2) break;
            // Some publishers signal the track change before populating the new title.
            await Task.Delay(250);
            if (revision != _revision) return;
        }

        var title = string.IsNullOrWhiteSpace(props?.Title) ? props?.Subtitle : props.Title;
        var artist = string.IsNullOrWhiteSpace(props?.Artist) ? props?.AlbumArtist : props.Artist;
        _metadata = new MediaSnapshot(title ?? "", artist ?? "", source, false, true, null, TimeSpan.Zero, TimeSpan.Zero);
        PublishPlayback();
        var art = await ToBitmapAsync(props?.Thumbnail);
        if (revision != _revision || art is null) return;
        _metadata = _metadata with { Thumbnail = art };
        PublishPlayback();
    }

    private void PublishPlayback()
    {
        if (_metadata is null) return;
        var timeline = PollTimeline();
        Changed?.Invoke(timeline is null ? _metadata : _metadata with
        {
            IsPlaying = timeline.Value.IsPlaying,
            Position = timeline.Value.Position,
            Duration = timeline.Value.Duration
        });
    }

    private static async Task<BitmapImage?> ToBitmapAsync(IRandomAccessStreamReference? thumbRef)
    {
        if (thumbRef is null) return null;
        try
        {
            using var stream = await thumbRef.OpenReadAsync();
            if (stream.Size == 0) return null;
            using var input = stream.AsStreamForRead();
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = 192;
            bmp.StreamSource = input;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch { return null; }
    }

    private static string FriendlyName(string? aumid)
    {
        if (string.IsNullOrWhiteSpace(aumid)) return "Music";
        var lower = aumid.ToLowerInvariant();
        if (lower.Contains("chrome")) return "Chrome";
        if (lower.Contains("msedge") || lower.Contains("edge")) return "Edge";
        if (lower.Contains("firefox")) return "Firefox";
        if (lower.Contains("spotify")) return "Spotify";
        if (lower.Contains("brave")) return "Brave";
        // Strip exe/packaged suffixes for a clean label.
        var name = aumid.Split('!')[0].Split('\\')[^1];
        return name.Replace(".exe", "", StringComparison.OrdinalIgnoreCase);
    }

    public async Task PlayPauseAsync() { if (_session is not null) try { await _session.TryTogglePlayPauseAsync(); } catch { } }
    public async Task NextAsync() { if (_session is not null) try { await _session.TrySkipNextAsync(); } catch { } }
    public async Task PreviousAsync() { if (_session is not null) try { await _session.TrySkipPreviousAsync(); } catch { } }

    internal bool CanSeek { get; private set; }
    internal int Revision => _revision;

    internal async Task SeekAsync(TimeSpan position)
    {
        if (_session is not { } session || !CanSeek) return;
        try
        {
            var timeline = session.GetTimelineProperties();
            var target = timeline.StartTime + position;
            if (timeline.MaxSeekTime > timeline.MinSeekTime)
                target = TimeSpan.FromTicks(Math.Clamp(target.Ticks, timeline.MinSeekTime.Ticks, timeline.MaxSeekTime.Ticks));
            await session.TryChangePlaybackPositionAsync(target.Ticks);
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException or UnauthorizedAccessException)
        {
            Trace.WriteLine($"Media session rejected seek: {ex.GetType().Name}");
        }
    }

    public (bool IsPlaying, TimeSpan Position, TimeSpan Duration)? PollTimeline()
    {
        if (_session is null) return null;
        try
        {
            var info = _session.GetPlaybackInfo();
            CanSeek = info.Controls.IsPlaybackPositionEnabled;
            var playing = info.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
            try
            {
                var tl = _session.GetTimelineProperties();
                var duration = tl.EndTime - tl.StartTime;
                var seconds = _timeline.Position((tl.Position - tl.StartTime).TotalSeconds, duration.TotalSeconds,
                    playing, info.PlaybackRate ?? 1, tl.LastUpdatedTime, DateTimeOffset.UtcNow,
                    Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency);
                return (playing, TimeSpan.FromSeconds(seconds), duration);
            }
            catch { return (playing, TimeSpan.Zero, TimeSpan.Zero); }
        }
        catch { return null; }
    }

    public void Dispose()
    {
        _disposed = true;
        _revision++;
        if (_manager is not null) _manager.CurrentSessionChanged -= OnSessionChanged;
        _manager = null;
        DetachSession();
        Changed = null;
    }
}
