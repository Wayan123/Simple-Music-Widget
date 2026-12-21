using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace MusicWidget;

internal sealed class UpdateInstaller(string target, string cache, Version installed, string publicKey)
{
    private static string Runner => Path.Combine(UpdateService.CachePath, "runner");
    private static string Executable(string folder) => Path.Combine(folder, "MusicWidget.exe");
    private static Version VersionOf(string folder) => Version.Parse(AssemblyName.GetAssemblyName(Path.Combine(folder, "MusicWidget.dll")).Version!.ToString(3));
    internal static bool ExpectedFailure(Exception ex) => ex is IOException or InvalidDataException or UnauthorizedAccessException
        or BadImageFormatException or Win32Exception or JsonException or FormatException or NotSupportedException or OperationCanceledException;

    internal static void CleanRunner()
    {
        try
        {
            using var guard = new Mutex(true, "MusicWidget.Update.v1", out bool first);
            if (first && Directory.Exists(Runner) && (File.GetAttributes(UpdateService.CachePath) & FileAttributes.ReparsePoint) == 0)
                Directory.Delete(Runner, true);
        }
        catch (Exception ex) when (ExpectedFailure(ex)) { Trace.WriteLine(ex.Message); }
    }

    // The current runtime must run outside the directory being swapped. Never launch a downloaded helper.
    private static void PrepareRunner()
    {
        if (!UpdateService.Installed || (File.GetAttributes(UpdateService.CachePath) & FileAttributes.ReparsePoint) != 0)
            throw new NotSupportedException();
        CopyRuntime(UpdateService.InstallPath, Runner);
    }

    internal static void CopyRuntime(string folder, string destination)
    {
        if (Directory.Exists(destination)) Directory.Delete(destination, true);
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(folder))
        {
            if ((Path.GetExtension(file) is ".dll" or ".exe" or ".json") && !Path.GetFileName(file).StartsWith("unins", StringComparison.OrdinalIgnoreCase))
                File.Copy(file, Path.Combine(destination, Path.GetFileName(file)));
        }
    }

    internal static void Schedule(bool restart)
    {
        PrepareRunner();
        var start = new ProcessStartInfo(Executable(Runner)) { UseShellExecute = false, WorkingDirectory = Runner };
        start.ArgumentList.Add("--apply-update");
        start.ArgumentList.Add(Environment.ProcessId.ToString());
        start.ArgumentList.Add(restart ? "restart" : "exit");
        using var worker = Process.Start(start) ?? throw new IOException("Could not start updater");
    }

    internal static int RunWorker(string[] args)
    {
        if (args.Length != 3 || !int.TryParse(args[1], out int parentId) || parentId <= 0 || args[2] is not ("exit" or "restart") ||
            !string.Equals(Environment.ProcessPath, Executable(Runner), StringComparison.OrdinalIgnoreCase)) return 1;
        try
        {
            using var guard = new Mutex(true, "MusicWidget.Update.v1", out bool first);
            if (!first) return 1;
            return RunAfterExit(parentId, args[2] == "restart", UpdateService.InstallPath, UpdateService.CachePath, UpdateService.ReleaseKey);
        }
        catch (Exception ex) when (ExpectedFailure(ex)) { return 1; }
    }

    internal static int RunAfterExit(int parentId, bool restart, string folder, string work, string key)
    {
        try
        {
            using var parent = Process.GetProcessById(parentId);
            if (!parent.WaitForExit(30000)) return 1;
        }
        catch (ArgumentException) { } // Parent already exited.
        var installer = new UpdateInstaller(folder, work, VersionOf(folder), key);
        bool success = installer.Apply();
        if (!success) File.WriteAllText(Path.Combine(work, "failed"), "Update not applied");
        if (restart && File.Exists(Executable(folder)))
        {
            using var app = Process.Start(new ProcessStartInfo(Executable(folder)) { WorkingDirectory = folder, UseShellExecute = false });
        }
        return success ? 0 : 1;
    }

    internal bool Apply()
    {
        var staging = Path.Combine(cache, "staging");
        var backup = Path.Combine(cache, "previous");
        var package = Path.Combine(cache, "package.zip");
        var manifest = Path.Combine(cache, UpdateService.ManifestName);
        var rollback = Path.Combine(cache, "rollback");
        try
        {
            if (!Directory.Exists(target) || Directory.Exists(backup) || new FileInfo(manifest).Length > 16384 ||
                (File.GetAttributes(target) & FileAttributes.ReparsePoint) != 0 || (File.GetAttributes(cache) & FileAttributes.ReparsePoint) != 0)
                return false;
            var offer = UpdateService.VerifyAsync(File.ReadAllBytes(manifest), installed, publicKey, default).GetAwaiter().GetResult();
            using (var input = File.OpenRead(package))
            {
                if (input.Length != offer.Size || !Convert.ToHexString(SHA256.HashData(input)).Equals(offer.Sha256, StringComparison.OrdinalIgnoreCase))
                    return false;
                input.Position = 0;
                if (Directory.Exists(staging)) Directory.Delete(staging, true);
                Extract(input, staging);
            }
            if (VersionOf(staging).ToString(3) != offer.Version || !File.Exists(Executable(staging))) return false;
            foreach (var file in Directory.EnumerateFiles(target, "unins*"))
                File.Copy(file, Path.Combine(staging, Path.GetFileName(file)));
            File.Delete(rollback);
            Directory.Move(target, backup);
            bool healthy = false;
            try
            {
                Directory.Move(staging, target);
                healthy = Probe();
            }
            finally
            {
                if (!healthy)
                {
                    if (Directory.Exists(target)) Directory.Move(target, staging);
                    Directory.Move(backup, target);
                    File.WriteAllText(rollback, offer.Version);
                }
            }
            if (!healthy) return false;
            try
            {
                Directory.Delete(backup, true);
                File.Delete(package);
                File.Delete(manifest);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Trace.WriteLine(ex.Message); }
            return true;
        }
        catch (Exception ex) when (ExpectedFailure(ex)) { return false; }
        finally
        {
            try { if (Directory.Exists(staging)) Directory.Delete(staging, true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Trace.WriteLine(ex.Message); }
        }
    }

    private static void Extract(Stream input, string staging)
    {
        using var archive = new ZipArchive(input, ZipArchiveMode.Read);
        if (archive.Entries.Count > 4096) throw new InvalidDataException();
        long remaining = 1024L * 1024 * 1024;
        foreach (var entry in archive.Entries)
        {
            var name = entry.FullName.Replace('\\', '/');
            if (entry.Length > remaining || name.Contains(':') || name.StartsWith('/') ||
                name.TrimEnd('/').Split('/').Any(p => p.Length == 0 || p.EndsWith('.') || p.EndsWith(' ')) ||
                (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0 || (entry.ExternalAttributes >> 16 & 0xf000) == 0xa000)
                throw new InvalidDataException();
            remaining -= entry.Length;
        }
        archive.ExtractToDirectory(staging, overwriteFiles: false);
    }

    private bool Probe()
    {
        var info = new ProcessStartInfo(Executable(target)) { WorkingDirectory = target, UseShellExecute = false };
        info.ArgumentList.Add("--verify-startup");
        using var child = Process.Start(info) ?? throw new IOException("Could not verify startup");
        if (child.WaitForExit(25000)) return child.ExitCode == 0;
        child.Kill(entireProcessTree: true);
        child.WaitForExit(5000);
        return false;
    }
}
