using System;
using System.Threading;
using System.IO;
using System.Windows;

namespace MusicWidget;

public partial class App : Application
{
    private const string MutexName = "MusicWidget.SingleInstance.v1";
    private const string ShowEventName = "MusicWidget.Show.v1";
    private Mutex? _mutex;
    private EventWaitHandle? _showEvent;
    private RegisteredWaitHandle? _listener;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args is ["--verify-startup"])
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var profile = Directory.CreateTempSubdirectory("mw-probe-");
            try
            {
                var probe = new MainWindow(new HistoryStore(profile.FullName), probe: true) { ShowActivated = false, Opacity = 0 };
                probe.Show();
                probe.UpdateLayout();
                probe.Close();
                Shutdown(0);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.WriteLine(ex.Message);
                Shutdown(1);
            }
            finally { profile.Delete(true); }
            return;
        }
        if (e.Args is ["--apply-update", ..])
        {
            Shutdown(UpdateInstaller.RunWorker(e.Args));
            return;
        }
        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        _mutex = new Mutex(initiallyOwned: false, MutexName, out bool isNew);
        if (!isNew)
        {
            _showEvent.Set();
            Shutdown();
            return;
        }

        var window = new MainWindow();
        ShutdownMode = ShutdownMode.OnMainWindowClose;
        _listener = ThreadPool.RegisterWaitForSingleObject(_showEvent, (_, _) =>
        {
            Dispatcher.InvokeAsync(window.SummonFromTray);
        }, null, Timeout.Infinite, executeOnlyOnce: false);
        window.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _listener?.Unregister(null);
        _showEvent?.Dispose();
        _mutex?.Dispose();
        base.OnExit(e);
    }
}
