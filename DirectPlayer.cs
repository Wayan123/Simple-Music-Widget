using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace MusicWidget;

internal enum DirectKind { VLC, mpv }
internal enum Transport { Toggle, Next, Previous, Seek }
internal readonly record struct PlayerCommand(Transport Action, double Seconds);

internal abstract class DirectPlayer : IDisposable
{
    private readonly Process _process = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Queue<PlayerCommand> _commands = new();
    private readonly SemaphoreSlim _wake = new(0, 1);
    protected readonly ProcessStartInfo StartInfo;
    internal int ProcessId => _process.Id;

    protected DirectPlayer(DirectKind kind)
    {
        var name = kind.ToString().ToLowerInvariant() + ".exe";
        StartInfo = new ProcessStartInfo(FindExecutable(name)) { UseShellExecute = false, CreateNoWindow = true };
    }

    private static string FindExecutable(string name)
    {
        foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            using var key = hive.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\App Paths\" + name);
            if (key?.GetValue(null) is string path && Path.IsPathFullyQualified(path) && File.Exists(path)) return path;
        }
        foreach (var entry in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            var dir = entry.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(dir)) continue;
            var path = Path.Combine(dir, name);
            if (File.Exists(path)) return path;
        }
        throw new FileNotFoundException($"{name} was not found in Windows App Paths or PATH");
    }

    internal static DirectPlayer Start(DirectKind kind, string[] files)
    {
        DirectPlayer player = kind == DirectKind.VLC ? new VlcPlayer() : new MpvPlayer();
        try
        {
            foreach (var path in files) player.StartInfo.ArgumentList.Add(Path.GetFullPath(path));
            player._process.StartInfo = player.StartInfo;
            if (!player._process.Start()) throw new InvalidOperationException($"Cannot launch {kind}");
            return player;
        }
        catch
        {
            player.Dispose();
            throw;
        }
    }


    internal void Send(Transport command, double seconds = 0)
    {
        _commands.Enqueue(new(command, seconds));
        if (_wake.CurrentCount == 0) _wake.Release();
    }

    // One dispatcher-owned loop serializes commands and reads. Never repeat a toggle on timeout.
    internal async Task MonitorAsync(Action<MediaSnapshot> render)
    {
        var token = _lifetime.Token;
        var startup = Stopwatch.StartNew();
        var connected = false;
        try
        {
            while (!token.IsCancellationRequested && !_process.HasExited)
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromSeconds(connected ? 3 : 10));
                MediaSnapshot? snapshot;
                try
                {
                    PlayerCommand? command = connected && _commands.TryDequeue(out var pending) ? pending : null;
                    snapshot = await ExchangeAsync(command, deadline.Token);
                }
                catch (HttpRequestException ex) when (!connected && ex.InnerException is SocketException && startup.Elapsed.TotalSeconds < 10)
                {
                    await Task.Delay(120, token);
                    continue;
                }
                if (token.IsCancellationRequested) return;
                if (snapshot is not null)
                {
                    connected = true;
                    render(snapshot);
                }
                else if (!connected && startup.Elapsed.TotalSeconds > 12)
                    throw new TimeoutException("Player did not open the media");
                if (_commands.Count == 0 || !connected) await _wake.WaitAsync(250, token);
            }
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException or ObjectDisposedException)
        {
            if (!token.IsCancellationRequested && !_process.HasExited)
            {
                // The IPC endpoint can close just before Windows signals process exit.
                await Task.WhenAny(_process.WaitForExitAsync(token), Task.Delay(350, token));
                if (!token.IsCancellationRequested && !_process.HasExited) throw;
            }
        }
    }

    protected abstract Task<MediaSnapshot?> ExchangeAsync(PlayerCommand? command, CancellationToken token);
    protected abstract void Disconnect();

    protected static string Title(string? title, string? filename)
    {
        if (!string.IsNullOrWhiteSpace(title) && !string.Equals(title, filename, StringComparison.OrdinalIgnoreCase)) return title;
        var stem = Path.GetFileNameWithoutExtension(filename);
        return string.IsNullOrWhiteSpace(stem) ? title ?? "" : stem;
    }

    public void Dispose()
    {
        _lifetime.Cancel();
        Disconnect();
        try
        {
            if (!_process.HasExited) _process.Kill();
        }
        catch (InvalidOperationException) { }
        catch (Win32Exception ex) { Trace.WriteLine(ex.Message); }
        _process.Dispose();
        _lifetime.Dispose();
        _wake.Dispose();
    }
}

internal sealed class VlcPlayer : DirectPlayer
{
    private readonly HttpClient _client;
    private double _duration;

    internal VlcPlayer() : base(DirectKind.VLC)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        _client = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
        {
            BaseAddress = new Uri($"http://127.0.0.1:{port}/requests/"),
            MaxResponseContentBufferSize = 1024 * 1024
        };
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.ASCII.GetBytes(":" + password)));
        foreach (var arg in new[] { "--ignore-config", "--no-one-instance", "--no-media-library", "--no-qt-recentplay",
            "--no-qt-privacy-ask", "--play-and-exit", "--extraintf=http", "--http-host=127.0.0.1",
            $"--http-port={port}", "--http-password=" + password })
            StartInfo.ArgumentList.Add(arg);
    }

    protected override async Task<MediaSnapshot?> ExchangeAsync(PlayerCommand? command, CancellationToken token)
    {
        var path = command?.Action switch
        {
            // VLC parses decimal seconds as separate time components, but accepts fractional percentages.
            Transport.Seek when _duration > 0 => FormattableString.Invariant($"status.json?command=seek&val={100 * command.Value.Seconds / _duration:0.####}%25"),
            Transport.Toggle => "status.json?command=pl_pause",
            Transport.Next => "status.json?command=pl_next",
            Transport.Previous => "status.json?command=pl_previous",
            _ => "status.json"
        };
        using var json = JsonDocument.Parse(await _client.GetByteArrayAsync(path, token).ConfigureAwait(false));
        var data = json.RootElement;
        var state = data.GetProperty("state").GetString();
        if (state is not ("playing" or "paused")) return null;
        string? title = null, artist = null, filename = null;
        if (data.TryGetProperty("information", out var info) && info.TryGetProperty("category", out var category)
            && category.TryGetProperty("meta", out var meta))
        {
            if (meta.TryGetProperty("title", out var t)) title = t.GetString();
            if (meta.TryGetProperty("filename", out var f)) filename = f.GetString();
            if (meta.TryGetProperty("artist", out var a)) artist = a.GetString();
        }
        _duration = Math.Max(0, data.GetProperty("length").GetDouble());
        var elapsed = _duration * data.GetProperty("position").GetDouble();
        return new MediaSnapshot(Title(title, filename), artist ?? "", "VLC", state == "playing", true, null,
            TimeSpan.FromSeconds(elapsed), TimeSpan.FromSeconds(_duration));
    }

    protected override void Disconnect() => _client.Dispose();
}
