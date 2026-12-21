using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace MusicWidget;

public record YtResult(string Title, string Id, string? ThumbnailUrl = null)
{
    public override string ToString() => Title;
}

public static class YouTubeService
{
    private static string? _ytdlp;
    private static string? _ffmpeg;

    public static string ResolveFfmpeg() => _ffmpeg ??= ResolveTool("ffmpeg.exe");

    private static string ResolveTool(string name)
    {
        foreach (var entry in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            var dir = entry.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(dir)) continue;
            var candidate = Path.Combine(dir, name);
            if (File.Exists(candidate)) return candidate;
        }
        var winget = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft", "WinGet");
        var link = Path.Combine(winget, "Links", name);
        if (File.Exists(link)) return link;
        var packages = Path.Combine(winget, "Packages");
        if (Directory.Exists(packages))
        {
            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (var file in Directory.EnumerateFiles(packages, name, options)) return file;
        }
        throw new FileNotFoundException($"{name} was not found on PATH or in WinGet");
    }

    public static async Task<List<YtResult>> SearchAsync(string query, int max = 6, CancellationToken cancellationToken = default)
    {
        var lines = await RunAsync([
            "--flat-playlist", "--print", "%(title)s|%(id)s|%(thumbnail)s", $"ytsearch{max}:{query}"
        ], cancellationToken);
        var list = new List<YtResult>();
        foreach (var line in lines)
        {
            var last = line.LastIndexOf('|');
            var prev = last > 0 ? line.LastIndexOf('|', last - 1) : -1;
            if (prev <= 0) continue;
            var title = line[..prev].Trim();
            var id = line[(prev + 1)..last].Trim();
            var thumb = line[(last + 1)..].Trim();
            if (title.Length == 0 || id.Length == 0) continue;
            if (thumb.Length == 0 || thumb.Equals("NA", StringComparison.OrdinalIgnoreCase)) thumb = null;
            list.Add(new YtResult(title, id, thumb));
        }
        return list;
    }

    internal static async Task<YouTubeAudio?> ResolveDirectAsync(string videoId, CancellationToken cancellationToken)
    {
        try
        {
            return await ResolveAudioAsync(videoId, cancellationToken, direct: true);
        }
        catch (InvalidOperationException ex) when (
            ex.Message.Contains("format is not available", StringComparison.OrdinalIgnoreCase) ||
            ex.Message.Contains("no video formats", StringComparison.OrdinalIgnoreCase) ||
            ex.Message.Contains("unsupported client", StringComparison.OrdinalIgnoreCase) ||
            ex.Message.Contains("invalid stream URL", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
    }

    internal static async Task<YouTubeAudio> ResolveAudioAsync(
        string videoId, CancellationToken cancellationToken, bool direct = false)
    {
        // Start with one client and direct audio. Standard extraction also considers manifests.
        string[] options = direct ? ["--extractor-args", "youtube:player_client=visionos;skip=hls,dash"] : [];
        var lines = await RunAsync([
            "--no-playlist", "--check-formats", .. options, "-f", "bestaudio[ext=m4a]/bestaudio", "--print", "%(duration)s|%(urls)s",
            $"https://www.youtube.com/watch?v={Uri.EscapeDataString(videoId)}"
        ], cancellationToken);
        var line = lines.Length > 0 ? lines[0] : "";
        var separator = line.IndexOf('|');
        var address = line[(separator + 1)..];
        if (separator < 0 || !Uri.TryCreate(address, UriKind.Absolute, out var url) || url.Scheme is not ("https" or "http"))
            throw new InvalidOperationException("yt-dlp returned an invalid stream URL");
        var duration = double.TryParse(line.AsSpan(0, separator), NumberStyles.Float, CultureInfo.InvariantCulture,
            out var seconds) && seconds > 0 && seconds < TimeSpan.MaxValue.TotalSeconds
            ? TimeSpan.FromSeconds(seconds) : TimeSpan.Zero;
        return new YouTubeAudio(videoId, address, duration);
    }

    private static async Task<string[]> RunAsync(string[] args, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var psi = new ProcessStartInfo
        {
            FileName = _ytdlp ??= ResolveTool("yt-dlp.exe"),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        psi.ArgumentList.Add("--ignore-config");
        psi.ArgumentList.Add("--no-warnings");
        psi.ArgumentList.Add("--encoding");
        psi.ArgumentList.Add("utf-8");
        foreach (var arg in args) psi.ArgumentList.Add(arg);

        using var proc = new Process { StartInfo = psi };
        try
        {
            if (!proc.Start()) throw new InvalidOperationException("yt-dlp failed to start");
        }
        catch (Win32Exception ex)
        {
            _ytdlp = null;
            throw new InvalidOperationException("yt-dlp was not found or failed to start", ex);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        // Window shutdown can end the dispatcher before an async continuation runs.
        using var cancel = timeout.Token.Register(() =>
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            catch (Win32Exception ex) { Trace.WriteLine(ex.Message); }
        });
        var stdout = proc.StandardOutput.ReadToEndAsync(timeout.Token);
        var stderr = proc.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await Task.WhenAll(proc.WaitForExitAsync(timeout.Token), stdout, stderr).ConfigureAwait(false);
            timeout.Token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException("yt-dlp took too long to respond");
        }
        if (proc.ExitCode != 0)
        {
            var error = (await stderr).TrimEnd();
            throw new InvalidOperationException(error.Length == 0 ? "yt-dlp failed to process the request"
                : error[(error.LastIndexOfAny(['\r', '\n']) + 1)..]);
        }
        return (await stdout).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }
}
