using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Win32;

namespace MusicWidget;

public enum UiLanguage { En, Id }

/// <summary>A row in the list: a YouTube result, a played-history track, or a search suggestion.</summary>
public sealed class PlayerItem
{
    public required string Display { get; init; }
    public YtResult? Track { get; init; }      // playable (result or played history)
    public string? Query { get; init; }         // search suggestion
    public bool Deletable { get; init; }        // history items show the x button
    public string? Subtitle { get; init; }
    public Visibility DeleteVisibility => Deletable ? Visibility.Visible : Visibility.Collapsed;
    public Visibility PreviewVisibility => Track is not null ? Visibility.Visible : Visibility.Collapsed;
    public Visibility SubtitleVisibility => string.IsNullOrWhiteSpace(Subtitle) ? Visibility.Collapsed : Visibility.Visible;
    public string PreviewGlyph => "♫";
    public override string ToString() => Display;  // accessible name = visible text
}

public partial class MainWindow : Window
{
    private const double CompactWidgetWidth = 340;
    private const double ExpandedWidgetWidth = 520;

    private readonly MediaService _media = new();
    private readonly HistoryStore _history;
    private readonly string _languageFile;
    private MediaSnapshot? _external;
    private bool _closed;
    private bool _marqueeQueued;
    private bool _listHidden;
    private LocalPlayer? _local;
    private DirectPlayer? _direct;
    private TrayIcon? _tray;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private double _durationSec;
    private bool _autoStart;
    private bool _manualHide;      // Hide and Minimize both suppress auto-show until an explicit summon
    private bool _isExpanded;
    private double _widthBeforeExpand = CompactWidgetWidth;

    // Queue of tracks to auto-advance through; index of the current track.
    private IReadOnlyList<YtResult> _queue = Array.Empty<YtResult>();
    private int _queueIndex = -1;
    private readonly YouTubeLookahead _lookahead = new();
    private bool _playAll;
    private YtResult? _lastTrack;
    private string? _lastFile;
    private string? _pendingFile;
    private enum LoadStage { None, Opening, Connecting, Buffering }
    private LoadStage _loadStage;
    private string? _artist;
    private CancellationTokenSource? _resolveRequest;
    private CancellationTokenSource? _searchRequest;
    private bool _ownedPlaybackActive;
    private int _playGeneration;    // ignores stale async YouTube/local load completions
    private int _searchGeneration;  // ignores stale YouTube search completions
    private enum ListView { Results, Suggestions, History }
    private ListView _listView;
    private IReadOnlyList<YtResult> _searchResults = Array.Empty<YtResult>();
    private bool _hasSearched;
    private bool _searchPending;
    private string? _searchError;
    private bool _updatingVolumeUi; // prevents slider sync from setting volume recursively
    private double _widgetVolume = 1.0; // persisted slider value for the widget-owned player
    private UiLanguage _language;
    private bool IsIndonesian => _language == UiLanguage.Id;
    private bool _userMoved;        // user dragged the window; keep their position, just don't clip

    public MainWindow() : this(new HistoryStore(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MusicWidget"))) { }

    public MainWindow(HistoryStore history) : this(history, false) { }

    internal MainWindow(HistoryStore history, bool probe)
    {
        _history = history;
        _languageFile = Path.Combine(history.DirectoryPath, "language.txt");
        _language = LoadLanguage();
        InitializeComponent();
        _sceneryTimer.Tick += RotateScene;
        VersionLabel.Text = $"v{typeof(MainWindow).Assembly.GetName().Version!.ToString(3)}";
        ApplySettings(WidgetSettings.Load(SettingsPath));
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape || !SettingsPanel.IsVisible) return;
            CloseSettings();
            SettingsBtn.Focus();
            e.Handled = true;
        };
        ApplyLanguage();
        // Boot auto-start (from Startup shortcut) stays hidden until music; manual launch shows now.
        _autoStart = Environment.GetCommandLineArgs().Any(a =>
            a.Equals("--autostart", StringComparison.OrdinalIgnoreCase));
        if (!probe) Loaded += OnLoaded;
        Closed += OnClosed;
        _timer.Tick += OnTick;
        IsVisibleChanged += (_, _) =>
        {
            SyncSceneTimer();
            if (IsVisible) QueueMarqueeUpdate();
            else
            {
                StopMarquee(TitleTransform, TitleCopy);
                StopMarquee(ArtistTransform, ArtistCopy);
            }
        };
        TitleViewport.SizeChanged += (_, _) => QueueMarqueeUpdate();
        ArtistViewport.SizeChanged += (_, _) => QueueMarqueeUpdate();
        TitleText.SizeChanged += (_, _) => ResetMarquee(TitleTransform, TitleCopy);
        ArtistText.SizeChanged += (_, _) => ResetMarquee(ArtistTransform, ArtistCopy);
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _closed = true;
        _updateTimer.Stop();
        _sceneryTimer.Stop();
        _updateRequest?.Cancel();
        SaveSettings();
        _timer.Stop();
        _searchGeneration++;
        _playGeneration++;
        _searchRequest?.Cancel();
        _resolveRequest?.Cancel();
        _lookahead.CancelNext();
        StopDirect();
        _media.Dispose();
        _local?.Dispose();
        _tray?.Dispose();
        _tray = null;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnLoaded;
        PositionNearTray();
        _tray = new TrayIcon(onShow: SummonWidget, onHide: HideManually, onExit: () => ExitWidget());
        if (_autoStart) Hide();          // boot: wait for music
        else SummonWidget();             // manual launch: show immediately (usable even when idle)

        _media.Changed += Render;
        IsVisibleChanged += (_, _) =>
        {
            _timer.IsEnabled = IsVisible && !_closed;
            if (_timer.IsEnabled) OnTick(this, EventArgs.Empty);
        };
        _timer.IsEnabled = IsVisible;
        UpdateVolumeDisplay();
        StartUpdates();
        try
        {
            await _media.InitializeAsync();
        }
        catch (Exception ex)
        {
            if (_closed || _ownedPlaybackActive) return;
            SetTitleText(Text("SMTC unavailable", "SMTC tidak tersedia"));
            SetArtistText(ex.Message);
        }
    }

