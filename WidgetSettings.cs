using System;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace MusicWidget;

internal readonly record struct Equalizer(int Bass, int Mid, int Treble)
{
    internal static readonly Equalizer Warm = new(4, 0, 0);
    internal static readonly Equalizer Vocal = new(-2, 3, 1);

    internal string Filter =>
        $"aresample=44100,bass=f=120:g={Bass},equalizer=f=1000:t=q:w=1:g={Mid},treble=f=6000:g={Treble},alimiter=limit=0.95:level=0";
}

internal sealed record WidgetSettings(string Theme, bool Glass, bool Pin, bool Scroll, Equalizer Eq)
{
    internal static readonly WidgetSettings Default = new("graphite", false, true, true, default);
    public UpdateMode Updates { get; init; } = UpdateMode.Automatic;
    public string Scene { get; init; } = "plain";
    internal bool InstallOnExit => Updates == UpdateMode.Automatic;

    internal static WidgetSettings Load(string path)
    {
        if (!File.Exists(path)) return Default;
        try
        {
            var data = JsonSerializer.Deserialize<WidgetSettings>(File.ReadAllText(path));
            if (data is { Theme: "graphite" or "light" or "ocean", Eq: { Bass: >= -6 and <= 6, Mid: >= -6 and <= 6, Treble: >= -6 and <= 6 } })
                return data with
                {
                    Updates = Enum.IsDefined(data.Updates) ? data.Updates : UpdateMode.Manual,
                    Scene = data.Scene is "auto" or "mountains" or "sunset" or "aurora" ? data.Scene : "plain"
                };
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { }
        return Default;
    }
}

public partial class MainWindow
{
    private WidgetSettings _settings = WidgetSettings.Default;
    private static readonly string[] Scenes = ["mountains", "sunset", "aurora"];
    private readonly DispatcherTimer _sceneryTimer = new() { Interval = TimeSpan.FromMinutes(5) };
    private int _sceneIndex;
    private string SettingsPath => Path.Combine(_history.DirectoryPath, "settings.json");
    private bool _settingsDirty;
    private bool _settingControls;

    private void SaveSettings()
    {
        if (!_settingsDirty) return;
        try
        {
            Directory.CreateDirectory(_history.DirectoryPath);
            File.WriteAllText(SettingsPath + ".tmp", JsonSerializer.Serialize(_settings));
            File.Move(SettingsPath + ".tmp", SettingsPath, true);
            _settingsDirty = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SetArtistText(Text("Cannot save settings", "Pengaturan tidak dapat disimpan"));
        }
    }

    private void OnSettings(object sender, RoutedEventArgs e)
    {
        if (SettingsPanel.Visibility == Visibility.Visible) { CloseSettings(); return; }
        SearchPanel.Visibility = Visibility.Collapsed;
        SettingsPanel.Visibility = Visibility.Visible;
        SettingsBtn.SetResourceReference(ForegroundProperty, "Accent");
    }

    private void CloseSettings()
    {
        if (SettingsPanel.Visibility != Visibility.Visible) return;
        SettingsPanel.Visibility = Visibility.Collapsed;
        SettingsBtn.ClearValue(ForegroundProperty);
        SaveSettings();
    }

    private void TranslateSettings()
    {
        RenderUpdates();
        SettingsBtn.ToolTip = Text("Settings", "Pengaturan");
        System.Windows.Automation.AutomationProperties.SetName(SettingsBtn, (string)SettingsBtn.ToolTip);
        SettingsTitle.Text = Text("Appearance", "Tampilan");
        GraphiteBtn.Content = Text("Graphite", "Grafit");
        LightBtn.Content = Text("Light", "Terang");
        OceanBtn.Content = Text("Ocean", "Laut");
        SceneTitle.Text = Text("Background", "Latar");
        PlainBtn.Content = Text("Plain", "Polos");
        MountainsBtn.Content = Text("Peaks", "Gunung");
        SunsetBtn.Content = Text("Sunset", "Senja");
        AutoSceneBtn.Content = Text("Auto · 5 min", "Otomatis · 5 menit");
        PinCheck.Content = Text("Always on top", "Selalu di atas");
        ScrollCheck.Content = Text("Scroll text", "Teks berjalan");
        FlatBtn.Content = Text("Flat", "Datar");
        VocalBtn.Content = Text("Vocals", "Vokal");
        ResetSettingsBtn.Content = Text("Reset settings", "Atur ulang");
        EqHint.Text = Text("Built-in player only · Applies on next play or replay. EQ requires FFmpeg.",
            "Pemutar bawaan saja · Berlaku saat membuka atau memutar ulang lagu. EQ perlu FFmpeg.");
    }

    private void ApplySettings(WidgetSettings settings)
    {
        var sceneChanged = settings.Scene != _settings.Scene;
        _settings = settings;
        _settingControls = true;
        GlassCheck.IsChecked = settings.Glass;
        PinCheck.IsChecked = settings.Pin;
        ScrollCheck.IsChecked = settings.Scroll;
        BassSlider.Value = settings.Eq.Bass;
        MidSlider.Value = settings.Eq.Mid;
        TrebleSlider.Value = settings.Eq.Treble;
        _settingControls = false;
        Topmost = settings.Pin;
        if (sceneChanged)
        {
            _sceneIndex = Math.Max(0, Array.IndexOf(Scenes, settings.Scene));
            ShowScene();
            SyncSceneTimer();
        }
        ApplyColors();
        QueueMarqueeUpdate();
        UpdateBandLabels();
    }

