using System;
using System.Threading;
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
