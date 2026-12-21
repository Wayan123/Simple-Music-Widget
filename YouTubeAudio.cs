using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace MusicWidget;

// Signed playback URLs belong to one window and must never enter played history.
internal sealed class YouTubeAudio(string id, string url, TimeSpan duration)
{
    private readonly long _created = Stopwatch.GetTimestamp();
    public string Id { get; } = id;
    public string Url { get; } = url;
    public TimeSpan Duration { get; } = duration;
    public bool Fresh => Stopwatch.GetElapsedTime(_created) < TimeSpan.FromMinutes(10);
}

internal sealed class StreamRejectedException() : InvalidOperationException("The audio stream is no longer available.") { }

internal sealed class YouTubeLookahead
{
    private YouTubeAudio? _last;
    private Pending? _next;

    private sealed record Pending(string Id, CancellationTokenSource Cancellation, Task<YouTubeAudio?> Result);

    public void CancelNext()
    {
        if (_next is not { } next) return;
        _next = null;
        next.Cancellation.Cancel();
        next.Cancellation.Dispose();
    }

    public void Prepare(string id)
    {
        CancelNext();
        if (_last?.Id == id && _last.Fresh) return;
        var cancellation = new CancellationTokenSource();
        _next = new Pending(id, cancellation, PrepareAsync(id, cancellation.Token));
    }

    private static async Task<YouTubeAudio?> PrepareAsync(string id, CancellationToken token)
    {
        try { return await YouTubeService.ResolveDirectAsync(id, token); }
        catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException or IOException or TimeoutException)
        {
            // A failed prediction must not skip a track or change what is playing.
            return null;
        }
    }

    public async Task<YouTubeAudio?> TakeAsync(string id, CancellationToken token)
    {
        if (_next is { } next && next.Id == id)
        {
            _next = null;
            using var cancellation = next.Cancellation;
            using var registration = token.Register(cancellation.Cancel);
            var audio = await next.Result;
            token.ThrowIfCancellationRequested();
            if (audio is null || audio.Fresh) return audio;
        }
        else CancelNext();
        if (_last?.Id == id && _last.Fresh) return _last;
        return await YouTubeService.ResolveDirectAsync(id, token);
    }

    public void Remember(YouTubeAudio? audio) => _last = audio;
}