    private UiLanguage LoadLanguage()
    {
        try
        {
            var value = File.Exists(_languageFile) ? File.ReadAllText(_languageFile).Trim() : "en";
            return value.Equals("id", StringComparison.OrdinalIgnoreCase) ? UiLanguage.Id : UiLanguage.En;
        }
        catch { return UiLanguage.En; }
    }

    private void SaveLanguage()
    {
        try
        {
            Directory.CreateDirectory(_history.DirectoryPath);
            File.WriteAllText(_languageFile, IsIndonesian ? "id" : "en");
        }
        catch { }
    }

    private string Text(string en, string id) => IsIndonesian ? id : en;

    private void ApplyLanguage()
    {
        if (LangBtn is null) return;

        TranslateSettings();
        RefreshArtist();
        LangBtn.Content = IsIndonesian ? "EN" : "ID";
        LangBtn.ToolTip = IsIndonesian ? "Switch to English" : "Ganti ke Bahasa Indonesia";
        SearchBtn.ToolTip = Text("Search YouTube", "Cari YouTube");
        OpenBtn.ToolTip = Text("Open local media file", "Buka file media lokal");
        OpenBuiltIn.Header = Text("Built-in player…", "Pemutar bawaan…");
        OpenVlc.Header = Text("Open with VLC…", "Buka dengan VLC…");
        OpenMpv.Header = Text("Open with mpv…", "Buka dengan mpv…");
        ClosePlayer.Header = Text("Close external player", "Tutup pemutar eksternal");
        MinimizeBtn.ToolTip = Text("Minimize to tray", "Minimize ke tray");
        MaximizeBtn.ToolTip = _isExpanded
            ? Text("Restore compact size", "Kembalikan ukuran kecil")
            : Text("Maximize widget width", "Perbesar widget");
        System.Windows.Automation.AutomationProperties.SetName(LeftResizeGrip, Text("Resize left edge", "Ubah ukuran sisi kiri"));
        System.Windows.Automation.AutomationProperties.SetName(RightResizeGrip, Text("Resize right edge", "Ubah ukuran sisi kanan"));
        HideBtn.ToolTip = Text("Hide until unhide from tray", "Sembunyikan sampai di-unhide dari tray");
        RepeatBtn.ToolTip = Text("Repeat last track", "Putar ulang lagu terakhir");
        LoopBtn.ToolTip = Text("Loop this track", "Loop lagu ini");
        VolumeToggleBtn.ToolTip = Text("Show/hide volume", "Tampilkan/sembunyikan volume");
        VolumeSlider.ToolTip = Text("Drag to adjust volume", "Geser untuk mengatur volume");
        VolumeLabel.Text = Text("Vol", "Vol");
        Boost.ToolTip = Text("Built-in player: allow up to 200%", "Pemutar bawaan: hingga 200%");
        System.Windows.Automation.AutomationProperties.SetName(Progress, Text("Playback position", "Posisi pemutaran"));
        System.Windows.Automation.AutomationProperties.SetHelpText(ElapsedText, Text("Elapsed time", "Waktu berjalan"));
        System.Windows.Automation.AutomationProperties.SetHelpText(DurationText, Text("Total duration", "Durasi total"));
        System.Windows.Automation.AutomationProperties.SetName(VolumeSlider, Text("Player volume", "Volume pemutar"));
        TabResults.Content = Text("Results", "Hasil");
        TabPlayed.Content = Text("History", "Riwayat");
        PlayAllBtn.Content = Text("\u25B6 Play all", "\u25B6 Putar semua");
        PlayAllBtn.ToolTip = Text("Play all from the list", "Putar semua dari daftar");
        UpdateResultsToggleText();
        RefreshList();
        QueueMarqueeUpdate();
    }

    private void OnToggleLanguage(object sender, RoutedEventArgs e)
    {
        _language = IsIndonesian ? UiLanguage.En : UiLanguage.Id;
        SaveLanguage();
        ApplyLanguage();
    }

    private void AttachLocalPlayerHandlers(LocalPlayer player)
    {
        player.Opened += () =>
        {
            SetLoadStage(LoadStage.None);
            _lastFile = _pendingFile;
            _lastTrack = _queueIndex >= 0 ? _queue[_queueIndex] : null;
            if (_lastTrack is null) return;
            _history.AddPlayed(_lastTrack);
            if (_playAll && _queueIndex + 1 < _queue.Count)
                _lookahead.Prepare(_queue[_queueIndex + 1].Id);
            if (_listView == ListView.History || (_listView == ListView.Suggestions && string.IsNullOrWhiteSpace(SearchBox.Text)))
                RefreshList();
        };
        player.Ended += OnOwnedPlaybackEnded;
        player.PreviousRequested += PreviousOwned;
        player.Failed += HandleOwnedPlaybackFailure;
    }

