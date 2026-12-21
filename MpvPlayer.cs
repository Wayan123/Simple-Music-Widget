using System;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace MusicWidget;

internal sealed class MpvPlayer : DirectPlayer
{
    private readonly NamedPipeClientStream _pipe;
    private StreamReader? _reader;
    private int _requestId;

    internal MpvPlayer() : base(DirectKind.mpv)
    {
        var name = "MusicWidget-" + Guid.NewGuid().ToString("N");
        _pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        foreach (var arg in new[] { "--no-config", "--no-resume-playback", "--force-window=yes", "--no-terminal",
            @"--input-ipc-server=\\.\pipe\" + name, "--" }) StartInfo.ArgumentList.Add(arg);
    }

    protected override async Task<MediaSnapshot?> ExchangeAsync(PlayerCommand? command, CancellationToken token)
    {
        if (_reader is null)
        {
            await _pipe.ConnectAsync(9000, token).ConfigureAwait(false);
            _reader = new StreamReader(_pipe, Encoding.UTF8, false, 4096, leaveOpen: true);
        }
        if (command is { } pending)
        {
            var action = pending.Action switch
            {
                Transport.Seek => new[] { "seek", pending.Seconds.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture), "absolute+exact" },
                Transport.Toggle => new[] { "cycle", "pause" },
                Transport.Next => new[] { "playlist-next", "force" },
                _ => new[] { "playlist-prev", "weak" }
            };
            await RequestAsync(action, token).ConfigureAwait(false);
        }

        var index = await GetAsync("playlist-pos", token).ConfigureAwait(false);
        if (index.ValueKind != JsonValueKind.Number || index.GetInt32() < 0) return null;
        var filename = await GetAsync("filename", token).ConfigureAwait(false);
        if (filename.ValueKind != JsonValueKind.String) return null;
        var tags = await GetAsync("metadata", token).ConfigureAwait(false);
        string? title = null, artist = null;
        if (tags.ValueKind == JsonValueKind.Object)
        {
            foreach (var tag in tags.EnumerateObject())
            {
                if (tag.Value.ValueKind != JsonValueKind.String) continue;
                if (tag.Name.Equals("title", StringComparison.OrdinalIgnoreCase)) title = tag.Value.GetString();
                if (tag.Name.Equals("artist", StringComparison.OrdinalIgnoreCase)) artist = tag.Value.GetString();
            }
        }
        var paused = await GetAsync("pause", token).ConfigureAwait(false);
        var length = await GetAsync("duration", token).ConfigureAwait(false);
        var time = await GetAsync("time-pos", token).ConfigureAwait(false);
        var last = await GetAsync("playlist-pos", token).ConfigureAwait(false);
        if (last.ValueKind != JsonValueKind.Number || last.GetInt32() != index.GetInt32() || time.ValueKind != JsonValueKind.Number)
            return null;
        return new MediaSnapshot(Title(title, filename.GetString()), artist ?? "", "mpv",
            paused.ValueKind == JsonValueKind.False, true, null, TimeSpan.FromSeconds(time.GetDouble()),
            length.ValueKind == JsonValueKind.Number ? TimeSpan.FromSeconds(length.GetDouble()) : TimeSpan.Zero);
    }

    private Task<JsonElement> GetAsync(string property, CancellationToken token) =>
        RequestAsync(["get_property", property], token);

    private async Task<JsonElement> RequestAsync(string[] command, CancellationToken token)
    {
        var id = ++_requestId;
        var message = JsonSerializer.Serialize(new { command, request_id = id }) + "\n";
        await _pipe.WriteAsync(Encoding.UTF8.GetBytes(message), token).ConfigureAwait(false);
        while (await _reader!.ReadLineAsync(token).ConfigureAwait(false) is { } line)
        {
            using var document = JsonDocument.Parse(line);
            var response = document.RootElement;
            // mpv interleaves asynchronous property and file events with replies.
            if (!response.TryGetProperty("request_id", out var request) || request.GetInt32() != id) continue;
            return response.TryGetProperty("data", out var data) ? data.Clone() : default;
        }
        throw new EndOfStreamException("mpv closed its control pipe");
    }

    protected override void Disconnect()
    {
        _pipe.Dispose();
        _reader?.Dispose();
    }
}
