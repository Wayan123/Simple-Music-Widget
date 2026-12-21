using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace MusicWidget;

internal enum UpdateMode { Automatic, Confirm, Manual }

public partial class MainWindow
{
    private enum UpdateState { Idle, Checking, Current, Available, Downloading, Ready, Blocked, ManualOnly, Invalid, Offline, Failed }
    private UpdateState _updateState;
    private UpdateService _updates = UpdateService.Production();
    private Func<bool, Task>? _scheduleUpdate = UpdateService.Installed ? restart => Task.Run(() => UpdateInstaller.Schedule(restart)) : null;
    private bool _exiting;
    private UpdateOffer? _offer;
    private CancellationTokenSource? _updateRequest;
    private int _downloadPercent;
    private readonly System.Windows.Threading.DispatcherTimer _updateTimer = new() { Interval = TimeSpan.FromHours(12) };

    private void StartUpdates()
    {
        _updateTimer.Tick += (_, _) => _ = CheckUpdatesAsync();
        _updateTimer.Start();
        if (_scheduleUpdate is not null) _ = Task.Run(UpdateInstaller.CleanRunner);
        var failure = Path.Combine(UpdateService.CachePath, "failed");
        if (_scheduleUpdate is not null && File.Exists(failure))
        {
            try { File.Delete(failure); }
            catch (Exception ex) when (UpdateInstaller.ExpectedFailure(ex)) { Trace.WriteLine(ex.Message); }
            ShowUpdate(UpdateState.Failed, notify: true);
            return;
        }
        _ = CheckUpdatesAsync();
    }

    private void ShowUpdate(UpdateState state, bool notify = false)
    {
        if (_closed) return;
        _updateState = state;
        RenderUpdates();
        if (notify) _tray?.Notify("Music Widget", UpdateStatus.Text, () =>
        {
            SummonWidget();
            if (!SettingsPanel.IsVisible) OnSettings(this, new RoutedEventArgs());
        });
    }