    private void OnOwnedPlaybackEnded()
    {
        if (_queueIndex >= 0 && _queueIndex + 1 < _queue.Count)
        {
            PlayQueueIndex(_queueIndex + 1);
            return;
        }
        StopOwned();
        Render(_external ?? new MediaSnapshot("", "", "", false, false, null, TimeSpan.Zero, TimeSpan.Zero));
    }

    private void StopOwned()
    {
        _playGeneration++;
        StopDirect();
        _resolveRequest?.Cancel();
        _lookahead.CancelNext();
        _playAll = false;
        _local?.Stop();
        _ownedPlaybackActive = false;
        SetLoadStage(LoadStage.None);
        _queue = Array.Empty<YtResult>();
        _queueIndex = -1;
        _pendingFile = null;
        _durationSec = 0;
        UpdateProgress(0);
        PlayBtn.Content = "\uE768";
    }

    private void HandleOwnedPlaybackFailure(string message) =>
        HandleFailure(Text("Playback failed", "Gagal memutar media"), message);

    private void HandleFailure(string title, string message)
    {
        if (_queueIndex >= 0 && _queueIndex + 1 < _queue.Count)
        {
            PlayQueueIndex(_queueIndex + 1);
            return;
        }
        StopOwned();
        SetTitleText(title);
        SetArtistText(message);
    }

    private void Render(MediaSnapshot s)
    {
        if (_closed || string.Equals(s.SourceApp, "MusicWidget", StringComparison.OrdinalIgnoreCase)) return;
        _external = s;
        var suppressAutoShow = _manualHide;
        if (_ownedPlaybackActive) return;

        // Auto-hide when nothing is playing (unless searching or our own queue is active).
        if (!s.HasSession)
        {
            SetTitleText(Text("No media playing", "Tidak ada yang diputar"));
            SetArtistText("");
            Source.Text = Text("Music", "Musik");
            Art.Source = null;
            _durationSec = 0;
            UpdateProgress(0);
            PlayBtn.Content = "\uE768"; // play glyph
            if ((suppressAutoShow || (!SettingsPanel.IsVisible && !SearchPanel.IsVisible)) && IsVisible) Hide();
            return;
        }

        if (!IsVisible && !suppressAutoShow && s.IsPlaying)
            Show();
        else if (IsVisible && suppressAutoShow)
        {
            Hide();
        }
        DisplaySnapshot(s);
    }

    private void DisplaySnapshot(MediaSnapshot s)
    {
        Source.Text = string.IsNullOrWhiteSpace(s.SourceApp) ? Text("Music", "Musik") : s.SourceApp;
        SetTitleText(string.IsNullOrWhiteSpace(s.Title) ? Source.Text : s.Title);
        SetArtistText(s.Artist);
        Art.Source = s.Thumbnail;
        PlayBtn.Content = s.IsPlaying ? "\uE769" : "\uE768"; // pause : play
        if (Progress.IsMouseCaptured && (_seekTitle != TitleText.Text || (!_ownedPlaybackActive && _seekRevision != _media.Revision)))
            Progress.ReleaseMouseCapture();
        _durationSec = s.Duration.TotalSeconds;
        UpdateProgress(s.Position.TotalSeconds);
    }

    private bool _syncingProgress;
    private int _seekRevision;
    private string? _seekTitle;

    private long _shownElapsed = -1;
    private long _shownDuration = -1;

    private static void ShowTime(TextBlock label, ref long shown, long seconds)
    {
        if (shown == seconds) return;
        shown = seconds;
        label.Text = seconds switch
        {
            < 0 => "--:--",
            < 3600 => $"{seconds / 60}:{seconds % 60:00}",
            _ => $"{seconds / 3600}:{seconds / 60 % 60:00}:{seconds % 60:00}"
        };
    }

    private void UpdateProgress(double posSec)
    {
        var enabled = _durationSec > 0 && (_ownedPlaybackActive ? _direct != null || _local?.CanSeek == true : _media.CanSeek);
        if (!enabled && Progress.IsMouseCaptured) Progress.ReleaseMouseCapture();
        if (Progress.IsMouseCaptured) return;
        if (Progress.IsEnabled != enabled) Progress.IsEnabled = enabled;
        if (enabled && Progress.SmallChange != 5 / _durationSec)
        {
            Progress.SmallChange = 5 / _durationSec;
            Progress.LargeChange = 15 / _durationSec;
        }
        var bounded = _durationSec > 0;
        var position = bounded ? Math.Clamp(posSec, 0, _durationSec) : posSec;
        ShowTime(ElapsedText, ref _shownElapsed, bounded || position > 0 ? (long)position : -1);
        ShowTime(DurationText, ref _shownDuration, bounded ? (long)_durationSec : -1);
        var fraction = bounded ? position / _durationSec : 0;
        if (Progress.Value == fraction) return;
        _syncingProgress = true;
        try { Progress.Value = fraction; }
        finally { _syncingProgress = false; }
    }

    private void BeginSeek(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        Progress.Focus();
        _seekRevision = _media.Revision;
        _seekTitle = TitleText.Text;
        if (Progress.CaptureMouse()) PreviewPosition(e);
    }

    private void MoveSeek(object sender, MouseEventArgs e)
    {
        if (Progress.IsMouseCaptured) PreviewPosition(e);
    }

    private void PreviewPosition(MouseEventArgs e) =>
        Progress.Value = Math.Clamp(e.GetPosition(Progress).X / Progress.ActualWidth, 0, 1);

