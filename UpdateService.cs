using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace MusicWidget;

internal sealed record UpdateOffer(string Version, string FileId, long Size, string Sha256, byte[] Envelope);

internal sealed class UpdateService(HttpClient client, Version current, string cache, string publicKey)
{
    internal const string ReleaseKey = "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIBSiab9uQPkYSvbXJnYp0tboC/Xjr30oxowuZSSUD3A5";
    internal const string ManifestName = "MusicWidget-win-x64.update.json";
    private const string Repository = "Wayan123/Simple-Music-Widget";
    internal const string ReleasesPage = "https://github.com/" + Repository + "/releases/latest";
    private const int ManifestLimit = 16384;
    private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    {
        Timeout = TimeSpan.FromSeconds(30), DefaultRequestHeaders = { { "User-Agent", "MusicWidget" } }
    };
    internal static readonly Version Current = Version.Parse(typeof(UpdateService).Assembly.GetName().Version!.ToString(3));
    internal static readonly string InstallPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "MusicWidget");
    internal static readonly string CachePath = InstallPath + ".update";
    internal static bool Installed => string.Equals(Environment.ProcessPath, Path.Combine(InstallPath, "MusicWidget.exe"), StringComparison.OrdinalIgnoreCase)
        && (File.Exists(Path.Combine(InstallPath, "Uninstall-MusicWidget.ps1")) || File.Exists(Path.Combine(InstallPath, "unins000.exe")));
    internal static UpdateService Production() => new(Http, Current, CachePath, ReleaseKey);

    internal static void OpenReleasesPage() => Process.Start(new ProcessStartInfo(ReleasesPage) { UseShellExecute = true });

    private static bool Stable(string? text, out Version version)
    {
        version = new Version();
        if (text is not { Length: > 0 and <= 20 } || !Version.TryParse(text, out var parsed) ||
            parsed.Build < 0 || parsed.Revision >= 0 || parsed.ToString() != text) return false;
        version = parsed;
        return true;
    }

    internal async Task<UpdateOffer?> CheckAsync(CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(35));
        var ct = timeout.Token;
        var latest = await ReadSmallAsync($"https://api.github.com/repos/{Repository}/releases/latest", 256 * 1024, ct).ConfigureAwait(false);
        using var document = JsonDocument.Parse(latest);
        var release = document.RootElement;
        if (release.ValueKind != JsonValueKind.Object || !release.TryGetProperty("tag_name", out var name) || name.ValueKind != JsonValueKind.String)
            throw new InvalidDataException();
        var tag = name.GetString()!;
        if (!tag.StartsWith('v') || !Stable(tag[1..], out var version) || version <= current ||
            release.TryGetProperty("draft", out var draft) && draft.ValueKind != JsonValueKind.False ||
            release.TryGetProperty("prerelease", out var preview) && preview.ValueKind != JsonValueKind.False) return null;
        var bytes = await ReadSmallAsync($"https://github.com/{Repository}/releases/download/{tag}/{ManifestName}", ManifestLimit, ct).ConfigureAwait(false);
        var offer = await VerifyAsync(bytes, current, publicKey, ct).ConfigureAwait(false);
        if (tag != "v" + offer.Version) throw new InvalidDataException();
        return offer;
    }

    private async Task<HttpResponseMessage> GetAsync(string address, CancellationToken token)
    {
        var uri = new Uri(address);
        var drive = uri.Host == "drive.usercontent.google.com";
        for (int hop = 0; hop < 5; hop++)
        {
            var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (response.StatusCode == System.Net.HttpStatusCode.OK) return response;
            using (response)
            {
                if (response.StatusCode == System.Net.HttpStatusCode.NotFound && uri.Host == "github.com")
                    throw new NotSupportedException("This release has no update manifest");
                if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308) || response.Headers.Location is not { } location)
                    throw new HttpRequestException("Update server unavailable");
                uri = new Uri(uri, location);
                if (uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.UserInfo.Length != 0 ||
                    (drive ? uri.Host != "drive.usercontent.google.com" && !uri.Host.EndsWith(".googleusercontent.com", StringComparison.Ordinal)
                           : uri.Host is not ("github.com" or "release-assets.githubusercontent.com" or "objects.githubusercontent.com")))
                    throw new InvalidDataException();
            }
        }
        throw new HttpRequestException("Too many redirects");
    }

    private async Task<byte[]> ReadSmallAsync(string address, int limit, CancellationToken token)
    {
        using var response = await GetAsync(address, token).ConfigureAwait(false);
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        var data = new byte[limit + 1];
        var count = await stream.ReadAtLeastAsync(data, data.Length, false, token).ConfigureAwait(false);
        if (count > limit) throw new InvalidDataException();
        return data[..count];
    }

    private sealed record Envelope(string Payload, string Signature);
    private sealed record Payload(string Version, string FileId, long Size, string Sha256);

    internal static async Task<UpdateOffer> VerifyAsync(byte[] bytes, Version installed, string signer, CancellationToken token)
    {
        if (bytes.Length > ManifestLimit) throw new InvalidDataException();
        var envelope = JsonSerializer.Deserialize<Envelope>(bytes);
        if (envelope is not { Payload.Length: > 0, Signature.Length: > 0 }) throw new InvalidDataException();
        var message = Convert.FromBase64String(envelope.Payload);
        var signature = Convert.FromBase64String(envelope.Signature);
        var ssh = Path.Combine(Environment.SystemDirectory, "OpenSSH", "ssh-keygen.exe");
        if (!File.Exists(ssh)) throw new NotSupportedException("OpenSSH unavailable");
        var work = Directory.CreateTempSubdirectory("mw-verify-");
        try
        {
            var allowed = Path.Combine(work.FullName, "allowed");
            var sig = Path.Combine(work.FullName, "manifest.sig");
            await File.WriteAllTextAsync(allowed, "Wayan123 " + signer.Trim() + "\n", token).ConfigureAwait(false);
            await File.WriteAllBytesAsync(sig, signature, token).ConfigureAwait(false);
            var start = new ProcessStartInfo(ssh) { UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var arg in new[] { "-Y", "verify", "-I", "Wayan123", "-n", "music-widget-win-x64", "-f", allowed, "-s", sig })
                start.ArgumentList.Add(arg);
            using var proc = Process.Start(start) ?? throw new NotSupportedException();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            using var stop = deadline.Token.Register(() =>
            {
                try { if (!proc.HasExited) proc.Kill(); }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { }
            });
            var error = proc.StandardError.ReadToEndAsync();
            var output = proc.StandardOutput.ReadToEndAsync();
            await proc.StandardInput.BaseStream.WriteAsync(message, deadline.Token).ConfigureAwait(false);
            proc.StandardInput.Close();
            await Task.WhenAll(error, output, proc.WaitForExitAsync()).ConfigureAwait(false);
            deadline.Token.ThrowIfCancellationRequested();
            if (proc.ExitCode != 0) throw new InvalidDataException("Manifest signature rejected");
        }
        finally { work.Delete(true); }
        var data = JsonSerializer.Deserialize<Payload>(message);
        if (data is not { Size: > 0 and <= 268435456, FileId: not null, Sha256: not null } ||
            !Stable(data.Version, out var version) || version <= installed ||
            !Regex.IsMatch(data.FileId, @"\A[A-Za-z0-9_-]{10,128}\z") || !Regex.IsMatch(data.Sha256, @"\A[0-9a-fA-F]{64}\z"))
            throw new InvalidDataException();
        return new UpdateOffer(data.Version, data.FileId, data.Size, data.Sha256, bytes);
    }

    internal async Task DownloadAsync(UpdateOffer offer, Action<int> progress, CancellationToken token)
    {
        Directory.CreateDirectory(cache);
        var package = Path.Combine(cache, "package.zip");
        var part = package + ".part";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(15));
        var ct = timeout.Token;
        try
        {
            // An unconfirmed download can survive a restart. Trust only the freshly signed digest.
            if (File.Exists(package) && new FileInfo(package).Length == offer.Size)
            {
                await using var existing = new FileStream(package, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
                var digest = await SHA256.HashDataAsync(existing, ct).ConfigureAwait(false);
                if (Convert.ToHexString(digest).Equals(offer.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    await File.WriteAllBytesAsync(Path.Combine(cache, ManifestName), offer.Envelope, ct).ConfigureAwait(false);
                    progress(100);
                    return;
                }
            }
            using var response = await GetAsync($"https://drive.usercontent.google.com/download?id={offer.FileId}&export=download&confirm=t", ct).ConfigureAwait(false);
            if (response.Content.Headers.ContentType?.MediaType is "text/html" ||
                response.Content.Headers.ContentLength is long length && length != offer.Size) throw new InvalidDataException();
            await using var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long total = 0;
            int last = -1;
            await using (var file = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 65536, true))
            {
                var buffer = new byte[65536];
                int count;
                while ((count = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) != 0)
                {
                    total += count;
                    if (total > offer.Size) throw new InvalidDataException();
                    hash.AppendData(buffer, 0, count);
                    await file.WriteAsync(buffer.AsMemory(0, count), ct).ConfigureAwait(false);
                    int percent = (int)(total * 100 / offer.Size);
                    if (last != percent) progress(last = percent);
                }
            }
            ct.ThrowIfCancellationRequested();
            if (total != offer.Size || !Convert.ToHexString(hash.GetHashAndReset()).Equals(offer.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException();
            await File.WriteAllBytesAsync(Path.Combine(cache, ManifestName), offer.Envelope, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            File.Move(part, package, true);
        }
        finally { File.Delete(part); }
    }
}
