using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows.Controls;
using System.Windows.Threading;
using MusicWidget;

internal static partial class WindowRegression
{
    private static T Field<T>(MainWindow w, string name) => (T)WindowType.GetField(name, Private)!.GetValue(w)!;
    private static string Title(MainWindow w) => Control<TextBlock>(w, "TitleText").Text;
    private static double DisplaySeconds(MainWindow w, double duration) => Control<Slider>(w, "Progress").Value * duration;

    private static void LiveYouTube(MainWindow w)
    {
        // Official CC BY upload used in the project's demo, duration independently reported by YouTube.
        const string id = "XPZL2yFOeA8";
        const double duration = 345;
        Control<Slider>(w, "VolumeSlider").Value = 0;
        Field<DispatcherTimer>(w, "_timer").Start();
        Click(w, "SearchBtn");
        Control<TextBox>(w, "SearchBox").Text = "Scott Buckley Hiraeth";
        Click(w, "SearchBtn");
        WaitFor(() => !Field<bool>(w, "_searchPending"), "Search timeout", 50);
        var results = Control<ListBox>(w, "Results");
        var hit = results.Items.Cast<PlayerItem>().FirstOrDefault(row => row.Track?.Id == id);
        var error = Field<string?>(w, "_searchError");
        Assert(hit is not null, error is null ? "Official upload absent" : Regex.Replace(error, @"https?://\S+", "[URL]"));
        Console.WriteLine($"YouTube: {results.Items.Count} results, selected {id}");
        var startup = Stopwatch.StartNew();
        results.SelectedItem = hit;
        LocalPlayer? Player() => Field<LocalPlayer?>(w, "_local");
        var artist = Control<TextBlock>(w, "ArtistText");
        var resolving = artist.Text;
        Assert(!string.IsNullOrEmpty(resolving) && Title(w) == hit!.Track!.Title, "Missing selection or loading state");
        WaitFor(() => artist.Text != resolving, "Stream resolution timeout", 55);
        Console.WriteLine($"YouTube: selection to first stream candidate {startup.ElapsedMilliseconds} ms");
        WaitFor(() => Player()?.Position > TimeSpan.Zero || !Field<bool>(w, "_ownedPlaybackActive"), "Stream timeout", 65);
        if (Player() is not { IsPlaying: true } player)
            throw new Exception(Regex.Replace(Control<TextBlock>(w, "ArtistText").Text, @"https?://\S+", "[URL]"));
        Console.WriteLine($"YouTube: selection to first positive position {startup.ElapsedMilliseconds} ms");
        Assert(artist.Text == "YouTube", "Loading status survived stream playback");
        WaitFor(() => player.Position.TotalSeconds > 0.4, "Stream did not continue");
        Assert(player.Volume == 0, "The stream did not stay muted");
        Assert(Title(w) == hit!.Track!.Title && _history.Played.FirstOrDefault()?.Id == id, "The selected stream was skipped");
        Assert(player.Duration.TotalSeconds > 0, "The extractor did not return a duration");
        var start = player.Position.TotalSeconds;
        var openingDuration = player.Duration.TotalSeconds;
        WaitFor(() => player.Position.TotalSeconds >= start + 2, "Stream failed to advance");
        Console.WriteLine($"YouTube: position {start:F2} -> {player.Position.TotalSeconds:F2}s; duration at open {openingDuration:F2}s, now {player.Duration.TotalSeconds:F2}s; bar {DisplaySeconds(w, duration):F2}s");
        Click(w, "PlayBtn");
        var paused = player.Position.TotalSeconds;
        var clock = Stopwatch.StartNew();
        WaitFor(() => clock.ElapsedMilliseconds > 650, "Pause sample timeout");
        Assert(!player.IsPlaying && Math.Abs(player.Position.TotalSeconds - paused) < 0.1, "Pause drifted");
        var pauseError = Math.Abs(DisplaySeconds(w, duration) - paused);
        Click(w, "PlayBtn");
        WaitFor(() => player.Position.TotalSeconds > paused + 1.5, "Resume stalled");
        Console.WriteLine($"YouTube: pause {paused:F2}s, resume {player.Position.TotalSeconds:F2}s, paused bar error {pauseError:F3}s");
        Assert(VisibleInk(w, "TitleViewport") > 40, "YouTube title rendered blank");
        Capture(w, "youtube-live");
        Assert(Math.Abs(openingDuration - duration) <= 1 && pauseError < 0.15, "Stream timeline used an incomplete media duration");
        Assert(Math.Abs(DisplaySeconds(w, duration) - player.Position.TotalSeconds) < 0.4, "Progress drifted after resume");
        Seek(w, .7);
        WaitFor(() => player.Position.TotalSeconds is > 239 and < 245 && player.IsPlaying, "YouTube forward seek", 16);
        var forward = player.Position.TotalSeconds;
        WaitFor(() => player.Position.TotalSeconds > forward + .5, "YouTube stalled after seek", 16);
        Seek(w, .1);
        WaitFor(() => player.Position.TotalSeconds is > 34 and < 38 && player.IsPlaying, "YouTube backward seek", 16);
        WaitFor(() => player.Position.TotalSeconds > 35.5, "YouTube stalled after rewind", 16);
        startup.Restart();
        Click(w, "RepeatBtn");
        WaitFor(() => player.Position > TimeSpan.Zero && player.Position.TotalSeconds < 2 && player.IsPlaying,
            "Replay did not restart the selected video", 65);
        Console.WriteLine($"YouTube: replay to first positive position {startup.ElapsedMilliseconds} ms");
        Assert(player.Volume == 0 && Math.Abs(player.Duration.TotalSeconds - duration) <= 1 && _history.Played.Count == 1,
            "Replay changed mute, source duration or history");
        var local = Path.Combine(_history.DirectoryPath, "Switch.wav");
        WriteWave(local, 12);
        Call(w, "PlayLocalFileAsync", local);
        WaitFor(() => player.Position.TotalSeconds > 0.6 && player.Duration.TotalSeconds is > 11 and < 13,
            "Switching to local media retained the stream duration");
        Assert(Title(w) == "Switch" && Math.Abs(DisplaySeconds(w, 12) - player.Position.TotalSeconds) < 0.4,
            "Wrong track or timeline after source change");
        Console.WriteLine($"Local switch: duration {player.Duration.TotalSeconds:F2}s, position {player.Position.TotalSeconds:F2}s, bar {DisplaySeconds(w, 12):F2}s");
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hwnd, uint message, IntPtr key, IntPtr data);