    private void EndSeek(object sender, MouseButtonEventArgs e)
    {
        if (!Progress.IsMouseCaptured) return;
        e.Handled = true;
        PreviewPosition(e);
        Progress.ReleaseMouseCapture();
        if (_ownedPlaybackActive || _seekRevision == _media.Revision) CommitSeek();
    }

    private void SeekChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_syncingProgress || !Progress.IsEnabled) return;
        ShowTime(ElapsedText, ref _shownElapsed, (long)(e.NewValue * _durationSec));
        if (!Progress.IsMouseCaptured) CommitSeek();
    }

    private void CommitSeek()
    {
        var seconds = Math.Min(Progress.Value * _durationSec, Math.Max(0, _durationSec - .1));
        if (_direct is not null) _direct.Send(Transport.Seek, seconds);
        else if (_ownedPlaybackActive) _local?.Seek(TimeSpan.FromSeconds(seconds));
        else _ = _media.SeekAsync(TimeSpan.FromSeconds(seconds));
    }

    private void SetTitleText(string? text) => SetMarqueeText(TitleText, TitleTransform, TitleCopy, text);
    private void SetArtistText(string? text)
    {
        _artist = text;
        RefreshArtist();
    }

    private void SetLoadStage(LoadStage stage)
    {
        if (_loadStage == stage) return;
        _loadStage = stage;
        RefreshArtist();
    }

    // Tags can arrive before MediaOpened. Keep them behind the loading status until then.
    private void RefreshArtist() => SetMarqueeText(ArtistText, ArtistTransform, ArtistCopy, _loadStage switch
    {
        LoadStage.Opening => Text("Opening file…", "Membuka file…"),
        LoadStage.Connecting => Text("Connecting to YouTube…", "Menghubungi YouTube…"),
        LoadStage.Buffering => Text("Preparing audio…", "Menyiapkan audio…"),
        _ => _artist
    });

    private void SetMarqueeText(TextBlock original, TranslateTransform transform, TextBlock copy, string? text)
    {
        if (original.Text == text) return;
        var value = text?.ReplaceLineEndings(" ").Replace('\t', ' ').Trim() ?? "";
        if (original.Text == value) return;
        original.Text = value;
        ResetMarquee(transform, copy);
    }

    private void ResetMarquee(TranslateTransform transform, TextBlock copy)
    {
        StopMarquee(transform, copy);
        QueueMarqueeUpdate();
    }

    private void QueueMarqueeUpdate()
    {
        if (_closed || _marqueeQueued || !IsVisible) return;
        _marqueeQueued = true;
        _ = Dispatcher.BeginInvoke(new Action(UpdateMarquees), DispatcherPriority.Loaded);
    }

    private void UpdateMarquees()
    {
        _marqueeQueued = false;
        if (!IsVisible) return;
        UpdateMarquee(TitleViewport, TitleText, TitleCopy, TitleTransform, 26);
        UpdateMarquee(ArtistViewport, ArtistText, ArtistCopy, ArtistTransform, 22);
    }

    private void UpdateMarquee(Canvas viewport, TextBlock text, TextBlock copy,
                                      TranslateTransform transform, double speed)
    {
        // Canvas gives the strip its natural width. Only the viewport clips the moving pair.
        if (!_settings.Scroll || !SystemParameters.ClientAreaAnimation || viewport.ActualWidth <= 0 || text.ActualWidth <= viewport.ActualWidth)
        {
            StopMarquee(transform, copy);
            return;
        }
        if (transform.HasAnimatedProperties) return;
        copy.Visibility = Visibility.Visible;
        var cycle = text.ActualWidth + copy.Margin.Left;
        transform.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation
        {
            From = 0,
            To = -cycle,
            Duration = TimeSpan.FromSeconds(cycle / speed),
            BeginTime = TimeSpan.FromSeconds(0.7),
            RepeatBehavior = RepeatBehavior.Forever
        });
    }

    private static void StopMarquee(TranslateTransform transform, TextBlock copy)
    {
        if (transform.HasAnimatedProperties) transform.BeginAnimation(TranslateTransform.XProperty, null);
        transform.X = 0;
        copy.Visibility = Visibility.Collapsed;
    }

    // Sample the actual player clock; dispatcher ticks are not a time source.
    private void OnTick(object? sender, EventArgs e)
    {
        if (_direct is not null) return;
        if (_ownedPlaybackActive)
        {
            if (_local is null) return;
            PlayBtn.Content = _local.IsPlaying ? "\uE769" : "\uE768";
            _durationSec = _local.Duration.TotalSeconds;
            UpdateProgress(_local.Position.TotalSeconds);
            return;
        }

        var s = _media.PollTimeline();
        if (s is not { } timeline) return;
        PlayBtn.Content = timeline.IsPlaying ? "\uE769" : "\uE768";
        _durationSec = timeline.Duration.TotalSeconds;
        UpdateProgress(timeline.Position.TotalSeconds);
    }

    private async void OnPlayPause(object sender, RoutedEventArgs e)
    {
        if (_direct is not null) { _direct.Send(Transport.Toggle); return; }
        if (_ownedPlaybackActive)
        {
            _local?.TogglePlayPause();
            OnTick(this, EventArgs.Empty);
            return;
        }
        await _media.PlayPauseAsync();
    }

    private async void OnPrev(object sender, RoutedEventArgs e)
    {
        if (_direct is not null) { _direct.Send(Transport.Previous); return; }
        if (_ownedPlaybackActive) { PreviousOwned(); return; }
        await _media.PreviousAsync();
    }

    private void PreviousOwned()
    {
        if (_queueIndex > 0) PlayQueueIndex(_queueIndex - 1);
        else _local?.Restart();
    }

    private async void OnNext(object sender, RoutedEventArgs e)
    {
        if (_direct is not null) { _direct.Send(Transport.Next); return; }
        if (_ownedPlaybackActive) { OnOwnedPlaybackEnded(); return; }
        await _media.NextAsync();
    }

    // Bring the widget up on demand (from tray), opening search so it's usable when idle.
    private void SummonWidget()
    {
        if (_closed) return;
        _manualHide = false;
        var openSearch = SettingsPanel.Visibility != Visibility.Visible && SearchPanel.Visibility != Visibility.Visible;
        if (openSearch) SearchPanel.Visibility = Visibility.Visible;
        Show();
        // A native/system minimize must be restored only after the HWND is visible.
        if (WindowState != WindowState.Normal) WindowState = WindowState.Normal;
        // Focus and position after SizeToContent applies the search panel's height.
        _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_manualHide || !IsVisible) return;
            if (openSearch)
            {
                Results.Visibility = Visibility.Collapsed;
                UpdateResultsToggleText();
                SearchBox.Focus();
                RefreshList();
            }
            Activate();
            UpdateVolumeDisplay();
            if (_userMoved) ClampOnScreen();
            else PositionNearTray();
        }), DispatcherPriority.Loaded);
    }

    // Called when a second launch (shortcut/taskbar click) signals this running instance.
    public void SummonFromTray() => SummonWidget();

    private void HideManually()
    {
        _manualHide = true;
        Hide();
    }

    private void OnHide(object sender, RoutedEventArgs e) => HideManually();

    private void OnMinimize(object sender, RoutedEventArgs e) => HideManually();

    private void OnToggleMaximize(object sender, RoutedEventArgs e)
    {
        _isExpanded = !_isExpanded;
        if (_isExpanded) _widthBeforeExpand = ActualWidth;
        Width = _isExpanded
            ? Math.Min(GetWorkArea().Width - 24, Math.Max(ExpandedWidgetWidth, _widthBeforeExpand + 180))
            : _widthBeforeExpand;
        MaximizeBtn.Content = _isExpanded ? "\uE923" : "\uE922"; // restore : maximize
        MaximizeBtn.ToolTip = _isExpanded
            ? Text("Restore compact size", "Kembalikan ukuran kecil")
            : Text("Maximize widget width", "Perbesar widget");
        _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!_userMoved) PositionNearTray();
            else ClampOnScreen();
            QueueMarqueeUpdate();
        }), DispatcherPriority.Loaded);
    }

    private void OnOpenFile(object sender, RoutedEventArgs e)
    {
        var menu = OpenBtn.ContextMenu;
        menu.PlacementTarget = OpenBtn;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private async void OnChoosePlayer(object sender, RoutedEventArgs e)
    {
        DirectKind? kind = sender == OpenVlc ? DirectKind.VLC : sender == OpenMpv ? DirectKind.mpv : null;
        var dlg = new OpenFileDialog
        {
            Title = Text("Choose local music/video", "Pilih musik/video lokal"),
            Filter = LocalPlayer.OpenDialogFilter,
            Multiselect = kind.HasValue
        };
        if (dlg.ShowDialog(this) != true || _closed) return;
        if (kind.HasValue) StartDirect(kind.Value, dlg.FileNames);
        else await PlayLocalFileAsync(dlg.FileName);
    }

    internal void StartDirect(DirectKind kind, string[] files)
    {
        StopOwned();
        Art.Source = null;
        Source.Text = kind.ToString();
        SetTitleText(Path.GetFileNameWithoutExtension(files[0]));
        SetLoadStage(LoadStage.Opening);
        try { _direct = DirectPlayer.Start(kind, files); }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or InvalidOperationException
            or System.Net.Sockets.SocketException or UnauthorizedAccessException)
        {
            HandleFailure(Text($"Cannot open {kind}", $"Tidak dapat membuka {kind}"),
                Text("Check the installation and PATH.", "Periksa instalasi dan PATH."));
            return;
        }
        _ownedPlaybackActive = true;
        VolumePanel.Visibility = Visibility.Collapsed;
        VolumeToggleBtn.ClearValue(ForegroundProperty);
        RepeatBtn.IsEnabled = LoopBtn.IsEnabled = VolumeToggleBtn.IsEnabled = false;
        ClosePlayer.Visibility = Visibility.Visible;
        _ = ObserveDirectAsync(_direct);
    }

    private async Task ObserveDirectAsync(DirectPlayer player)
    {
        try
        {
            await player.MonitorAsync(snapshot =>
            {
                if (_direct != player) return;
                DisplaySnapshot(snapshot);
                SetLoadStage(LoadStage.None);
            });
        }
        catch (Exception ex)
        {
            if (_direct != player) return;
            System.Diagnostics.Trace.WriteLine($"Player control unavailable: {ex.GetType().Name}");
            HandleFailure(Text("Player disconnected", "Koneksi pemutar terputus"),
                Text("Reopen the file to reconnect.", "Buka kembali file untuk menyambung."));
            return;
        }
        if (_direct == player) OnOwnedPlaybackEnded();
    }

    private void OnClosePlayer(object sender, RoutedEventArgs e)
    {
        if (_direct is not null) OnOwnedPlaybackEnded();
    }

    private void StopDirect()
    {
        if (_direct is not { } player) return;
        _direct = null;
        player.Dispose();
        RepeatBtn.IsEnabled = LoopBtn.IsEnabled = VolumeToggleBtn.IsEnabled = true;
        ClosePlayer.Visibility = Visibility.Collapsed;
    }

    private async Task PlayLocalFileAsync(string path)
    {
        StopOwned();
        var generation = _playGeneration;
        _pendingFile = path;
        _ownedPlaybackActive = true;
        Art.Source = null;
        SetTitleText(Path.GetFileNameWithoutExtension(path));
        SetLoadStage(LoadStage.Opening);
        SetArtistText(null);
        Source.Text = Text("Local file", "File lokal");
        QueueMarqueeUpdate();
        try
        {
            var pl = EnsurePlayer();
            if (pl is null) { HandleOwnedPlaybackFailure(Text("Player unavailable", "Pemutar tidak tersedia")); return; }
            pl.Equalizer = _settings.Eq;
            await pl.PlayFileAsync(path);
            if (generation != _playGeneration) return;
            if (!_ownedPlaybackActive) return;
            PlayBtn.Content = pl.IsPlaying ? "\uE769" : "\uE768";
        }
        catch (Exception ex)
        {
            if (generation == _playGeneration) HandleOwnedPlaybackFailure(ex.Message);
            return;
        }

        try
        {
            var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(path);
            var tags = await file.Properties.GetMusicPropertiesAsync();
            if (generation != _playGeneration) return;
            if (!string.IsNullOrWhiteSpace(tags.Title) && tags.Title != file.Name) SetTitleText(tags.Title);
            SetArtistText(string.IsNullOrWhiteSpace(tags.Artist) ? tags.AlbumArtist : tags.Artist);
        }
        catch (Exception ex) { System.Diagnostics.Trace.WriteLine($"Local metadata unavailable: {ex.GetType().Name}"); }
    }

    // Do not register a local SMTC session until the user needs the player.
    private LocalPlayer? EnsurePlayer()
    {
        if (_local is null)
        {
            try
            {
                _local = new LocalPlayer(new WindowInteropHelper(this).EnsureHandle()) { Volume = _widgetVolume };
                AttachLocalPlayerHandlers(_local);
            }
            catch { return null; }
        }
        return _local;
    }

    private void OnDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState != MouseButtonState.Pressed) return;
        DragMove();
        _userMoved = true;
        ClampOnScreen();
    }

    private void OnResizeStarted(object sender, DragStartedEventArgs e) => _userMoved = true;

    private void OnResizeDelta(object sender, DragDeltaEventArgs e)
    {
        ResizeHorizontally(ReferenceEquals(sender, LeftResizeGrip), e.HorizontalChange);
        e.Handled = true;
    }

    private void OnResizeCompleted(object sender, DragCompletedEventArgs e) => ClampOnScreen();

    private void OnResizeKey(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Left or Key.Right)) return;
        ResizeHorizontally(ReferenceEquals(sender, LeftResizeGrip), e.Key == Key.Left ? -16 : 16);
        e.Handled = true;
    }

    private void ResizeHorizontally(bool leftEdge, double delta)
    {
        _userMoved = true;
        var wa = GetWorkArea();
        if (leftEdge)
        {
            var right = Left + ActualWidth;
            var minLeft = Math.Max(wa.Left, right - MaxWidth);
            var left = Math.Clamp(Left + delta, minLeft, Math.Max(minLeft, right - MinWidth));
            Width = right - left;
            Left = left;
        }
        else Width = Math.Clamp(ActualWidth + delta, MinWidth, Math.Max(MinWidth, wa.Right - Left));
    }

    // Window height changes (search panel, results filling in, tab switches) must never push
    // content off-screen. Re-anchor on every size change so the bottom stays on-screen.
    private void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (WindowState != WindowState.Normal) return;
        MaxWidth = Math.Max(MinWidth, GetWorkArea().Width - 24);
        if (_userMoved) ClampOnScreen();
        else PositionNearTray();
    }

    private void OnToggleSearch(object sender, RoutedEventArgs e)
    {
        CloseSettings();
        if (SearchPanel.Visibility == Visibility.Visible && SearchBox.Text.Trim().Length > 0)
        {
            DoSearch();
            return;
        }
        bool show = SearchPanel.Visibility != Visibility.Visible;
        SearchPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (show)
        {
            Results.Visibility = Visibility.Collapsed;
            UpdateResultsToggleText();
            SearchBox.Focus();
            RefreshList();
        }
    }

    private void OnSearchKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) DoSearch();
    }

    // Autocomplete: as the user types, show matching past searches (or played history when empty).
    private bool _suppressTextChange;
    private void OnSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressTextChange) return;
        _searchGeneration++;
        _searchRequest?.Cancel();
        _searchPending = false;
        ShowSuggestions(SearchBox.Text);
        if (!_listHidden && Results.Items.Count > 0)
        {
            Results.Visibility = Visibility.Visible;
            UpdateResultsToggleText();
        }
    }

    private void ShowSuggestions(string prefix)
    {
        _listView = ListView.Suggestions;
        prefix = prefix.Trim();
        Results.Items.Clear();
        if (prefix.Length == 0)
        {
            // Empty box: surface recently played so they can be replayed.
            foreach (var t in _history.Played)
                Results.Items.Add(new PlayerItem { Display = "\u266A " + t.Title, Track = t, Deletable = true, Subtitle = Text("YouTube • music template", "YouTube • template musik") });
            return;
        }
        foreach (var q in _history.MatchSearches(prefix))
            Results.Items.Add(new PlayerItem { Display = "\uE721 " + q, Query = q, Deletable = true, Subtitle = Text("Saved search", "Pencarian tersimpan") });
    }

    private void RefreshList()
    {
        switch (_listView)
        {
            case ListView.Results: ShowSearchResults(); break;
            case ListView.History: ShowPlayedHistory(); break;
            default: ShowSuggestions(SearchBox.Text); break;
        }
    }

    private void ShowSearchResults()
    {
        _listView = ListView.Results;
        Results.Items.Clear();
        if (_searchPending)
            Results.Items.Add(new PlayerItem { Display = Text("Searching...", "Mencari...") });
        else if (_searchError is not null)
            Results.Items.Add(new PlayerItem { Display = Text("YouTube search failed", "Gagal mencari YouTube"), Subtitle = _searchError });
        else if (_searchResults.Count == 0)
            Results.Items.Add(new PlayerItem { Display = _hasSearched
                ? Text("No results", "Tidak ada hasil")
                : Text("Enter a query to search YouTube", "Masukkan kata kunci untuk mencari YouTube") });
        else
            foreach (var hit in _searchResults)
                Results.Items.Add(new PlayerItem { Display = hit.Title, Track = hit,
                    Subtitle = Text("YouTube • music template preview", "YouTube • preview template musik") });
    }

    private async void DoSearch()
    {
        var q = SearchBox.Text.Trim();
        if (q.Length == 0) return;
        var generation = ++_searchGeneration;
        _searchRequest?.Cancel();
        using var request = _searchRequest = new CancellationTokenSource();
        _history.AddSearch(q);
        _listHidden = false;
        _searchPending = true;
        _hasSearched = true;
        _searchError = null;
        Results.Visibility = Visibility.Visible;
        UpdateResultsToggleText();
        ShowSearchResults();
        try
        {
            var hits = await YouTubeService.SearchAsync(q, cancellationToken: request.Token);
            CompleteSearch(generation, hits, null);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex)
        {
            CompleteSearch(generation, Array.Empty<YtResult>(), ex.Message);
        }
        finally
        {
            if (_searchRequest == request) _searchRequest = null;
        }
    }

    private void CompleteSearch(int generation, IReadOnlyList<YtResult> hits, string? error)
    {
        if (generation != _searchGeneration) return;
        _searchPending = false;
        _hasSearched = true;
        _searchResults = hits;
        _searchError = error;
        if (_listView == ListView.Results) ShowSearchResults();
    }

    private void OnTabResults(object sender, RoutedEventArgs e)
    {
        _listHidden = false;
        Results.Visibility = Visibility.Visible;
        UpdateResultsToggleText();
        ShowSearchResults();
    }

    private void ShowPlayedHistory()
    {
        _listView = ListView.History;
        Results.Items.Clear();
        foreach (var t in _history.Played)
            Results.Items.Add(new PlayerItem { Display = "\u266A " + t.Title, Track = t, Deletable = true,
                Subtitle = Text("YouTube • music template", "YouTube • template musik") });
    }

    private void OnTabPlayed(object sender, RoutedEventArgs e)
    {
        _listHidden = false;
        Results.Visibility = Visibility.Visible;
        UpdateResultsToggleText();
        ShowPlayedHistory();
    }

    // Pick a row: play a track, or run a stored search query.
    private void OnResultPick(object sender, SelectionChangedEventArgs e)
    {
        if (Results.SelectedItem is not PlayerItem item) return;
        if (item.Query is not null)
        {
            _suppressTextChange = true; SearchBox.Text = item.Query; _suppressTextChange = false;
            Results.SelectedItem = null;
            DoSearch();
            return;
        }
        if (item.Track is null) return;

        // Build a queue from the currently shown playable tracks, starting at the picked one.
        var tracks = Results.Items.OfType<PlayerItem>().Where(i => i.Track is not null)
                            .Select(i => i.Track!).ToList();
        int start = tracks.FindIndex(t => t.Id == item.Track.Id);
        Results.SelectedItem = null;
        StartQueue(tracks, start < 0 ? 0 : start);
    }

    private void OnPlayAll(object sender, RoutedEventArgs e)
    {
        var tracks = Results.Items.OfType<PlayerItem>().Where(i => i.Track is not null)
                            .Select(i => i.Track!).ToList();
        if (tracks.Count > 0) StartQueue(tracks, 0, playAll: true);
    }

    private void StartQueue(IReadOnlyList<YtResult> tracks, int index, bool playAll = false)
    {
        StopDirect();
        _lookahead.CancelNext();
        _playAll = playAll;
        _queue = tracks;
        SearchPanel.Visibility = Visibility.Collapsed;
        PlayQueueIndex(index);
    }

    private void PlayQueueIndex(int index)
    {
        _queueIndex = index;
        _pendingFile = null;
        _ = PlayTrackAsync(_queue[index]);
    }

    private async Task PlayTrackAsync(YtResult r)
    {
        var generation = ++_playGeneration;
        var equalizer = _settings.Eq;
        _resolveRequest?.Cancel();
        _local?.Stop();
        _ownedPlaybackActive = true;
        _durationSec = 0;
        UpdateProgress(0);
        PlayBtn.Content = "\uE768";
        Art.Source = null;
        SetTitleText(r.Title);
        SetLoadStage(LoadStage.Connecting);
        SetArtistText("YouTube");
        Source.Text = "YouTube";
        using var request = _resolveRequest = new CancellationTokenSource();

        async Task StartAsync(YouTubeAudio audio)
        {
            request.Token.ThrowIfCancellationRequested();
            SetLoadStage(LoadStage.Buffering);
            var pl = EnsurePlayer() ?? throw new InvalidOperationException(Text("Player unavailable", "Pemutar tidak tersedia"));
            pl.Equalizer = equalizer;
            await pl.PlayStreamAsync(audio.Url, audio.Duration, r.Title, "YouTube");
            request.Token.ThrowIfCancellationRequested();
            _lookahead.Remember(audio);
            PlayBtn.Content = pl.IsPlaying ? "\uE769" : "\uE768";
        }

        try
        {
            var audio = await _lookahead.TakeAsync(r.Id, request.Token);
            if (audio is not null)
            {
                try
                {
                    await StartAsync(audio);
                    return;
                }
                catch (StreamRejectedException)
                {
                    request.Token.ThrowIfCancellationRequested();
                    _lookahead.Remember(null);
                    SetLoadStage(LoadStage.Connecting);
                }
            }
            await StartAsync(await YouTubeService.ResolveAudioAsync(r.Id, request.Token));
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (generation == _playGeneration) HandleFailure(Text("Load failed", "Gagal memuat"), ex.Message);
        }
        finally
        {
            if (_resolveRequest == request) _resolveRequest = null;
        }
    }

    private void OnDeleteItem(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is PlayerItem item)
        {
            if (item.Query is not null) _history.RemoveSearch(item.Query);
            else if (item.Track is not null) _history.RemovePlayed(item.Track.Id);
            RefreshList();
            e.Handled = true;
        }
    }

    private void OnRepeat(object sender, RoutedEventArgs e)
    {
        if (_lastFile is not null) _ = PlayLocalFileAsync(_lastFile);
        else if (_lastTrack is not null) StartQueue([_lastTrack], 0);
    }

    private void OnToggleLoop(object sender, RoutedEventArgs e)
    {
        var player = EnsurePlayer();
        if (player is null) return;
        player.Loop = !player.Loop;
        LoopBtn.SetResourceReference(ForegroundProperty, player.Loop ? "Accent" : "Ink");
    }

    private void OnToggleResults(object sender, RoutedEventArgs e)
    {
        Results.Visibility = Results.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        _listHidden = Results.Visibility != Visibility.Visible;
        if (Results.Visibility == Visibility.Visible) RefreshList();
        UpdateResultsToggleText();
    }

    private void UpdateResultsToggleText()
    {
        if (ResultsToggleBtn is null) return;
        ResultsToggleBtn.Content = Results.Visibility == Visibility.Visible
            ? Text("Hide", "Sembunyi")
            : Text("List", "Daftar");
    }

    private void OnToggleVolume(object sender, RoutedEventArgs e)
    {
        VolumePanel.Visibility = VolumePanel.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        VolumeToggleBtn.SetResourceReference(ForegroundProperty, VolumePanel.IsVisible ? "Accent" : "Ink");
        if (VolumePanel.Visibility == Visibility.Visible) UpdateVolumeDisplay();
    }

    private void OnVolumeSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_updatingVolumeUi || VolumeText is null || VolumeSlider is null) return;

        var target = Math.Round(e.NewValue) / 100.0;
        _widgetVolume = target;
        if (_local is not null) _local.Volume = target;
        UpdateVolumeDisplay(target);
    }

    private void OnBoost(object sender, RoutedEventArgs e)
    {
        if (Boost.IsChecked != true && VolumeSlider.Value > 100) VolumeSlider.Value = 100;
        VolumeSlider.Maximum = Boost.IsChecked == true ? 200 : 100;
    }

    private void UpdateVolumeDisplay(double? level = null)
    {
        if (VolumeText is null || VolumeSlider is null) return;

        level ??= _local?.Volume ?? _widgetVolume;
        _updatingVolumeUi = true;
        try
        {
            var percent = Math.Clamp(Math.Round(level.Value * 100), 0, VolumeSlider.Maximum);
            VolumeText.SetResourceReference(ForegroundProperty, percent > 100 ? "Accent" : "Muted");
            VolumeSlider.Value = percent;
            VolumeText.Text = $"{percent:0}%";
        }
        finally { _updatingVolumeUi = false; }
    }

    private Rect GetWorkArea()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return SystemParameters.WorkArea;
        var area = System.Windows.Forms.Screen.FromHandle(hwnd).WorkingArea;
        var source = HwndSource.FromHwnd(hwnd);
        var transform = source?.CompositionTarget?.TransformFromDevice ?? Matrix.Identity;
        return new Rect(transform.Transform(new Point(area.Left, area.Top)),
                        transform.Transform(new Point(area.Right, area.Bottom)));
    }

    // Park the widget at bottom-right, just above the taskbar. Uses ActualHeight because
    // SizeToContent leaves Height = NaN; if content is taller than the space above the
    // taskbar, grow upward (clamp Top to the work area) so the bottom is never clipped.
    private void PositionNearTray()
    {
        var wa = GetWorkArea();
        Left = wa.Right - ActualWidth - 12;
        Top = Math.Max(wa.Top, wa.Bottom - ActualHeight - 12);
    }

    // Keep the user's chosen position but pull it back on-screen if a height change would
    // push the bottom (or top) past the work area edges.
    private void ClampOnScreen()
    {
        var wa = GetWorkArea();
        Top = Math.Clamp(Top, wa.Top, Math.Max(wa.Top, wa.Bottom - ActualHeight));
        Left = Math.Clamp(Left, wa.Left, Math.Max(wa.Left, wa.Right - ActualWidth));
    }
}
