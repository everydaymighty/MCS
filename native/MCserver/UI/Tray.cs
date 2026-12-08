using System.Windows;
using Forms = System.Windows.Forms;

namespace MCserver.UI;

/// <summary>
/// The tray icon. In FM mode MCserver keeps running for FM with its window hidden; otherwise
/// one is made only to show friend notifications while the window is minimized.
/// </summary>
public sealed class Tray : IDisposable
{
    readonly Forms.NotifyIcon _icon;
    readonly bool _forNotifications;
    Action? _balloonClick;

    /// <summary>The FM-mode tray icon, when there is one.</summary>
    public static Tray? Current { get; private set; }

    public Tray(Action open, Action quit, bool forNotifications = false)
    {
        _forNotifications = forNotifications;
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Open MCserver", null, (_, _) => open());
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Quit", null, (_, _) => quit());
        _icon = new Forms.NotifyIcon
        {
            Text = forNotifications ? "MCserver" : "MCserver (running for FM)",
            Icon = LoadIcon(),
            ContextMenuStrip = menu,
            Visible = !forNotifications,
        };
        _icon.DoubleClick += (_, _) => open();
        _icon.BalloonTipClicked += (_, _) => { var a = _balloonClick; _balloonClick = null; a?.Invoke(); };
        // A notifications-only icon goes away once its notification has.
        _icon.BalloonTipClosed += (_, _) => { if (_forNotifications) _icon.Visible = false; };
        if (!forNotifications) Current = this;
    }

    /// <summary>A Windows notification ("Logan started playing Mono"); clicking it runs <paramref name="onClick"/>.</summary>
    public void ShowBalloon(string title, string body, Action onClick)
    {
        _balloonClick = onClick;
        _icon.Visible = true;
        _icon.ShowBalloonTip(6000, title, body, Forms.ToolTipIcon.None);
    }

    static System.Drawing.Icon LoadIcon()
    {
        try
        {
            var s = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/app.ico"))?.Stream;
            if (s is not null) return new System.Drawing.Icon(s);
        }
        catch { }
        return System.Drawing.SystemIcons.Application;
    }

    public void Dispose()
    {
        if (Current == this) Current = null;
        _icon.Visible = false;
        _icon.Dispose();
    }
}