    private static void PauseFromPlayer(DirectPlayer session, Process child)
    {
        if (session is VlcPlayer)
        {
            var client = (System.Net.Http.HttpClient)typeof(VlcPlayer).GetField("_client", Private)!.GetValue(session)!;
            var listeners = System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners()
                .Where(ep => ep.Port == client.BaseAddress!.Port).ToArray();
            Assert(listeners.Length > 0 && listeners.All(ep => System.Net.IPAddress.IsLoopback(ep.Address)),
                "VLC endpoint not confined to loopback");
            using var reply = client.GetAsync("status.json?command=pl_pause").GetAwaiter().GetResult();
            reply.EnsureSuccessStatusCode();
        }
        else
        {
            child.Refresh();
            var hwnd = child.MainWindowHandle;
            Assert(hwnd != IntPtr.Zero && PostMessage(hwnd, 0x100, 0x20, 0x390001) &&
                PostMessage(hwnd, 0x101, 0x20, unchecked((int)0xc0390001)), "Could not send Space to mpv");
        }
    }

    private static void DirectPlayback(MainWindow w, DirectKind kind)
    {
        var folder = _history.DirectoryPath;
        var first = Path.Combine(folder, "First song.wav");
        var second = Path.Combine(folder, "Second song.flac");
        WriteWave(first, 30);
        const string title = "Kembali ke Rumah — Lagu Kedua dengan Judul yang Panjang";
        using var encoder = Process.Start(new ProcessStartInfo(YouTubeService.ResolveFfmpeg())
        {
            UseShellExecute = false, CreateNoWindow = true,
            ArgumentList = { "-nostdin", "-loglevel", "error", "-i", first, "-t", "20", "-metadata", "title=" + title,
                "-metadata", "artist=Uji Musik", second }
        })!;
        Assert(encoder.WaitForExit(6000) && encoder.ExitCode == 0, "Cannot encode tagged fixture");
        Click(w, "OpenBtn");
        var menu = Control<Button>(w, "OpenBtn").ContextMenu!;
        Assert(menu.IsOpen && menu.Items.OfType<MenuItem>().Any(i => i.IsEnabled && i.Header.ToString()!.Contains(kind.ToString())),
            "Player choice not reachable from Open");
        menu.IsOpen = false;
        w.StartDirect(kind, [first, second]);
        var session = Field<DirectPlayer?>(w, "_direct") ?? throw new Exception("Player did not launch");
        using var child = Process.GetProcessById(session.ProcessId);
        bool Playing() => (string)Control<Button>(w, "PlayBtn").Content == "\uE769";
        WaitFor(() => (Playing() && DisplaySeconds(w, 30) > 0.5) || Field<DirectPlayer?>(w, "_direct") is null,
            "Player timeline did not advance", 15);
        Assert(Playing() && Title(w) == "First song", $"Missing filename fallback: {Title(w)}, {Control<TextBlock>(w, "ArtistText").Text}");
        Assert(Control<TextBlock>(w, "Source").Text == kind.ToString(), "Wrong source label");
        Publish(w, playing: true);
        Assert(Title(w) == "First song", "SMTC replaced the direct player");
        Assert(!Control<Button>(w, "LoopBtn").IsEnabled && !Control<Button>(w, "RepeatBtn").IsEnabled &&
            !Control<Button>(w, "VolumeToggleBtn").IsEnabled, "Built-in controls available on a direct session");
        PauseFromPlayer(session, child);
        WaitFor(() => !Playing() && !child.HasExited, "Widget missed player-side pause");
        Click(w, "PlayBtn");
        WaitFor(() => Playing(), "Could not resume a player-side pause");
        Click(w, "PlayBtn");
        WaitFor(() => !Playing(), "Pause was not acknowledged");
        var paused = DisplaySeconds(w, 30);
        var clock = Stopwatch.StartNew();
        WaitFor(() => clock.ElapsedMilliseconds > 800, "Pause sample timeout");
        Assert(Math.Abs(DisplaySeconds(w, 30) - paused) < 0.2, "Direct playback advanced while paused");
        foreach (var seconds in new[] { 21.5, 6.5 })
        {
            Seek(w, seconds / 30);
            clock.Restart();
            WaitFor(() => clock.ElapsedMilliseconds > 600 && !Playing() && Math.Abs(DisplaySeconds(w, 30) - seconds) < .25,
                $"Player did not settle at {seconds}s");
        }
        paused = 6.5;
        Click(w, "PlayBtn");
        WaitFor(() => Playing() && DisplaySeconds(w, 30) > paused + 0.35, "Resume failed");
        Click(w, "NextBtn");
        WaitFor(() => Title(w) == title && Control<TextBlock>(w, "ArtistText").Text == "Uji Musik",
            "Next did not expose the second track and artist");
        Assert(Math.Abs(Field<double>(w, "_durationSec") - 20) < 1, "Previous duration survived Next");
        Settle(w);
        Assert(VisibleInk(w, "TitleViewport") > 40 && VisibleInk(w, "ArtistViewport") > 40, "Direct metadata rendered blank");
        Capture(w, "direct-" + kind);
        Click(w, "MinimizeBtn");
        Assert(!w.IsVisible && !child.HasExited, "Minimize closed the player");
        w.SummonFromTray();
        Settle(w);
        Click(w, "PrevBtn");
        WaitFor(() => Title(w) == "First song" && Playing(), "Previous did not return to the first file");
        Console.WriteLine($"{kind}: play, pause at {paused:F2}s, resume, next, tagged title, restore and previous OK");
        Control<Slider>(w, "VolumeSlider").Value = 0;
        Call(w, "PlayLocalFileAsync", first);
        WaitFor(() => child.HasExited && Control<TextBlock>(w, "Source").Text == "Local file" &&
            Field<LocalPlayer?>(w, "_local")?.Position.TotalSeconds > 0.2, "Source switch did not close the owned process");
        Assert(Control<Button>(w, "VolumeToggleBtn").IsEnabled, "Volume unavailable after direct session");
        Call(w, "PlayLocalFileAsync", second);
        WaitFor(() => Title(w) == title && Control<TextBlock>(w, "ArtistText").Text == "Uji Musik",
            "Built-in player did not read the tagged title and artist");
        w.StartDirect(kind, [first]);
        WaitFor(() => Playing() && DisplaySeconds(w, 30) > 0.35, "Second launch stalled");
        using var secondChild = Process.GetProcessById(Field<DirectPlayer>(w, "_direct").ProcessId);
        Assert(secondChild.CloseMainWindow(), "No player window to close");
        WaitFor(() => secondChild.HasExited && Title(w) == "Fixture external track", "Player exit did not restore SMTC");
        w.StartDirect(kind, [first]);
        using var cancelled = Process.GetProcessById(Field<DirectPlayer>(w, "_direct").ProcessId);
        Control<MenuItem>(w, "ClosePlayer").RaiseEvent(new System.Windows.RoutedEventArgs(MenuItem.ClickEvent));
        WaitFor(() => cancelled.HasExited && Title(w) == "Fixture external track", "Closing during startup leaked a session");
        Console.WriteLine($"{kind}: player-side pause, source replacement, player exit and cancellation OK");
    }