    private void RenderUpdates()
    {
        if (UpdateStatus is null) return;
        var mode = _settings.Updates;
        var version = _offer?.Version;
        UpdateTitle.Text = Text("Updates", "Pembaruan");
        AutoUpdateBtn.Content = Text("Automatic", "Otomatis");
        ConfirmUpdateBtn.Content = Text("Ask first", "Konfirmasi");
        ManualUpdateBtn.Content = "Manual";
        SelectOption(AutoUpdateBtn, mode == UpdateMode.Automatic);
        SelectOption(ConfirmUpdateBtn, mode == UpdateMode.Confirm);
        SelectOption(ManualUpdateBtn, mode == UpdateMode.Manual);
        CheckUpdateBtn.Content = Text("Check for updates", "Periksa pembaruan");
        CheckUpdateBtn.IsEnabled = _updateState is not (UpdateState.Checking or UpdateState.Downloading);
        UpdateProgressBar.Visibility = _updateState == UpdateState.Downloading ? Visibility.Visible : Visibility.Collapsed;
        UpdateProgressBar.Value = _downloadPercent;
        UpdateStatus.Text = _updateState switch
        {
            UpdateState.Checking => Text("Checking GitHub…", "Memeriksa GitHub…"),
            UpdateState.Current => Text("No newer version found.", "Tidak ada versi yang lebih baru."),
            UpdateState.Available => Text($"Version {version} is available.", $"Versi {version} tersedia."),
            UpdateState.Downloading => Text($"Downloading {version}: {_downloadPercent}%", $"Mengunduh {version}: {_downloadPercent}%"),
            UpdateState.Blocked when PlaybackBusy =>
                Text("Stop playback before installing.", "Hentikan pemutaran sebelum memasang."),
            UpdateState.Ready or UpdateState.Blocked when _settings.InstallOnExit =>
                Text($"Version {version} ready. Exit from the tray to install.", $"Versi {version} siap. Pilih Keluar di tray untuk memasang."),
            UpdateState.Ready or UpdateState.Blocked => Text($"Version {version} ready to install.", $"Versi {version} siap dipasang."),
            UpdateState.ManualOnly => Text("Use the installer. Automatic verification or installation is unavailable.", "Gunakan installer. Verifikasi atau pemasangan otomatis tidak tersedia."),
            UpdateState.Invalid => Text("Verification failed. Nothing was installed.", "Verifikasi gagal. Pembaruan tidak dipasang."),
            UpdateState.Offline => Text("Cannot reach the update service. Try again later.", "Layanan pembaruan tidak terjangkau. Coba lagi nanti."),
            UpdateState.Failed => Text("Update failed. Check free space or use the installer.", "Pembaruan gagal. Periksa ruang disk atau gunakan installer."),
            _ when mode == UpdateMode.Manual => Text("Notify only. Download when requested.", "Hanya beri tahu. Unduh jika diminta."),
            _ when mode == UpdateMode.Confirm => Text("Download automatically. Ask before installing.", "Unduh otomatis. Minta persetujuan sebelum memasang."),
            _ => Text("Download automatically. Install on Exit from the tray.", "Unduh otomatis. Pasang saat memilih Keluar di tray.")
        };
        UpdateActionBtn.Content = _updateState switch
        {
            UpdateState.Available => Text("Download", "Unduh"),
            UpdateState.Downloading => Text("Cancel", "Batal"),
            UpdateState.Ready or UpdateState.Blocked => Text("Install and restart", "Pasang dan buka ulang"),
            UpdateState.ManualOnly or UpdateState.Invalid or UpdateState.Failed or UpdateState.Offline => Text("Open releases", "Buka halaman rilis"),
            _ => null
        };
        UpdateActionBtn.Visibility = UpdateActionBtn.Content is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private bool PlaybackBusy => _direct is not null || _loadStage != LoadStage.None ||
        (_ownedPlaybackActive && _local?.IsPlaying != false);
    private bool ReadyToUpdate => _updateState is UpdateState.Ready or UpdateState.Blocked;

    private void OnUpdateMode(object sender, RoutedEventArgs e)
    {
        var mode = sender == AutoUpdateBtn ? UpdateMode.Automatic : sender == ConfirmUpdateBtn ? UpdateMode.Confirm : UpdateMode.Manual;
        if (_settings.Updates == mode) return;
        _settings = _settings with { Updates = mode };
        _settingsDirty = true;
        SaveSettings();
        if (mode == UpdateMode.Manual && _updateState == UpdateState.Downloading) _updateRequest?.Cancel();
        if (_updateState == UpdateState.Available && mode != UpdateMode.Manual) _ = CheckUpdatesAsync(download: true);
        else if (_updateState == UpdateState.Current) ShowUpdate(UpdateState.Idle);
        else RenderUpdates();
    }

    private void OnCheckUpdates(object sender, RoutedEventArgs e) => _ = CheckUpdatesAsync(explicitCheck: true);

    private async Task CheckUpdatesAsync(bool explicitCheck = false, bool download = false)
    {
        if (_updateRequest is not null || _closed || _exiting || (ReadyToUpdate && !explicitCheck)) return;
        using var request = _updateRequest = new CancellationTokenSource();
        var token = request.Token;
        try
        {
            if (!download)
            {
                ShowUpdate(UpdateState.Checking);
                _offer = await _updates.CheckAsync(token);
                token.ThrowIfCancellationRequested();
                if (_offer is null) { ShowUpdate(UpdateState.Current); return; }
                if (_scheduleUpdate is null) { ShowUpdate(UpdateState.ManualOnly, !explicitCheck); return; }
                if (_settings.Updates == UpdateMode.Manual) { ShowUpdate(UpdateState.Available, !explicitCheck); return; }
            }
            _downloadPercent = 0;
            ShowUpdate(UpdateState.Downloading);
            var progress = new Progress<int>(percent =>
            {
                if (_updateRequest != request || _closed || _updateState != UpdateState.Downloading) return;
                _downloadPercent = percent;
                RenderUpdates();
            });
            await _updates.DownloadAsync(_offer!, ((IProgress<int>)progress).Report, token);
            token.ThrowIfCancellationRequested();
            ShowUpdate(UpdateState.Ready, notify: true);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { ShowUpdate(UpdateState.Available); }
        catch (Exception ex) when (UpdateInstaller.ExpectedFailure(ex) || ex is HttpRequestException)
        {
            ShowUpdate(ex switch
            {
                NotSupportedException or System.ComponentModel.Win32Exception => UpdateState.ManualOnly,
                InvalidDataException or FormatException or System.Text.Json.JsonException => UpdateState.Invalid,
                HttpRequestException or OperationCanceledException => UpdateState.Offline,
                _ => UpdateState.Failed
            }, notify: !explicitCheck && ex is NotSupportedException);
        }
        finally { _updateRequest = null; }
    }

    private void OnUpdateAction(object sender, RoutedEventArgs e)
    {
        if (ReadyToUpdate)
        {
            if (PlaybackBusy) { ShowUpdate(UpdateState.Blocked); return; }
            ExitWidget(restart: true);
        }
        else if (_updateState == UpdateState.Downloading) _updateRequest?.Cancel();
        else if (_updateState == UpdateState.Available) _ = CheckUpdatesAsync(download: true);
        else
        {
            try { UpdateService.OpenReleasesPage(); }
            catch (System.ComponentModel.Win32Exception) { ShowUpdate(UpdateState.Offline); }
        }
    }

    private async void ExitWidget(bool restart = false)
    {
        if (_exiting) return;
        _exiting = true;
        if (ReadyToUpdate && (restart || _settings.InstallOnExit))
        {
            SaveSettings();
            IsEnabled = false;
            UpdateStatus.Text = Text("Preparing installation…", "Menyiapkan pemasangan…");
            try { await _scheduleUpdate!(restart); }
            catch (Exception ex) when (UpdateInstaller.ExpectedFailure(ex))
            {
                _exiting = false;
                IsEnabled = true;
                ShowUpdate(UpdateState.Failed, notify: true);
                if (restart) return;
            }
        }
        if (!_closed) Close();
    }
}
