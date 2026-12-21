using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Windows.Controls;
using MusicWidget;

internal static partial class WindowRegression
{
    private static void UpdatePreferences(MainWindow w)
    {
        Click(w, "SettingsBtn");
        Click(w, "ConfirmUpdateBtn");
        Click(w, "LangBtn");
        AssertHitTarget(w, Control<Button>(w, "CheckUpdateBtn"));
        Assert(Control<TextBlock>(w, "UpdateStatus").Text.Contains("persetujuan"), "Confirmation policy lost in translation");
        Capture(w, "update-confirm");
        Click(w, "ManualUpdateBtn");
        Click(w, "SettingsBtn");
        var file = Path.Combine(_history.DirectoryPath, "settings.json");
        Assert(WidgetSettings.Load(file).Updates == UpdateMode.Manual, "Manual mode did not persist");
        Click(w, "SettingsBtn");
        Click(w, "ResetSettingsBtn");
        Assert(Field<WidgetSettings>(w, "_settings").Updates == UpdateMode.Manual, "Appearance reset enabled unattended installs");
        Click(w, "AutoUpdateBtn");
        Click(w, "SettingsBtn");
        Assert(WidgetSettings.Load(file).Updates == UpdateMode.Automatic, "Automatic mode did not persist");
    }

    // Only the public network is substituted. The ZIP, signature, WPF process and file moves are real.
    private sealed class UpdateFeed(string directory) : HttpMessageHandler
    {
        internal string Tag = "v" + UpdateService.Current;
        internal bool Html;
        internal bool Corrupt;
        internal int Downloads;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var uri = request.RequestUri!;
            HttpContent content;
            if (uri.Host == "api.github.com")
                content = new StringContent(JsonSerializer.Serialize(new { tag_name = Tag }));
            else if (uri.Host == "github.com" && uri.AbsolutePath.EndsWith($"/{Tag}/MusicWidget-win-x64.update.json"))
                content = new ByteArrayContent(File.ReadAllBytes(Path.Combine(directory, "MusicWidget-win-x64.update.json")));
            else if (uri.Host == "drive.usercontent.google.com" && uri.Query.Contains("id=FixtureReleaseDriveFile_170"))
            {
                Downloads++;
                var path = Path.Combine(directory, "release.zip");
                if (Html) content = new StringContent("<html>quota</html>", System.Text.Encoding.UTF8, "text/html");
                else if (Corrupt)
                {
                    var bytes = File.ReadAllBytes(path);
                    bytes[^1] ^= 1;
                    content = new ByteArrayContent(bytes);
                }
                else content = new StreamContent(File.OpenRead(path));
            }
            else throw new Exception("Unexpected update endpoint: " + uri.Host);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }

    private static void UpdateEndToEnd(MainWindow w, string source)
    {
        var root = _history.DirectoryPath;
        var target = Directory.CreateDirectory(Path.Combine(root, "MusicWidget")).FullName;
        var cache = Path.Combine(root, "update");
        var marker = Path.Combine(target, "previous.txt");
        var uninstaller = Path.Combine(target, "Uninstall-MusicWidget.ps1");
        File.WriteAllText(marker, "previous version");
        File.WriteAllText(uninstaller, "# preserve me");
        File.WriteAllText(Path.Combine(root, "history.json"), "saved");
        var feed = new UpdateFeed(source);
        using var client = new HttpClient(feed);
        var key = File.ReadAllText(Path.Combine(source, "key.pub")).Trim();
        var old = new Version(1, 6, 0);
        var previous = Path.Combine(source, "previous.dll");
        if (File.Exists(previous)) File.Copy(previous, Path.Combine(target, "MusicWidget.dll"));
        var service = new UpdateService(client, old, cache, key);
        Set(w, "_updates", service);
        bool? requested = null;
        Task Schedule(bool restart) { requested = restart; return Task.CompletedTask; }
        Set(w, "_scheduleUpdate", (Func<bool, Task>)Schedule);
        Click(w, "SettingsBtn");
        Click(w, "ManualUpdateBtn");
        Click(w, "CheckUpdateBtn");
        bool State(string text) => Control<TextBlock>(w, "UpdateStatus").Text.Contains(text, StringComparison.OrdinalIgnoreCase);
        WaitFor(() => State("available"), "No manual offer");
        Assert(feed.Downloads == 0, "Manual mode downloaded without approval");
        Click(w, "UpdateActionBtn");
        WaitFor(() => State("ready"), "Manual download failed", 25);
        Set(w, "_ownedPlaybackActive", true);
        Click(w, "UpdateActionBtn");
        Assert(State("playback") && File.Exists(marker), "Install now interrupted playback");
        Set(w, "_ownedPlaybackActive", false);
        Click(w, "ConfirmUpdateBtn");
        Assert(!Field<WidgetSettings>(w, "_settings").InstallOnExit, "Confirmation mode installs silently");
        Click(w, "AutoUpdateBtn");
        Assert(Field<WidgetSettings>(w, "_settings").InstallOnExit, "Auto installation not armed");
        Capture(w, "update-ready");
        Click(w, "HideBtn");
        Assert(requested is null, "Hide installed a pending update");
        w.SummonFromTray();
        Call(w, "ExitWidget", false);
        Assert(requested == false, "Tray exit did not request automatic installation without relaunch");
        var current = new UpdateInstaller(target, cache, old, key);
        var zip = Path.Combine(cache, "package.zip");
        var original = File.ReadAllBytes(zip);
        File.AppendAllText(zip, "changed");
        Assert(!current.Apply() && File.Exists(marker), "Tampered cache was installed");
        File.WriteAllBytes(zip, original);
        if (File.Exists(previous))
        {
            using var parent = Process.Start(new ProcessStartInfo(Environment.ProcessPath!)
            {
                UseShellExecute = false, RedirectStandardInput = true, ArgumentList = { "--wait-for-exit" }
            })!;
            using var worker = Process.Start(new ProcessStartInfo(Environment.ProcessPath!)
            {
                UseShellExecute = false, ArgumentList = { "--fixture-worker", root, Path.Combine(source, "key.pub"), parent.Id.ToString() }
            })!;
            Assert(!worker.WaitForExit(500) && File.Exists(marker), "Worker replaced a running application");
            parent.StandardInput.Close();
            Assert(worker.WaitForExit(45000) && worker.ExitCode == 0, "Upgrade worker failed");
            Console.WriteLine("PASS separate updater waited for exit and upgraded the previous release");
        }
        else Assert(current.Apply(), "Signed update did not start");
        Assert(!File.Exists(marker), "Old application files were not replaced");
        Assert(File.ReadAllText(uninstaller) == "# preserve me" && File.ReadAllText(Path.Combine(root, "history.json")) == "saved",
            "Update lost uninstaller or history");
        var version = System.Reflection.AssemblyName.GetAssemblyName(Path.Combine(target, "MusicWidget.dll")).Version!;
        Assert(version.ToString(3) == UpdateService.Current.ToString(3), "Wrong installed version");
        var runner = Path.Combine(cache, "runner");
        UpdateInstaller.CopyRuntime(target, runner);
        using (var smoke = Process.Start(new ProcessStartInfo(Path.Combine(runner, "MusicWidget.exe"))
            { UseShellExecute = false, WorkingDirectory = runner, ArgumentList = { "--verify-startup" } })!)
            Assert(smoke.WaitForExit(20000) && smoke.ExitCode == 0, "Copied update runtime did not start");
        Console.WriteLine("PASS self-contained worker runtime starts outside the installation folder");
        Console.WriteLine("PASS verified ZIP, WPF startup, history and uninstaller preservation");

        async Task ExerciseAsync()
        {
            if (Environment.GetCommandLineArgs().Contains("--live"))
            {
                var live = await UpdateService.Production().CheckAsync(default);
                Assert(live is null || Version.Parse(live.Version) > UpdateService.Current, "Public feed offered a downgrade");
                Console.WriteLine("PASS public GitHub release check");
            }
            foreach (var tag in new[] { "linux-v1.9.0", "v1.6.0", "v1.5.0", "v1.8.0-beta" })
            {
                feed.Tag = tag;
                Assert(await service.CheckAsync(default) is null, "Offered an older or non-Windows release");
            }
            feed.Tag = "v" + UpdateService.Current;
            async Task Reject(Func<Task> operation, string reason)
            {
                try { await operation(); }
                catch (InvalidDataException) { return; }
                throw new Exception(reason);
            }
            var badKey = new UpdateService(client, old, cache, UpdateService.ReleaseKey);
            await Reject(() => badKey.CheckAsync(default), "Trusted a different signing key");
            feed.Tag = "v99.99.99";
            await Reject(() => service.CheckAsync(default), "Tag and manifest mismatch accepted");
            feed.Tag = "v" + UpdateService.Current;
            var offer = (await service.CheckAsync(default))!;
            Task Download() => service.DownloadAsync(offer, _ => { }, default);
            feed.Html = true;
            await Reject(Download, "Accepted Drive warning page");
            feed.Html = false;
            feed.Corrupt = true;
            await Reject(Download, "Accepted wrong digest");
            feed.Corrupt = false;
            using var cancel = new CancellationTokenSource();
            try { await service.DownloadAsync(offer, _ => cancel.Cancel(), cancel.Token); throw new Exception("Cancellation ignored"); }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
            Assert(!File.Exists(zip) && !File.Exists(zip + ".part"), "Invalid download survived cancellation");
            Console.WriteLine("PASS channel, version, signer, tag, HTML, hash and cancellation checks");
            foreach (var test in new[] { "unsafe", "broken" })
            {
                var fixture = Path.Combine(source, test);
                File.Copy(Path.Combine(fixture, "release.zip"), zip, true);
                File.Copy(Path.Combine(fixture, "MusicWidget-win-x64.update.json"), Path.Combine(cache, UpdateService.ManifestName), true);
                File.WriteAllText(marker, "rollback");
                Assert(!current.Apply() && File.ReadAllText(marker) == "rollback" && File.Exists(uninstaller), "Failed update lost the old app");
                Assert(!File.Exists(Path.Combine(cache, "escaped.txt")), "ZIP extracted outside staging");
                if (test == "unsafe") Assert(!File.Exists(Path.Combine(cache, "rollback")), "Unsafe archive reached the installer");
            }
            Assert(File.Exists(Path.Combine(cache, "rollback")), "Failed launch was not rolled back");
            Console.WriteLine("PASS traversal rejection and rollback after failed startup");
        }
        foreach (var mode in new[] { UpdateMode.Confirm, UpdateMode.Automatic })
        {
            var window = new MainWindow(_history, probe: true);
            window.Show();
            try
            {
                Set(window, "_language", UiLanguage.En);
                Set(window, "_updates", service);
                requested = null;
                Set(window, "_scheduleUpdate", (Func<bool, Task>)Schedule);
                Click(window, "SettingsBtn");
                Click(window, mode == UpdateMode.Confirm ? "ConfirmUpdateBtn" : "AutoUpdateBtn");
                Click(window, "CheckUpdateBtn");
                WaitFor(() => Control<TextBlock>(window, "UpdateStatus").Text.Contains("ready"), "No background download", 20);
                if (mode == UpdateMode.Confirm)
                {
                    Call(window, "ExitWidget", false);
                    Assert(requested is null, "Ask first silently installed on exit");
                }
                else
                {
                    Click(window, "UpdateActionBtn");
                    Assert(requested == true, "Install and restart did not request relaunch");
                }
            }
            finally { if (window.IsLoaded) window.Close(); }
        }
        Assert(feed.Downloads == 2, "Restart downloaded an already verified package again");
        File.Delete(zip);
        Console.WriteLine("PASS background download, verified cache reuse, confirmation on exit, restart request and manual mode");
        var run = Task.Run(ExerciseAsync);
        WaitFor(() => run.IsCompleted, "Update verification timeout", 60);
        run.GetAwaiter().GetResult();
    }
}