    private void SyncSceneTimer() =>
        _sceneryTimer.IsEnabled = IsVisible && !_closed && _settings.Scene == "auto" && !SystemParameters.HighContrast;

    private void RotateScene(object? sender, EventArgs e)
    {
        _sceneIndex = (_sceneIndex + 1) % Scenes.Length;
        ShowScene();
    }

    private void ShowScene()
    {
        if (_settings.Scene == "plain" || SystemParameters.HighContrast)
        {
            Scenery.Background = null;
            return;
        }
        var uri = new Uri($"pack://application:,,,/MusicWidget;component/linux/backgrounds/{Scenes[_sceneIndex]}.jpg");
        Scenery.Background = new ImageBrush(new BitmapImage(uri)) { Stretch = Stretch.UniformToFill };
    }

    private void ApplyColors()
    {
        var light = _settings.Theme == "light";
        var sea = _settings.Theme == "ocean";
        var glass = _settings.Glass && !SystemParameters.HighContrast;
        var background = light ? "#F6F8F7" : sea ? "#0D2838" : "#202122";
        SolidColorBrush Brush(string hex) => new((Color)ColorConverter.ConvertFromString(hex));
        var surface = Brush(background);
        if (glass) surface.Color = Color.FromArgb(209, surface.Color.R, surface.Color.G, surface.Color.B);
        Surface.Background = surface;
        Scenery.Opacity = light ? (glass ? .10 : .21) : (glass ? .30 : .48);
        Surface.BorderBrush = Brush(glass ? "#68FFFFFF" : light ? "#CAD5D1" : "#3141484E");
        Resources["Ink"] = Brush(light ? "#15241F" : "#F5F8F7");
        Resources["Muted"] = Scenery.Background is not null ? Resources["Ink"] : Brush(light ? "#334741" : "#D0D9D6");
        Resources["Accent"] = Brush(light ? "#006641" : sea ? "#80E1FF" : "#78E6A4");
        Resources["Hover"] = Brush(light ? "#18005239" : "#21FFFFFF");
        Resources["Field"] = Brush(light ? "#FFFFFF" : sea ? "#102333" : "#161719");
        Resources["ArtStart"] = Brush(sea ? "#168EBC" : "#1DB954").Color;
        Resources["ArtEnd"] = Brush(sea ? "#103D5C" : "#123D2A").Color;
        SelectOption(GraphiteBtn, _settings.Theme == "graphite");
        SelectOption(LightBtn, light);
        SelectOption(OceanBtn, sea);
        SelectOption(PlainBtn, _settings.Scene == "plain");
        SelectOption(MountainsBtn, _settings.Scene == "mountains");
        SelectOption(SunsetBtn, _settings.Scene == "sunset");
        SelectOption(AuroraBtn, _settings.Scene == "aurora");
        SelectOption(AutoSceneBtn, _settings.Scene == "auto");
    }

    private static void SelectOption(Button button, bool selected)
    {
        button.SetResourceReference(ForegroundProperty, selected ? "Accent" : "Ink");
        button.SetResourceReference(BackgroundProperty, selected ? "Hover" : "Field");
        button.FontWeight = selected ? FontWeights.Bold : FontWeights.Normal;
    }

    private void ChangeSettings(object sender, RoutedEventArgs e)
    {
        if (_settingControls || SettingsPanel is null) return;
        var updated = sender == ResetSettingsBtn ? WidgetSettings.Default with { Updates = _settings.Updates } : _settings with
        {
            Theme = sender == LightBtn ? "light" : sender == OceanBtn ? "ocean" : sender == GraphiteBtn ? "graphite" : _settings.Theme,
            Scene = sender == PlainBtn ? "plain" : sender == AutoSceneBtn ? "auto" : sender == MountainsBtn ? "mountains"
                : sender == SunsetBtn ? "sunset" : sender == AuroraBtn ? "aurora" : _settings.Scene,
            Scroll = ScrollCheck.IsChecked == true, Glass = GlassCheck.IsChecked == true, Pin = PinCheck.IsChecked == true,
            Eq = sender == BassBtn ? Equalizer.Warm : sender == VocalBtn ? Equalizer.Vocal : sender == FlatBtn ? default : _settings.Eq
        };
        if (updated == _settings) return;
        _settingsDirty = true;
        ApplySettings(updated);
    }

    private void OnBandChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_settingControls || TrebleSlider is null) return;
        _settings = _settings with { Eq = new((int)BassSlider.Value, (int)MidSlider.Value, (int)TrebleSlider.Value) };
        _settingsDirty = true;
        UpdateBandLabels();
    }

    private void UpdateBandLabels()
    {
        var eq = _settings.Eq;
        BassValue.Text = $"{eq.Bass:+0;-0;0} dB";
        MidValue.Text = $"{eq.Mid:+0;-0;0} dB";
        TrebleValue.Text = $"{eq.Treble:+0;-0;0} dB";
        SelectOption(FlatBtn, eq == default);
        SelectOption(BassBtn, eq == Equalizer.Warm);
        SelectOption(VocalBtn, eq == Equalizer.Vocal);
    }
}
