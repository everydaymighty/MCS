using System.Threading;
using System.Windows;
using System.Windows.Threading;

namespace MCserver;

public partial class App : Application
{
    // Only one MCserver may run: a second copy can't use the network ports.
    // Opening it again just brings the open window to the front.
    Mutex? _single;
    UI.Tray? _tray;
    EventWaitHandle? _showSignal;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnUnhandled;

        // --fm: FM (Praeco's app) started us. Run hidden in the tray; FM is the main window.
        UI.FmApi.FmMode = Array.IndexOf(e.Args, "--fm") >= 0;

        Core.AppCore.NoListeners = Array.IndexOf(e.Args, "--snapshot") >= 0;
        if (Array.IndexOf(e.Args, "--snapshot") < 0)
        {
            _single = new Mutex(true, @"Local\MCserver-single-instance", out var first);
            _showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\MCserver-show-window");
            // Right after an update the old copy is still closing; wait for it instead of quitting.
            if (!first && Array.IndexOf(e.Args, "--updated") >= 0)
            {
                try { first = _single.WaitOne(TimeSpan.FromSeconds(30)); }
                catch (AbandonedMutexException) { first = true; }
            }
            if (!first)
            {
                // Hand a join code in our arguments to the copy that's running (it asks before joining).
                if (Core.TailscaleInvites.ParseJoinCode(string.Join(" ", e.Args)) is { } code)
                    try { File.WriteAllText(HandoverFile, code); } catch { }
                // A second start from FM just makes sure we run; it doesn't pop the window up.
                if (!UI.FmApi.FmMode) _showSignal.Set();
                Shutdown();
                return;
            }
            // An MCserver in another Windows session holds the ports: that one does the work, so quietly stop.
            if (Array.IndexOf(e.Args, "--updated") < 0 && Core.LocalLink.OtherMCserverRunning())
            {
                Shutdown();
                return;
            }
            var signal = _showSignal;
            new Thread(() =>
            {
                while (signal.WaitOne())
                    Dispatcher.BeginInvoke(() =>
                    {
                        if (MainWindow is not { } w) return;
                        if (w.WindowState == WindowState.Minimized) w.WindowState = WindowState.Normal;
                        w.Show();
                        w.Activate();
                        w.Topmost = true; w.Topmost = false;
                        string? handed = null;
                        try { if (File.Exists(HandoverFile)) { handed = File.ReadAllText(HandoverFile); File.Delete(HandoverFile); } } catch { }
                        if (w is MainWindow mw && Core.TailscaleInvites.ParseJoinCode(handed) is { } c) _ = mw.OfferJoinCodeAsync(c, fromArgs: true);
                    });
            }) { IsBackground = true }.Start();
        }

        Core.AppUpdate.CleanUpOld();
        if (Array.IndexOf(e.Args, "--snapshot") < 0) Core.AppUpdate.WriteInstallInfo();
        var win = new MainWindow(e.Args);
        MainWindow = win;
        if (UI.FmApi.FmMode)
        {
            _tray = new UI.Tray(() => win.ShowFromTray(null), () => win.QuitApp(false));
            // Load everything (the window starts its work when loaded), but off screen; it hides itself.
            win.StartHidden = true;
            win.WindowStartupLocation = WindowStartupLocation.Manual;
            win.Left = -32000; win.Top = -32000;
            win.ShowInTaskbar = false;
            win.ShowActivated = false;
        }
        win.Show();
    }

    static string HandoverFile => Path.Combine(Path.GetTempPath(), "MCserver-join-handover.txt");

    protected override void OnExit(ExitEventArgs e)
    {
        _tray?.Dispose();
        try { _single?.ReleaseMutex(); } catch { }
        base.OnExit(e);
    }

    void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        try
        {
            var log = Path.Combine(Core.Paths.Data, "crash.log");
            Directory.CreateDirectory(Core.Paths.Data);
            File.AppendAllText(log, $"[{DateTime.Now:u}] {e.Exception}\n\n");
        }
        catch { }
        MessageBox.Show("Something went wrong:\n\n" + e.Exception.Message, "MCserver", MessageBoxButton.OK, MessageBoxImage.Warning);
        e.Handled = true;
    }
}