    private static void ExternalPlayback(MainWindow w, string app)
    {
        var x86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var x64 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var executable = app switch
        {
            "Chrome" => Path.Combine(x64, @"Google\Chrome\Application\chrome.exe"),
            "Edge" => Path.Combine(x86, @"Microsoft\Edge\Application\msedge.exe"),
            _ => throw new ArgumentException("Unsupported browser")
        };
        var key = "WidgetTest" + Guid.NewGuid().ToString("N")[..8];
        var folder = _history.DirectoryPath;
        var wav = Path.Combine(folder, key + ".wav");
        WriteWave(wav, 60);
        var start = new ProcessStartInfo(executable) { UseShellExecute = false };
        {
            var html = Path.Combine(folder, "audio.html");
            File.WriteAllText(html, $$"""
                <!doctype html><meta charset="utf-8"><title>{{key}}</title>
                <audio controls preload="auto" src="{{key}}.wav"></audio>
                <script>
                const a = document.querySelector('audio'), media = navigator.mediaSession;
                let track = 1;
                function metadata(){media.metadata = new MediaMetadata({title:'{{key}}' + track,artist:'WidgetTest'});}
                metadata();
                media.setActionHandler('play', () => a.play());
                media.setActionHandler('pause', () => a.pause());
                media.setActionHandler('seekto', d => a.currentTime = d.seekTime);
                media.setActionHandler('nexttrack', () => {track=2;metadata();a.currentTime=35;a.playbackRate=1.5;});
                media.setActionHandler('previoustrack', () => {track=1;metadata();a.currentTime=5;a.playbackRate=1;});
                const report = setInterval(() => {document.title='{{key}}:' + a.currentTime.toFixed(3) + ':' + (a.paused?'P':'R') + ':' + Date.now();}, 50);
                a.play().catch(error => {
                    clearInterval(report);
                    document.title = '{{key}}:error:' + error.name;
                });
                </script>
                """);
            start.ArgumentList.Add("--user-data-dir=" + Path.Combine(folder, "browser"));
            start.ArgumentList.Add("--no-first-run");
            start.ArgumentList.Add("--no-default-browser-check");
            start.ArgumentList.Add("--disable-background-networking");
            // An occluded Chromium test window can defer even a local audio load at readyState 0.
            start.ArgumentList.Add("--disable-features=CalculateNativeWinOcclusion");
            start.ArgumentList.Add("--disable-backgrounding-occluded-windows");
            start.ArgumentList.Add("--disable-background-timer-throttling");
            start.ArgumentList.Add("--disable-renderer-backgrounding");
            start.ArgumentList.Add("--autoplay-policy=no-user-gesture-required");
            start.ArgumentList.Add("--app=" + new Uri(html).AbsoluteUri);
        }
        using var process = Process.Start(start)!;
        try
        {
            var service = Field<MediaService>(w, "_media");
            MediaSnapshot? current = null;
            service.Changed += s =>
            {
                current = s;
                if (s.Title.StartsWith(key, StringComparison.Ordinal)) Call(w, "Render", s);
            };
            var init = service.InitializeAsync();
            WaitFor(() => init.IsCompleted, "SMTC unavailable");
            init.GetAwaiter().GetResult();
            Field<DispatcherTimer>(w, "_timer").Start();
            bool Ours() => current?.Title.StartsWith(key, StringComparison.Ordinal) == true && Title(w) == current.Title;
            double ReadTime(string state)
            {
                process.Refresh();
                var m = Regex.Match(process.MainWindowTitle, key + @":([0-9.]+):" + state + @":(\d+)");
                if (!m.Success) return -1;
                var age = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - long.Parse(m.Groups[2].Value);
                return age is >= 0 and <= 150 ? double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : -1;
            }
            string? startError = null;
            WaitFor(() =>
            {
                process.Refresh();
                var failure = Regex.Match(process.MainWindowTitle, key + @":error:(\w+)");
                if (failure.Success) startError = failure.Groups[1].Value;
                return startError != null || (Ours() && current!.IsPlaying);
            }, $"{app} did not become the active SMTC session for the test track", 14);
            Assert(startError is null, $"{app} audio start: {startError}");
            Console.WriteLine($"{app}: detected {current!.SourceApp}, duration {current.Duration.TotalSeconds:F2}s");
            void Command(string button)
            {
                Assert(Ours() && !process.HasExited, "Test session is no longer current; refusing to control other media");
                Click(w, button);
            }
            double Sample(string action, string state, double min)
            {
                double position = -1;
                WaitFor(() => (position = ReadTime(state)) >= min && Ours(), $"{app} failed to {action}");
                var bar = DisplaySeconds(w, 60);
                Console.WriteLine($"{app} {action}: media {position:F3}s, bar {bar:F3}s, diff {bar - position:F3}s");
                return Math.Abs(position - bar);
            }
            var play = Sample("play", "R", 2);
            Assert(Ours(), "Lost the test session before seek");
            if (Control<Slider>(w, "Progress").IsEnabled)
            {
                Seek(w, .2);
                WaitFor(() => Ours() && ReadTime("R") is >= 11.9 and < 14, "Browser did not seek while playing");
                Console.WriteLine($"{app}: playing SMTC seek to 12s acknowledged");
            }
            Command("PlayBtn");
            WaitFor(() => ReadTime("P") >= 1, $"{app} did not pause the audio element");
            Assert(Ours(), $"{app} paused, but Windows selected another media session. Refusing to control it.");
            var pause = Sample("pause", "P", 1);
            var paused = DisplaySeconds(w, 60);
            var clock = Stopwatch.StartNew();
            WaitFor(() => clock.ElapsedMilliseconds > 1000, "Pause check timeout");
            var hold = Sample("hold", "P", 1);
            Assert(Ours(), "Lost the test session");
            if (Control<Slider>(w, "Progress").IsEnabled)
            {
                Seek(w, .4);
                WaitFor(() => ReadTime("P") is > 23 and < 25 && Ours(), "Browser seek not applied");
                paused = 24;
                Console.WriteLine($"{app}: paused SMTC seek to 24s acknowledged");
            }
            else Console.WriteLine($"{app}: SMTC position control unavailable");
            Command("PlayBtn");
            var resume = Sample("resume", "R", paused + 1.3);
            Command("NextBtn");
            var next = Sample("seek forward at 1.5x", "R", 38);
            Command("PrevBtn");
            WaitFor(() => ReadTime("R") is > 5 and < 10 && Title(w) == key + "1", "Previous did not seek back");
            var prev = Sample("seek back", "R", 6);
            Capture(w, "external-" + app);
            Assert(new[] { play, pause, hold, resume, next, prev }.Max() < 0.45, "External timeline drift");
        }
        finally
        {
            if (!process.HasExited && !process.CloseMainWindow()) process.Kill(entireProcessTree: true);
            if (!process.WaitForExit(4000)) { process.Kill(entireProcessTree: true); process.WaitForExit(3000); }
        }
    }
}
