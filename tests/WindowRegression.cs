using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MusicWidget;

internal static partial class WindowRegression
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
    private static readonly Type WindowType = typeof(MainWindow);
    private static string? _snapshotDirectory;
    private static int _failures;
    private static int _passed;
    private static HistoryStore _history = null!;

    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out NativeRect rect);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hwnd);
    [StructLayout(LayoutKind.Sequential)] private struct NativeRect { public int Left, Top, Right, Bottom; }

    [STAThread]
    public static int Main(string[] args)
    {
        if (args is ["--wait-for-exit"]) { Console.ReadLine(); return 0; }
        if (args is ["--fixture-worker", var folder, var key, var pid])
            return UpdateInstaller.RunAfterExit(int.Parse(pid), false, Path.Combine(folder, "MusicWidget"),
                Path.Combine(folder, "update"), File.ReadAllText(key));
        if (args.Contains("--print"))
        {
            // Stand in only for the external executable. Never contact a network service.
            if (args.Contains("--no-playlist"))
            {
                var id = args[^1].Split('=').Last();
                if (!id.StartsWith("queue-") || !ushort.TryParse(id.Split('-')[1], out var port)) return 1;
                var mode = args.Contains("--extractor-args") ? "direct" : "standard";
                var track = id.Split('-').Last();
                if (Environment.GetEnvironmentVariable("MW_TEST_REQUESTS") is { } log)
                {
                    File.AppendAllText(Path.Combine(log, track), $"{mode}:{Environment.ProcessId}\n");
                    if (track == "slow") Thread.Sleep(TimeSpan.FromSeconds(20));
                }
                var resource = track == "a" && mode == "direct" ? "unavailable" : "track.wav";
                Console.WriteLine($"2|http://127.0.0.1:{port}/{resource}");
                return 0;
            }
            File.WriteAllText("starting", Environment.ProcessId.ToString());
            File.Move("starting", "started");
            Thread.Sleep(TimeSpan.FromSeconds(15));
            return 1;
        }
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        // The fixture pumps DispatcherFrames instead of Application.Run. Async WPF
        // operations started between frames must still resume on the owning STA.
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(app.Dispatcher));
        var snapshotIndex = Array.IndexOf(args, "--snapshots");
        if (snapshotIndex >= 0) _snapshotDirectory = args[snapshotIndex + 1];
        var suiteIndex = Array.IndexOf(args, "--suite");
        var suite = suiteIndex < 0 ? "All" : args[suiteIndex + 1];
        if (suite is "All" or "Window")
        {
            Run("minimize suppresses media popups until explicit restore", MinimizeUntilSummoned);
            Run("manual hide survives media events", HideUntilSummoned);
            Run("summon recovers native minimize followed by automatic hide", NativeMinimizeRecovery);
            Run("restore preserves custom width and position", RestoreCustomGeometry);
            Run("minimum width keeps all controls reachable", MinimumWidth);
            Run("settings at minimum width, language, restore and reset", SettingsRoundTrip);
            Run("scenery selection, timed rotation, hiding and reset", SceneryRotation);
            Run("update policy, language and appearance reset", UpdatePreferences);
            Run("left and right grips resize without clipping controls", ResizeBothEdges);
            Run("left-edge resize preserves the opposite edge at maximum width", ResizeAtWorkAreaLimit);
            Run("search and volume panels remain inside the work area", PanelsRemainReachable);
            Run("repeated expand/minimize/restore preserves geometry", RepeatedTransitions);
        }
        if (suite is "All" or "Presentation")
        {
            Run("owned playback rejects foreign metadata and timeline", OwnedMetadata);
            Run("session loss does not erase owned loading metadata", OwnedLoading);
            Run("paused external media does not summon an auto-hidden widget", PausedMediaStaysHidden);
            Run("search results survive a history round trip", SearchHistoryRoundTrip);
            Run("background search completion does not replace history", BackgroundSearch);
            Run("stale search completion cannot replace a newer query", StaleSearch);
            Run("language refresh preserves playable search results", SearchLanguage);
            Run("editing suggestions retains the last completed results", SearchSuggestions);
            Run("search error remains separate from history", SearchError);
            Run("a visible suggestion opens without clicking List first", SuggestionVisibility);
            Run("skipping the final track restores external playback", RestoreExternal);
            Run("failed requests never enter played history", FailedTrack);
            Run("editing a pending query stops its child process", CancelSearch);
            Run("invalid entries do not break saved history", PersistedHistory);
            Run("timeline labels follow track changes, hours and unknown duration", TimelineLabels);
            Run("playback progress clears after session loss", ResetProgress);
            Run("pause and resume with stale SMTC timestamps", StaleTimeline);
            Run("SMTC seek, rate and track boundaries", TimelineBoundaries);
            Run("long titles and artists stay visible through a full marquee cycle", MarqueeCycle);
            Run("new and restored titles do not inherit scrolling offsets", MarqueeReplacement);
            Run("language, delete and history persist in an isolated profile", LanguageAndDelete);
        }
        if (suite == "Updates") Run("signed Windows update and recovery", w => UpdateEndToEnd(w, args[Array.IndexOf(args, "--fixture") + 1]));
        else if (suite == "YouTube") Run("live YouTube streaming and timeline", LiveYouTube);
        else if (suite is "VLC" or "mpv") Run($"{suite} direct playback without SMTC", w => DirectPlayback(w, Enum.Parse<DirectKind>(suite)));
        else if (suite is "Chrome" or "Edge") Run($"{suite} media integration", w => ExternalPlayback(w, suite));
        else if (suite is not ("All" or "Window" or "Presentation")) throw new ArgumentException("Unknown suite");
        if (args.Contains("--playback"))
        {
            Run("real playback preserves volume and metadata across source changes", PlaybackVolume);
            Run("seek while paused, resume and disable boost", SeekAndBoost);
            Run("equalizer applies to the next file and bypasses flat playback", EqualizerPlayback);
            Run("loop restarts audio until turned off", LoopPlayback);
            Run("play all advances, previous rewinds the queue and next returns to SMTC", QueuePlayback);
            Run("changing files while ffmpeg buffers cannot resurrect the old source", ReplaceBuffer);
        }
        app.Shutdown();
        Console.WriteLine($"Regression: {_passed} passed, {_failures} failed");
        return _failures == 0 ? 0 : 1;
    }

    private static void Run(string name, Action<MainWindow> scenario)
    {
        MainWindow? window = null;
        var directory = Directory.CreateTempSubdirectory("musicwidget-profile-");
        try
        {
            _history = new HistoryStore(directory.FullName);
            window = new MainWindow(_history);
            // Exercise the real WPF window, without startup SMTC, tray, network, or singleton effects.
            window.Loaded -= (RoutedEventHandler)Delegate.CreateDelegate(typeof(RoutedEventHandler), window,
                WindowType.GetMethod("OnLoaded", Private)!);
            Set(window, "_language", UiLanguage.En);
            Call(window, "ApplyLanguage");
            Call(window, "SetTitleText", "Regression fixture track");
            window.Topmost = false;
            window.Show();
            Settle(window);
            scenario(window);
            Console.WriteLine($"PASS {name}");
            _passed++;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"FAIL {name}: {(e is TargetInvocationException ? e.InnerException : e)?.Message}");
            _failures++;
        }
        finally
        {
            window?.Close();
            directory.Delete(recursive: true);
        }
    }

    private static void MinimizeUntilSummoned(MainWindow w)
    {
        var width = w.ActualWidth;
        Click(w, "MinimizeBtn");
        Assert(!w.IsVisible, "Minimize did not hide the widget");
        Publish(w, playing: false);
        Publish(w, playing: true);
        Assert(!w.IsVisible, "A media event reopened an explicitly minimized widget");
        w.SummonFromTray();
        Settle(w);
        AssertNear(w.ActualWidth, width, "Restore changed the width");
        AssertReachable(w);
    }

    private static void NativeMinimizeRecovery(MainWindow w)
    {
        Set(w, "_userMoved", true);
        w.Width = 430;
        w.Left = 100;
        w.Top = 100;
        Settle(w);
        w.WindowState = WindowState.Minimized;
        Settle(w);
        Call(w, "Render", new MediaSnapshot("", "", "", false, false, null, TimeSpan.Zero, TimeSpan.Zero));
        w.SummonFromTray();
        Settle(w);
        AssertReachable(w);
        AssertNear(w.ActualWidth, 430, "Native minimize recovery lost the normal width");
        AssertNear(w.Left, 100, "Native minimize recovery lost the normal position");
    }

    private static void HideUntilSummoned(MainWindow w)
    {
        Click(w, "HideBtn");
        Publish(w, playing: true);
        Assert(!w.IsVisible, "A media event reopened a manually hidden widget");
        w.SummonFromTray();
        Settle(w);
        AssertReachable(w);
    }

    private static void RestoreCustomGeometry(MainWindow w)
    {
        Set(w, "_userMoved", true);
        w.Width = 430;
        w.Left = 100;
        w.Top = 100;
        Settle(w);
        Click(w, "MinimizeBtn");
        w.SummonFromTray();
        Settle(w);
        AssertNear(w.ActualWidth, 430, "Custom width was lost on restore");
        AssertNear(w.Left, 100, "Custom horizontal position was lost on restore");
        AssertNear(w.Top, 100, "Custom vertical position was lost on restore");
        Click(w, "MaximizeBtn");
        Settle(w);
        Assert(w.ActualWidth > 430, "Expand did not widen the custom-sized widget");
        Click(w, "MaximizeBtn");
        Settle(w);
        AssertNear(w.ActualWidth, 430, "Compact restore discarded the pre-expand width");
        AssertReachable(w);
    }

    private static void MinimumWidth(MainWindow w)
    {
        w.Width = 160;
        Settle(w);
        AssertReachable(w);
        var version = Control<TextBlock>(w, "VersionLabel");
        Assert(version.IsVisible && version.Text == $"v{WindowType.Assembly.GetName().Version!.ToString(3)}",
            "Compact header does not show the loaded application version");
        AssertHitTarget(w, version);
        Capture(w, "minimum-width");
    }

    private static void SceneryRotation(MainWindow w)
    {
        Publish(w, playing: true);
        var layer = Control<Border>(w, "Scenery");
        string? Picture() => (layer.Background as ImageBrush)?.ImageSource.ToString();
        var timer = Field<DispatcherTimer>(w, "_sceneryTimer");
        Assert(Picture() is null && !timer.IsEnabled, "Existing profiles should start plain");
        Click(w, "SettingsBtn");
        var pictures = new HashSet<string?>();
        foreach (var name in new[] { "Mountains", "Sunset", "Aurora" })
        {
            Click(w, name + "Btn");
            Assert(Picture() != null && pictures.Add(Picture()) && !timer.IsEnabled, "Missing or repeated scene: " + name);
            Click(w, "SettingsBtn");
            AssertTimes(w, "0:10", "2:00");
            Capture(w, "scene-" + name);
            Click(w, "SettingsBtn");
        }
        Click(w, "AutoSceneBtn");
        Click(w, "SettingsBtn");
        var restored = new MainWindow(_history, probe: true);
        try
        {
            restored.Show();
            var clock = Field<DispatcherTimer>(restored, "_sceneryTimer");
            Assert(clock.IsEnabled && clock.Interval == TimeSpan.FromMinutes(5), "Rotation policy was not restored");
            var restoredLayer = Control<Border>(restored, "Scenery");
            var initial = restoredLayer.Background;
            clock.Interval = TimeSpan.FromMilliseconds(60);
            WaitFor(() => restoredLayer.Background != initial, "Visible background did not rotate");
            restored.Hide();
            Assert(!clock.IsEnabled, "Hidden window kept rotating");
            restored.Show();
            Assert(clock.IsEnabled, "Restoring the window did not resume rotation");
            Click(restored, "SettingsBtn");
            Click(restored, "ResetSettingsBtn");
            Assert(restoredLayer.Background == null && !clock.IsEnabled, "Reset did not clear rotation");
        }
        finally { restored.Close(); }
        Click(w, "SettingsBtn");
        Click(w, "PlainBtn");
        Assert(!timer.IsEnabled && Picture() is null, "Plain background kept rotating");
    }

    private static void SettingsRoundTrip(MainWindow w)
    {
        Publish(w, playing: true);
        Click(w, "SearchBtn");
        Click(w, "SettingsBtn");
        var panel = Control<FrameworkElement>(w, "SettingsPanel");
        Assert(panel.IsVisible && !Control<FrameworkElement>(w, "SearchPanel").IsVisible, "Overlapping panels");
        var surface = Control<Border>(w, "Surface");
        Color BackgroundColor() => ((SolidColorBrush)surface.Background).Color;
        var initial = BackgroundColor();
        Click(w, "LightBtn");
        Click(w, "SunsetBtn");
        Assert(BackgroundColor() != initial, "Light palette not applied");
        Capture(w, "settings-light");
        Click(w, "OceanBtn");
        Click(w, "AutoSceneBtn");
        Control<CheckBox>(w, "GlassCheck").IsChecked = true;
        Control<CheckBox>(w, "PinCheck").IsChecked = false;
        Control<CheckBox>(w, "ScrollCheck").IsChecked = false;
        Click(w, "BassBtn");
        Click(w, "LangBtn");
        var bass = Control<Slider>(w, "BassSlider").Value;
        Assert(bass > 0 && BackgroundColor().A < 255 && !w.Topmost, "Settings missing after language switch");
        AssertHitTarget(w, Control<Slider>(w, "TrebleSlider"));
        Capture(w, "settings-ocean");
        Click(w, "SettingsBtn");
        var restored = new MainWindow(_history);
        try
        {
            Assert(((SolidColorBrush)Control<Border>(restored, "Surface").Background).Color == BackgroundColor()
                && Control<Slider>(restored, "BassSlider").Value == bass && !restored.Topmost
                && Control<CheckBox>(restored, "ScrollCheck").IsChecked == false, "Preferences did not survive a new window");
        }
        finally { restored.Close(); }
        Click(w, "SettingsBtn");
        Click(w, "ResetSettingsBtn");
        Assert(BackgroundColor() == initial && Control<Slider>(w, "BassSlider").Value == 0 && w.Topmost,
            "Reset failed to restore appearance or EQ");
        Click(w, "SearchBtn");
        Assert(!panel.IsVisible, "Settings overlay search");
    }

    private static void EqualizerPlayback(MainWindow w)
    {
        var input = Path.Combine(_history.DirectoryPath, "Bass.wav");
        WriteWave(input, 6);
        Control<Slider>(w, "VolumeSlider").Value = 0;
        Click(w, "SettingsBtn");
        Click(w, "BassBtn");
        Call(w, "PlayLocalFileAsync", input);
        var player = Field<LocalPlayer>(w, "_local");
        string? Converted() => (string?)typeof(LocalPlayer).GetField("_tempMedia", Private)!.GetValue(player);
        WaitFor(() => player.Position.TotalSeconds > 0.1, "Filtered file did not open");
        var path = Converted();
        Assert(path != null && File.Exists(path), "WAV bypassed active EQ");
        Click(w, "FlatBtn");
        Assert(Converted() == path && player.Position.TotalSeconds > 0, "EQ interrupted the active track");
        Click(w, "RepeatBtn");
        WaitFor(() => player.Position.TotalSeconds > 0.1 && Converted() == null, "Flat replay still used FFmpeg");
    }

    private static void ResizeBothEdges(MainWindow w)
    {
        Set(w, "_userMoved", true);
        w.Left = 200;
        w.Width = 430;
        Settle(w);
        var right = w.Left + w.ActualWidth;
        DragGrip(w, "LeftResizeGrip", -40);
        AssertNear(w.Left, 160, "Dragging the left grip did not move the left edge");
        AssertNear(w.ActualWidth, 470, "Dragging the left grip did not widen the widget");
        AssertNear(w.Left + w.ActualWidth, right, "Left-edge resize moved the opposite edge");
        DragGrip(w, "RightResizeGrip", 50);
        AssertNear(w.ActualWidth, 520, "Dragging the right grip did not widen the widget");
        AssertNear(w.Left, 160, "Right-edge resize moved the opposite edge");
        DragGrip(w, "LeftResizeGrip", 1000);
        AssertReachable(w);
        DragGrip(w, "RightResizeGrip", -1000);
        AssertReachable(w);
    }

    private static void ResizeAtWorkAreaLimit(MainWindow w)
    {
        Set(w, "_userMoved", true);
        w.Width = 430;
        Settle(w);
        w.Left = SystemParameters.WorkArea.Right - w.ActualWidth;
        Settle(w);
        var right = w.Left + w.ActualWidth;
        DragGrip(w, "LeftResizeGrip", -10000);
        AssertNear(w.Left + w.ActualWidth, right, "The maximum-width limit moved the opposite edge");
        AssertReachable(w);
    }

    private static void PanelsRemainReachable(MainWindow w)
    {
        var height = w.ActualHeight;
        Click(w, "SearchBtn");
        Settle(w);
        Assert(w.ActualHeight > height, "Search panel did not grow the window");
        height = w.ActualHeight;
        Click(w, "VolumeToggleBtn");
        Settle(w);
        Assert(w.ActualHeight > height, "Volume panel did not grow the window");
        AssertReachable(w);
        Capture(w, "search-volume");
        Click(w, "SearchBtn");
        Click(w, "VolumeToggleBtn");
        Settle(w);
        AssertReachable(w);
    }

    private static void RepeatedTransitions(MainWindow w)
    {
        var compactWidth = w.ActualWidth;
        for (var i = 0; i < 5; i++)
        {
            Click(w, "MaximizeBtn");
            Settle(w);
            var expandedWidth = w.ActualWidth;
            Assert(expandedWidth > compactWidth, "Expand did not widen the widget");
            Click(w, "MinimizeBtn");
            Publish(w, playing: true);
            Assert(!w.IsVisible, "Playback reopened the widget during a minimize cycle");
            w.SummonFromTray();
            Settle(w);
            AssertNear(w.ActualWidth, expandedWidth, "Expanded width was lost after minimize");
            AssertReachable(w);
            Click(w, "MaximizeBtn");
            Settle(w);
            AssertNear(w.ActualWidth, compactWidth, "Compact width drifted across transitions");
        }
        Capture(w, "restored");
    }

    private static void ReplaceBuffer(MainWindow w)
    {
        var folder = Directory.CreateTempSubdirectory("musicwidget-buffer-");
        try
        {
            var input = Path.Combine(folder.FullName, "old.wav");
            var replacement = Path.Combine(folder.FullName, "new.wav");
            WriteWave(input, 1);
            WriteWave(replacement, 6);
            var converted = Path.Combine(folder.FullName, "converted.flac");
            var convert = new System.Diagnostics.ProcessStartInfo(YouTubeService.ResolveFfmpeg())
            {
                UseShellExecute = false, CreateNoWindow = true,
                ArgumentList = { "-nostdin", "-loglevel", "error", "-i", input, converted }
            };
            using var encoder = System.Diagnostics.Process.Start(convert)!;
            Assert(encoder.WaitForExit(5000) && encoder.ExitCode == 0, "Cannot create FLAC fixture");
            var player = new LocalPlayer(new System.Windows.Interop.WindowInteropHelper(w).Handle);
            Set(w, "_local", player);
            var first = player.PlayFileAsync(converted);
            Assert(!first.IsCompleted, "FFmpeg is required for the buffering scenario");
            player.PlayFileAsync(replacement).GetAwaiter().GetResult();
            WaitFor(() => first.IsCompleted && player.Duration.TotalSeconds > 0, "Replacement media did not open");
            first.GetAwaiter().GetResult();
            Assert(player.Duration.TotalSeconds >= 5 && player.IsPlaying, "The old load replaced the new WAV");
            player.Stop();
            player.TogglePlayPause();
            Assert(!player.IsPlaying, "Playing without a source reported active playback");
            var fromFlac = player.PlayFileAsync(converted);
            WaitFor(() => fromFlac.IsCompleted && player.Duration.TotalSeconds is > 0.8 and < 2 && player.IsPlaying &&
                player.Position.TotalSeconds > 0.1, "A subsequent FLAC did not play through the bridge");
            fromFlac.GetAwaiter().GetResult();
            var live = player.PlayStreamAsync(input, TimeSpan.Zero, "Unknown duration", "Fixture");
            WaitFor(() => live.IsCompleted && player.Position.TotalSeconds > 0.1, "Unknown-duration audio stalled");
            live.GetAwaiter().GetResult();
            Assert(player.Duration == TimeSpan.Zero, "A live stream borrowed the temporary file length");
        }
        finally
        {
            (WindowType.GetField("_local", Private)!.GetValue(w) as LocalPlayer)?.Stop();
            folder.Delete(recursive: true);
        }
    }

    private static void WriteWave(string path, int seconds)
    {
        using var file = File.Create(path);
        using var writer = new BinaryWriter(file, System.Text.Encoding.ASCII);
        var bytes = seconds * 16000 * 2;
        writer.Write(System.Text.Encoding.ASCII.GetBytes("RIFF"));
        writer.Write(bytes + 36);
        writer.Write(System.Text.Encoding.ASCII.GetBytes("WAVEfmt "));
        writer.Write(16); writer.Write((ushort)1); writer.Write((ushort)1);
        writer.Write(16000); writer.Write(32000); writer.Write((ushort)2); writer.Write((ushort)16);
        writer.Write(System.Text.Encoding.ASCII.GetBytes("data")); writer.Write(bytes);
        file.SetLength(bytes + 44);
    }

    private static void QueuePlayback(MainWindow w) => WithOfflineTool(() =>
    {
        var file = Path.Combine(_history.DirectoryPath, "Queue.wav");
        WriteWave(file, 2);
        var bytes = File.ReadAllBytes(file);
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        using var cancel = new CancellationTokenSource();
        var serve = Task.Run(async () =>
        {
            while (!cancel.IsCancellationRequested)
            {
                using var client = await listener.AcceptTcpClientAsync(cancel.Token);
                using var stream = client.GetStream();
                using var reader = new StreamReader(stream);
                var requestLine = await reader.ReadLineAsync(cancel.Token);
                while (await reader.ReadLineAsync(cancel.Token) is { Length: > 0 }) { }
                if (requestLine?.Contains("/unavailable") == true)
                {
                    await stream.WriteAsync("HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), cancel.Token);
                    continue;
                }
                var headers = $"HTTP/1.1 200 OK\r\nContent-Type: audio/wav\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n";
                await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes(headers), cancel.Token);
                await stream.WriteAsync(bytes, cancel.Token);
            }
        });
        var previousLog = Environment.GetEnvironmentVariable("MW_TEST_REQUESTS");
        Environment.SetEnvironmentVariable("MW_TEST_REQUESTS", _history.DirectoryPath);
        string Log(string track) => Path.Combine(_history.DirectoryPath, track);
        try
        {
            Control<Slider>(w, "VolumeSlider").Value = 0;
            Publish(w, true);
            Complete(w, [new("Queue A", $"queue-{port}-a"), new("Queue B", $"queue-{port}-b")]);
            Click(w, "PlayAllBtn");
            bool Active(string title) => Title(w) == title && _history.Played.FirstOrDefault()?.Title == title &&
                Field<LocalPlayer?>(w, "_local")?.Position.TotalSeconds > 0.1;
            WaitFor(() => Active("Queue A"), "Play all did not open A");
            Assert(File.ReadAllLines(Log("a")).Select(s => s.Split(':')[0]).SequenceEqual(["direct", "standard"]),
                "Rejected direct stream did not switch to checked standard resolution");
            WaitFor(() => File.Exists(Log("b")), "Play all did not prepare B");
            Assert(Active("Queue A") && _history.Played.Count == 1, "Preparation started or recorded B early");
            WaitFor(() => Active("Queue B"), "Queue did not advance to B");
            Assert(File.ReadAllLines(Log("b")).Length == 1, "Queue resolved B twice");
            Click(w, "PrevBtn");
            WaitFor(() => Active("Queue A"), "Previous did not return to A");
            Click(w, "NextBtn");
            WaitFor(() => Active("Queue B"), "Next did not reopen B");
            Click(w, "NextBtn");
            Assert(Title(w) == "Fixture external track" && _history.Played.Count == 2, "Queue handoff or history incorrect");
            var count = File.ReadAllLines(Log("b")).Length;
            Click(w, "RepeatBtn");
            WaitFor(() => Active("Queue B"), "Replay did not start");
            Assert(File.ReadAllLines(Log("b")).Length == count, "Replay resolved a fresh address again");
            Complete(w, [new("Queue B", $"queue-{port}-b"), new("Slow", $"queue-{port}-slow"),
                         new("Later", $"queue-{port}-later")]);
            Control<ListBox>(w, "Results").SelectedIndex = 0;
            WaitFor(() => Active("Queue B"), "Single selection failed");
            Assert(!File.Exists(Log("slow")), "Single selection initiated background traffic");
            Complete(w, [new("Queue B", $"queue-{port}-b"), new("Slow", $"queue-{port}-slow"),
                         new("Later", $"queue-{port}-later")]);
            Click(w, "PlayAllBtn");
            WaitFor(() => File.Exists(Log("slow")) && new FileInfo(Log("slow")).Length > 0, "No background resolution");
            using var pending = System.Diagnostics.Process.GetProcessById(int.Parse(File.ReadAllText(Log("slow")).Split(':')[1]));
            Call(w, "PlayLocalFileAsync", file);
            WaitFor(() => pending.HasExited && Title(w) == "Queue", "Local switch left a queued extractor running");
            Assert(!File.Exists(Log("later")) && _history.Played.Count == 2, "Lookahead exceeded one track");
        }
        finally
        {
            Environment.SetEnvironmentVariable("MW_TEST_REQUESTS", previousLog);
            cancel.Cancel();
            try { serve.GetAwaiter().GetResult(); }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        }
    });

    private static void LoopPlayback(MainWindow w)
    {
        var file = Path.Combine(_history.DirectoryPath, "Loop.wav");
        WriteWave(file, 1);
        Control<Slider>(w, "VolumeSlider").Value = 0;
        Click(w, "LoopBtn");
        Call(w, "PlayLocalFileAsync", file);
        var player = Field<LocalPlayer>(w, "_local");
        WaitFor(() => player.Position.TotalSeconds > 0.6, "Loop fixture stalled");
        WaitFor(() => player.IsPlaying && player.Position.TotalSeconds < 0.4, "Loop did not restart");
        Click(w, "LoopBtn");
        WaitFor(() => !player.IsPlaying && !Field<bool>(w, "_ownedPlaybackActive"), "Disabling loop did not allow completion");
    }

    private static void LanguageAndDelete(MainWindow w)
    {
        _history.AddPlayed(new("Delete fixture", "to-delete"));
        Click(w, "LangBtn");
        Assert(File.ReadAllText(Path.Combine(_history.DirectoryPath, "language.txt")) == "id", "Language did not persist");
        Click(w, "SearchBtn");
        Click(w, "TabPlayed");
        var list = Control<ListBox>(w, "Results");
        var row = (ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(0);
        var delete = Descendants(row).OfType<Button>().Single(b => b.IsVisible);
        ((IInvokeProvider)new ButtonAutomationPeer(delete).GetPattern(PatternInterface.Invoke)!).Invoke();
        Settle(w);
        Assert(list.Items.Count == 0 && new HistoryStore(_history.DirectoryPath).Played.Count == 0,
            "The history row reappeared after deletion");
        Click(w, "LangBtn");
        Assert(File.ReadAllText(Path.Combine(_history.DirectoryPath, "language.txt")) == "en", "English was not restored");
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject node)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
        {
            var child = VisualTreeHelper.GetChild(node, i);
            yield return child;
            foreach (var item in Descendants(child)) yield return item;
        }
    }

    private static int VisibleInk(MainWindow w, string viewportName)
    {
        var viewport = Control<FrameworkElement>(w, viewportName);
        var origin = viewport.TranslatePoint(new Point(), w);
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(w.ActualWidth), (int)Math.Ceiling(w.ActualHeight),
            96, 96, PixelFormats.Pbgra32);
        bitmap.Render(w);
        var rect = new Int32Rect((int)Math.Ceiling(origin.X), (int)Math.Ceiling(origin.Y),
            (int)viewport.ActualWidth - 1, (int)viewport.ActualHeight - 1);
        var pixels = new int[rect.Width * rect.Height];
        bitmap.CopyPixels(rect, pixels, rect.Width * 4, 0);
        return pixels.Count(p => (p & 255) > 100);
    }

    private static void MarqueeCycle(MainWindow w)
    {
        const string text = "Hiraeth — Scott Buckley / Perjalanan Pulang Melintasi Lautan dan Langit Biru 夕暮れ";
        Call(w, "SetTitleText", text);
        Call(w, "SetArtistText", text);
        Settle(w);
        Assert(Title(w) == text && Control<TextBlock>(w, "TitleText").ToolTip as string == text, "Full title was lost");
        foreach (var name in new[] { "Title", "Artist" })
        {
            var transform = Control<TranslateTransform>(w, name + "Transform");
            var original = Control<TextBlock>(w, name + "Text");
            var viewport = Control<FrameworkElement>(w, name + "Viewport");
            Assert(original.ActualWidth > viewport.ActualWidth, "Text was constrained before scrolling");
            if (SystemParameters.ClientAreaAnimation)
            {
                WaitFor(() => transform.X < -4, "Marquee never advanced");
                Assert(VisibleInk(w, name + "Viewport") > 40, "Actual animation lost visible text");
                transform.BeginAnimation(TranslateTransform.XProperty, null);
                var copy = Control<TextBlock>(w, name + "Copy");
                var cycle = copy.TranslatePoint(new Point(), original).X;
                Assert(cycle > original.ActualWidth && cycle < original.ActualWidth + 50, "Incorrect repeat spacing");
                for (int i = 0; i <= 12; i++)
                {
                    transform.X = -cycle * i / 12;
                    Assert(VisibleInk(w, name + "Viewport") > 40, $"Blank {name} frame at {i}/12");
                    if (name == "Title" && i is 0 or 6 or 11) Capture(w, "marquee-" + i);
                }
            }
        }
    }

    private static void MarqueeReplacement(MainWindow w)
    {
        Call(w, "SetTitleText", "Panjang sekali untuk sebuah judul lagu yang harus berjalan sampai akhir");
        Settle(w);
        var transform = Control<TranslateTransform>(w, "TitleTransform");
        if (SystemParameters.ClientAreaAnimation) WaitFor(() => transform.X < -25, "Long title did not scroll");
        Call(w, "SetTitleText", "Baru\r\nHari Ini");
        Settle(w);
        Assert(Title(w) == "Baru Hari Ini" && transform.X == 0 && !transform.HasAnimatedProperties, "Short title retained the old scroll offset");
        Click(w, "HideBtn");
        Call(w, "SetTitleText", "Kembali");
        w.SummonFromTray();
        Settle(w);
        Assert(Title(w) == "Kembali" && VisibleInk(w, "TitleViewport") > 40, "Title missing after restore");
        Call(w, "SetTitleText", "Hiraeth by Scott Buckley: Cinematic Instrumental");
        Settle(w);
        w.Width = 700;
        Settle(w);
        Assert(transform.X == 0 && !transform.HasAnimatedProperties && VisibleInk(w, "TitleViewport") > 40, "Expanded title kept scrolling");
    }

    private static void Seek(MainWindow w, double fraction)
    {
        var bar = Control<Slider>(w, "Progress");
        AssertHitTarget(w, bar);
        var peer = new SliderAutomationPeer(bar);
        ((IRangeValueProvider)peer.GetPattern(PatternInterface.RangeValue)!).SetValue(fraction);
    }

    private sealed class ConstantStereo(float scale = 1) : NAudio.Wave.ISampleProvider
    {
        public NAudio.Wave.WaveFormat WaveFormat { get; } = NAudio.Wave.WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);
        public int Read(float[] buffer, int offset, int count)
        {
            for (var i = offset; i < offset + count; i += 2)
            {
                buffer[i] = .125f * scale;
                buffer[i + 1] = -.25f * scale;
            }
            return count;
        }
    }

    private static void ChangeVolumeWhilePlaying(MainWindow w, LocalPlayer player)
    {
        var volume = Control<Slider>(w, "VolumeSlider");
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var start = player.Position;
        var last = start;
        foreach (var level in new[] { 125, 200, 150, 90, 110, 0, 100 })
        {
            volume.Value = level;
            var until = clock.ElapsedMilliseconds + 350;
            WaitFor(() => clock.ElapsedMilliseconds >= until, "Audio sample timeout");
            var now = player.Position;
            Assert(player.IsPlaying && (now - last).TotalSeconds > .23, $"Playback stalled at {level}%: {now - last}");
            last = now;
        }
        var drift = (clock.Elapsed - (last - start)).TotalMilliseconds;
        Console.WriteLine($"Boost: elapsed {clock.ElapsedMilliseconds}ms, audio {(last - start).TotalMilliseconds:F0}ms, drift {drift:F0}ms");
        Assert(Math.Abs(drift) < 140, "Volume changes interrupted the playback clock");
    }

    private static void SeekAndBoost(MainWindow w)
    {
        var samples = new float[960];
        var gain = new LiveGain(new ConstantStereo(), 1);
        foreach (var level in new[] { 1f, 1.5f, 2f, 1.25f, .5f, 0f, 1f })
        {
            gain.Target = level;
            Assert(gain.Read(samples, 0, samples.Length) == samples.Length, "Gain change dropped samples");
            Assert(Math.Abs(samples[^2] - .125f * level) < .0001 && Math.Abs(samples[^1] + .25f * level) < .0001,
                $"Wrong stereo gain at {level}");
            for (var i = 2; i < samples.Length; i += 2)
                Assert(Math.Abs(samples[i] - samples[i - 2]) < .002, "Abrupt volume step");
        }
        var loud = new LiveGain(new ConstantStereo(3.5f), 2);
        loud.Read(samples, 0, samples.Length);
        Assert(Math.Abs(samples[^1] + .95f) < .001 && Math.Abs(samples[^2] - .475f) < .001,
            "Peak limiter clipped or shifted the stereo balance");

        var path = Path.Combine(_history.DirectoryPath, "Night train.wav");
        WriteWave(path, 20);
        Field<DispatcherTimer>(w, "_timer").Start();
        Call(w, "PlayLocalFileAsync", path);
        var player = Field<LocalPlayer>(w, "_local");
        WaitFor(() => DisplaySeconds(w, 20) > .1, "Playback did not start");
        Click(w, "PlayBtn");
        Seek(w, .75);
        WaitFor(() => Math.Abs(player.Position.TotalSeconds - 15) < .2 && !player.IsPlaying, "Seek resumed or missed 15s");
        AssertTimes(w, "0:15", "0:20");
        Seek(w, .25);
        WaitFor(() => Math.Abs(player.Position.TotalSeconds - 5) < .2, "Backward seek missed 5s");
        Click(w, "VolumeToggleBtn");
        var volume = Control<Slider>(w, "VolumeSlider");
        var boost = Control<CheckBox>(w, "Boost");
        AssertHitTarget(w, boost);
        Assert(volume.Maximum == 100 && boost.IsChecked == false, "Boost must be opt-in");
        var toggle = (IToggleProvider)new CheckBoxAutomationPeer(boost).GetPattern(PatternInterface.Toggle)!;
        toggle.Toggle();
        Assert(volume.Value == 100, "Enabling boost raised volume");
        volume.Value = 180;
        volume.Value = 150;
        Assert(player.Volume == 1.5, "Boost did not apply the requested gain");
        Settle(w);
        Assert(!player.IsPlaying && Math.Abs(player.Position.TotalSeconds - 5) < .3, "Boost moved paused playback");
        AssertTimes(w, "0:05", "0:20");
        Capture(w, "seek-boost");
        Click(w, "PlayBtn");
        WaitFor(() => player.Position.TotalSeconds > 5.4, "Did not resume after boost");
        ChangeVolumeWhilePlaying(w, player);
        Seek(w, .1);
        WaitFor(() => player.Position.TotalSeconds is >= 1.9 and < 3 && player.IsPlaying, "Active seek failed");
        volume.Value = 195;
        toggle.Toggle();
        WaitFor(() => player.Volume == 1 && volume.Value == 100 && player.IsPlaying,
            "Disabling boost did not restore normal playback");
        WaitFor(() => player.Position.TotalSeconds > 2.5, "Normal playback did not advance");
        Assert(player.Position.TotalSeconds < 5 && player.Duration.TotalSeconds > 19, "Reverting boost restarted the file");
        toggle.Toggle();
        var stream = player.PlayStreamAsync(path, TimeSpan.FromSeconds(20), "Buffered", "Fixture");
        WaitFor(() => stream.IsCompleted && player.Position.TotalSeconds > .2, "Buffered fixture did not play");
        stream.GetAwaiter().GetResult();
        ChangeVolumeWhilePlaying(w, player);
    }

    private static void PlaybackVolume(MainWindow w)
    {
        var directory = Path.Combine(Path.GetTempPath(), "musicwidget-regression-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var first = Path.Combine(directory, "First fixture.wav");
            var second = Path.Combine(directory, "Second fixture.wav");
            WriteWave(first, 3);
            WriteWave(second, 5);
            Control<Slider>(w, "VolumeSlider").Value = 20;
            var startup = System.Diagnostics.Stopwatch.StartNew();
            Call(w, "PlayLocalFileAsync", first);
            var artist = Control<TextBlock>(w, "ArtistText");
            Assert(!string.IsNullOrEmpty(artist.Text), "Local loading has no visible status");
            var opening = artist.Text;
            var player = (LocalPlayer)WindowType.GetField("_local", Private)!.GetValue(w)!;
            WaitFor(() => player.Position > TimeSpan.Zero && player.Duration.TotalSeconds >= 2 && player.IsPlaying,
                "The silent WAV did not open");
            Console.WriteLine($"WAV: selection to first positive position {startup.ElapsedMilliseconds} ms");
            Assert(artist.Text != opening, "Loading status survived local playback");
            Assert(Math.Abs(player.Volume - 0.2) < 0.001, "Starting playback discarded the selected volume");
            Control<Slider>(w, "VolumeSlider").Value = 0;
            Call(w, "PlayLocalFileAsync", second);
            WaitFor(() => player.Duration.TotalSeconds >= 4 && player.IsPlaying, "The second silent WAV did not open");
            Assert(player.Volume == 0, "Changing the source discarded mute");
            Publish(w, playing: true);
            Assert(Control<TextBlock>(w, "TitleText").Text == "Second fixture", "Real owned playback lost its track identity");
            Click(w, "NextBtn");
            Assert(!player.IsPlaying, "Skip did not stop local playback");
            Click(w, "RepeatBtn");
            WaitFor(() => player.IsPlaying && player.Duration.TotalSeconds >= 4, "Repeat did not reopen the last local file");
            Assert(player.Volume == 0, "Repeat discarded mute");
        }
        finally
        {
            (WindowType.GetField("_local", Private)!.GetValue(w) as LocalPlayer)?.Stop();
            Directory.Delete(directory, recursive: true);
        }
    }

    private static void WaitFor(Func<bool> condition, string failure, int timeoutSeconds = 8)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
        var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        timer.Tick += (_, _) =>
        {
            if (condition() || DateTime.UtcNow >= deadline) { timer.Stop(); frame.Continue = false; }
        };
        timer.Start();
        Dispatcher.PushFrame(frame);
        Assert(condition(), failure);
    }

    private static void OwnedMetadata(MainWindow w)
    {
        Set(w, "_ownedPlaybackActive", true);
        Call(w, "SetTitleText", "Owned fixture");
        Call(w, "SetArtistText", "Owned artist");
        Control<TextBlock>(w, "Source").Text = "Owned source";
        Control<Slider>(w, "Progress").Value = 0.25;
        Publish(w, playing: true);
        Assert(Control<TextBlock>(w, "TitleText").Text == "Owned fixture", "Foreign event replaced the owned title");
        Assert(Control<TextBlock>(w, "ArtistText").Text == "Owned artist", "Foreign event replaced the owned artist");
        Assert(Control<TextBlock>(w, "Source").Text == "Owned source", "Foreign event replaced the controlled source");
        Assert(Math.Abs(Control<Slider>(w, "Progress").Value - 0.25) < 0.001, "Foreign timeline replaced owned progress");
    }

    private static void OwnedLoading(MainWindow w)
    {
        Set(w, "_ownedPlaybackActive", true);
        Call(w, "SetTitleText", "Fixture loading");
        Call(w, "Render", new MediaSnapshot("", "", "", false, false, null, TimeSpan.Zero, TimeSpan.Zero));
        Assert(Control<TextBlock>(w, "TitleText").Text == "Fixture loading", "Missing external session erased owned loading state");
        Assert(w.IsVisible, "Missing external session hid owned playback");
    }

    private static void PausedMediaStaysHidden(MainWindow w)
    {
        w.Hide();
        Publish(w, playing: false);
        Assert(!w.IsVisible, "A paused external session caused an automatic popup");
        Publish(w, playing: true);
        Settle(w);
        Assert(w.IsVisible, "Automatic show stopped working for playing external media");
    }

    private static readonly YtResult[] Hits = [new("Fixture result A", "fixture-a"), new("Fixture result B", "fixture-b")];
    private static void Complete(MainWindow w, IReadOnlyList<YtResult> hits, string? error = null, int? generation = null)
    {
        Control<StackPanel>(w, "SearchPanel").Visibility = Visibility.Visible;
        Control<ListBox>(w, "Results").Visibility = Visibility.Visible;
        Call(w, "CompleteSearch", generation ?? (int)WindowType.GetField("_searchGeneration", Private)!.GetValue(w)!, hits, error);
        Settle(w);
    }
    private static void AssertTracks(MainWindow w, params string[] ids) =>
        Assert(Control<ListBox>(w, "Results").Items.Cast<PlayerItem>().Where(i => i.Track is not null)
            .Select(i => i.Track!.Id).SequenceEqual(ids), "The visible playable tracks do not match the selected list");

    private static void SearchHistoryRoundTrip(MainWindow w)
    {
        Complete(w, Hits);
        _history.Played.Clear();
        _history.Played.Add(new("Fixture history", "history-only"));
        Click(w, "TabPlayed");
        AssertTracks(w, "history-only");
        Click(w, "TabResults");
        AssertTracks(w, "fixture-a", "fixture-b");
        Capture(w, "search-results");
    }

    private static void BackgroundSearch(MainWindow w)
    {
        _history.Played.Clear();
        _history.Played.Add(new("Fixture history", "history-only"));
        Click(w, "TabPlayed");
        Complete(w, Hits);
        AssertTracks(w, "history-only");
        Click(w, "TabResults");
        AssertTracks(w, "fixture-a", "fixture-b");
    }

    private static void StaleSearch(MainWindow w)
    {
        Control<TextBox>(w, "SearchBox").Text = "new fixture query";
        Complete(w, Hits);
        Complete(w, [new YtResult("Stale result", "stale")], generation: 0);
        Click(w, "TabResults");
        AssertTracks(w, "fixture-a", "fixture-b");
    }

    private static void SearchLanguage(MainWindow w)
    {
        Complete(w, Hits);
        Set(w, "_language", UiLanguage.Id);
        Call(w, "ApplyLanguage");
        AssertTracks(w, "fixture-a", "fixture-b");
    }

    private static void SearchSuggestions(MainWindow w)
    {
        Complete(w, Hits);
        _history.Searches.Add("fixture saved query");
        Control<TextBox>(w, "SearchBox").Text = "fixture";
        Assert(Control<ListBox>(w, "Results").Items.Cast<PlayerItem>().Any(i => i.Query == "fixture saved query"), "Typing did not show saved-query suggestions");
        Click(w, "TabResults");
        AssertTracks(w, "fixture-a", "fixture-b");
    }

    private static void SearchError(MainWindow w)
    {
        Complete(w, Array.Empty<YtResult>(), "Fixture search failure");
        _history.Played.Clear();
        _history.Played.Add(new("Fixture history", "history-only"));
        Click(w, "TabPlayed");
        AssertTracks(w, "history-only");
        Click(w, "TabResults");
        var rows = Control<ListBox>(w, "Results").Items.Cast<PlayerItem>().ToArray();
        Assert(rows.Any(i => i.Track is null && i.Subtitle == "Fixture search failure"), "Returning to results erased the search error");
    }

    private static void SuggestionVisibility(MainWindow w)
    {
        _history.Searches.Add("fixture saved query");
        Click(w, "SearchBtn");
        Control<TextBox>(w, "SearchBox").Text = "fixture";
        Settle(w);
        Assert(Control<ListBox>(w, "Results").IsVisible, "Matching suggestions were hidden");
        Click(w, "ResultsToggleBtn");
        Control<TextBox>(w, "SearchBox").Text = "fixture s";
        Assert(!Control<ListBox>(w, "Results").IsVisible, "Typing undid explicit Hide");
    }

    private static void RestoreExternal(MainWindow w)
    {
        Set(w, "_ownedPlaybackActive", true);
        Call(w, "SetTitleText", "Local fixture");
        Publish(w, playing: true);
        Click(w, "NextBtn");
        Assert(Control<TextBlock>(w, "TitleText").Text == "Fixture external track",
            "The stopped track still owns the display");
        Assert(Math.Abs(Control<Slider>(w, "Progress").Value - 10d / 120) < 0.001, "Wrong external progress");
    }

    private static void StaleTimeline(MainWindow w)
    {
        var clock = new PlaybackTimeline();
        var start = DateTimeOffset.UnixEpoch.AddDays(100);
        double Sample(bool playing, int seconds) =>
            clock.Position(10, 90, playing, 1, start, start.AddSeconds(seconds), seconds);
        Assert(Sample(true, 2) == 12, "Initial timestamp age was ignored");
        Assert(Sample(false, 3) == 13 && Sample(false, 20) == 13, "Stale position reset or advanced during pause");
        Assert(Sample(true, 21) == 13 && Sample(true, 22) == 14, "Paused interval was counted after resume");
        Assert(clock.Position(40, 90, true, 1, start, start.AddSeconds(23), 23) == 40,
            "An updated position reused an old timestamp");
    }

    private static void TimelineBoundaries(MainWindow w)
    {
        var clock = new PlaybackTimeline();
        var start = DateTimeOffset.UnixEpoch.AddDays(100);
        double Sample(double pos, double rate, int update, int now) =>
            clock.Position(pos, 60, true, rate, start.AddSeconds(update), start.AddSeconds(now), now);
        Assert(Sample(5, 1.5, 0, 2) == 8, "1.5x rate ignored");
        Assert(Sample(5, 1, 0, 4) == 11 && Sample(5, 1, 0, 5) == 12, "Rate change rewrote elapsed time");
        Assert(Sample(45, 1, 6, 6) == 45 && Sample(2, 1, 7, 7) == 2, "Seek was not authoritative");
        Assert(Sample(59, 1.5, 8, 10) == 60, "Timeline exceeded track duration");
        Assert(Sample(0, 1, 15, 11) == 0, "Future timestamp made position negative");
        Assert(clock.Position(12, 0, true, 1, start, start.AddSeconds(12), 12) == 0, "Unknown duration retained a position");
    }

    private static void AssertTimes(MainWindow w, string position, string duration)
    {
        var left = Control<TextBlock>(w, "ElapsedText");
        var right = Control<TextBlock>(w, "DurationText");
        Assert(left.IsVisible && right.IsVisible && left.Text == position && right.Text == duration,
            $"Expected {position} / {duration}, displayed {left.Text} / {right.Text}");
    }

    private static void TimelineLabels(MainWindow w)
    {
        void Show(double position, double duration, string elapsed, string total)
        {
            Call(w, "Render", new MediaSnapshot("Acid Groove 1 (Mixed)", "Dasf", "Spotify", true, true, null,
                TimeSpan.FromSeconds(position), TimeSpan.FromSeconds(duration)));
            AssertTimes(w, elapsed, total);
        }

        Show(0, 190, "0:00", "3:10");
        Show(146.9, 190, "2:26", "3:10");
        Settle(w);
        var bar = Control<Slider>(w, "Progress");
        var left = Control<TextBlock>(w, "ElapsedText");
        var right = Control<TextBlock>(w, "DurationText");
        Assert(left.TranslatePoint(new Point(), bar).Y > bar.ActualHeight / 2, "Elapsed time overlaps the line");
        AssertNear(left.TranslatePoint(new Point(), bar).X, 0, "Elapsed time is not at the start");
        AssertNear(right.TranslatePoint(new Point(right.ActualWidth, 0), bar).X, bar.ActualWidth, "Duration is not at the end");
        Capture(w, "timeline");
        Show(190.5, 190, "3:10", "3:10");
        Show(0, 3700, "0:00", "1:01:40");
        Show(0, 7200, "0:00", "2:00:00");
        Show(3601, 7200, "1:00:01", "2:00:00");
        Settle(w);
        Capture(w, "timeline-hours");
        Show(92, 0, "1:32", "--:--");
        Assert(!bar.IsEnabled && bar.Value == 0, "Unbounded audio allowed seek");
        Show(0, 0, "--:--", "--:--");
    }

    private static void ResetProgress(MainWindow w)
    {
        Publish(w, playing: true);
        Call(w, "Render", new MediaSnapshot("", "", "", false, false, null, TimeSpan.Zero, TimeSpan.Zero));
        Assert(Control<Slider>(w, "Progress").Value == 0, "Session loss retained progress");
        w.SummonFromTray();
        Settle(w);
        Assert(Control<TextBlock>(w, "TitleText").Text == "No media playing", "Old title survived restore");
        AssertTimes(w, "--:--", "--:--");
    }

    private static void WithOfflineTool(Action run)
    {
        var executable = typeof(YouTubeService).GetField("_ytdlp", BindingFlags.Static | BindingFlags.NonPublic)!;
        var previous = executable.GetValue(null);
        executable.SetValue(null, Environment.ProcessPath);
        try { run(); }
        finally { executable.SetValue(null, previous); }
    }

    private static void FailedTrack(MainWindow w) => WithOfflineTool(() =>
    {
        Complete(w, Hits);
        Click(w, "PlayAllBtn");
        WaitFor(() => Control<TextBlock>(w, "TitleText").Text == "Load failed", "Queue never reported its final failure");
        Assert(_history.Played.Count == 0, "Unplayable results polluted history");
    });

    private static void CancelSearch(MainWindow w) => WithOfflineTool(() =>
    {
        var cwd = Environment.CurrentDirectory;
        try
        {
            Environment.CurrentDirectory = _history.DirectoryPath;
            Click(w, "SearchBtn");
            var box = Control<TextBox>(w, "SearchBox");
            box.Text = "fixture";
            Call(w, "DoSearch");
            int pid = 0;
            WaitFor(() => File.Exists("started") && int.TryParse(File.ReadAllText("started"), out pid), "Offline search did not start");
            using var child = System.Diagnostics.Process.GetProcessById(pid);
            box.Text = "different";
            WaitFor(() => child.HasExited, "The obsolete search kept running");
            Click(w, "TabResults");
            Assert(!Control<ListBox>(w, "Results").Items.Cast<PlayerItem>().Any(row => row.Subtitle != null),
                "Cancelled search displayed a failure");
        }
        finally { Environment.CurrentDirectory = cwd; }
    });

    private static void PersistedHistory(MainWindow w)
    {
        var dir = _history.DirectoryPath;
        File.WriteAllText(Path.Combine(dir, "searches.json"), """[null, "  ", " Song ", "song", "second"]""");
        File.WriteAllText(Path.Combine(dir, "played.json"), """[null, {}, {"Title":"A","Id":"x"}, {"Title":"B","Id":"x"}]""");
        var store = new HistoryStore(dir);
        Assert(store.MatchSearches("s").SequenceEqual(["Song", "second"]), "Invalid or duplicate searches survived loading");
        Assert(store.Played.Single().Title == "A", "Invalid or duplicate tracks survived loading");
        for (var i = 0; i < 51; i++) store.AddSearch($"track {i}");
        store.RemoveSearch("TRACK 50");
        var saved = new HistoryStore(dir);
        Assert(saved.Searches.Count == 49 && saved.Searches[0] == "track 49" && saved.Searches[^1] == "track 1",
            "History limit, ordering or deletion was lost after reloading");
    }

    private static void DragGrip(MainWindow w, string name, double delta)
    {
        var grip = Control<Thumb>(w, name);
        AssertHitTarget(w, grip);
        grip.RaiseEvent(new DragStartedEventArgs(0, 0) { RoutedEvent = Thumb.DragStartedEvent });
        grip.RaiseEvent(new DragDeltaEventArgs(delta, 0) { RoutedEvent = Thumb.DragDeltaEvent });
        grip.RaiseEvent(new DragCompletedEventArgs(delta, 0, false) { RoutedEvent = Thumb.DragCompletedEvent });
        Settle(w);
    }

    private static void AssertReachable(MainWindow w)
    {
        Assert(w.IsVisible, "Widget is not visible after restore");
        var hwnd = new System.Windows.Interop.WindowInteropHelper(w).Handle;
        Assert(!IsIconic(hwnd), "WPF window is visible but native window is still minimized");
        Assert(GetWindowRect(hwnd, out var rect), "Cannot inspect the native window rectangle");
        var scale = GetDpiForWindow(hwnd) / 96d;
        AssertNear((rect.Right - rect.Left) / scale, w.ActualWidth, "Native and layout widths disagree");
        foreach (var name in new[] { "LangBtn", "SettingsBtn", "SearchBtn", "OpenBtn", "MinimizeBtn", "MaximizeBtn", "HideBtn",
                                    "PrevBtn", "PlayBtn", "NextBtn", "RepeatBtn", "LoopBtn", "VolumeToggleBtn" })
            AssertHitTarget(w, Control<FrameworkElement>(w, name));
    }

    private static void AssertHitTarget(MainWindow w, FrameworkElement element)
    {
        var corner = element.TranslatePoint(new Point(), w);
        Assert(corner.X >= -1 && corner.Y >= -1 && corner.X + element.ActualWidth <= w.ActualWidth + 1 &&
               corner.Y + element.ActualHeight <= w.ActualHeight + 1, $"{element.Name} is outside the window");
        DependencyObject? hit = w.InputHitTest(element.TranslatePoint(new Point(element.ActualWidth / 2, element.ActualHeight / 2), w)) as DependencyObject;
        while (hit is not null && hit != element) hit = VisualTreeHelper.GetParent(hit);
        Assert(hit == element, $"{element.Name} is covered by another control or cannot be hit");
    }

    private static void Click(MainWindow w, string name)
    {
        var button = Control<Button>(w, name);
        var peer = new ButtonAutomationPeer(button);
        ((IInvokeProvider)peer.GetPattern(PatternInterface.Invoke)!).Invoke();
        Settle(w);
    }

    private static void Publish(MainWindow w, bool playing) => Call(w, "Render",
        new MediaSnapshot("Fixture external track", "Fixture artist", "Fixture player", playing, true, null,
                          TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(2)));

    private static T Control<T>(MainWindow w, string name) where T : class =>
        w.FindName(name) as T ?? throw new InvalidOperationException($"Control not found: {name}");
    private static void Call(MainWindow w, string method, params object?[] args) =>
        (WindowType.GetMethod(method, Private) ?? throw new InvalidOperationException($"Missing presentation boundary: {method}")).Invoke(w, args);
    private static void Set(MainWindow w, string name, object value) => WindowType.GetField(name, Private)!.SetValue(w, value);
    private static void Assert(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private static void AssertNear(double actual, double expected, string message) => Assert(Math.Abs(actual - expected) < 1.5, $"{message}: expected {expected}, actual {actual}");

    private static void Settle(MainWindow w)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.ApplicationIdle) { Interval = TimeSpan.FromMilliseconds(30) };
        string? previous = null;
        var stable = 0;
        var deadline = DateTime.UtcNow.AddSeconds(3);
        timer.Tick += (_, _) =>
        {
            var state = $"{w.IsVisible},{w.WindowState},{w.ActualWidth},{w.ActualHeight},{w.Left},{w.Top}";
            stable = state == previous ? stable + 1 : 0;
            previous = state;
            if (stable >= 3 || DateTime.UtcNow >= deadline) { timer.Stop(); frame.Continue = false; }
        };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    private static void Capture(MainWindow w, string name)
    {
        if (_snapshotDirectory is null) return;
        System.IO.Directory.CreateDirectory(_snapshotDirectory);
        var dpi = VisualTreeHelper.GetDpi(w);
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(w.ActualWidth * dpi.DpiScaleX),
            (int)Math.Ceiling(w.ActualHeight * dpi.DpiScaleY), dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        bitmap.Render(w);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = System.IO.File.Create(System.IO.Path.Combine(_snapshotDirectory, name + ".png"));
        encoder.Save(file);
    }
}
