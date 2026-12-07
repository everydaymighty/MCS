using System.Windows;
using System.Windows.Threading;

namespace MCserver;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnUnhandled;
        var win = new MainWindow(e.Args);
        MainWindow = win;
        win.Show();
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
