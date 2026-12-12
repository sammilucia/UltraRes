using System.Windows;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace UltraRes.Views;

public partial class OsdWindow : Window
{
    private static OsdWindow? _current;
    private readonly DispatcherTimer _closeTimer;
    private bool _persistent;

    private OsdWindow(string message)
    {
        InitializeComponent();
        MessageText.Text = message;

        _closeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _closeTimer.Tick += (_, _) =>
        {
            _closeTimer.Stop();
            FadeOut();
        };
    }

    protected override void OnContentRendered(EventArgs e)
    {
        base.OnContentRendered(e);
        PositionBottomCenter();
        if (!_persistent)
            _closeTimer.Start();
    }

    private void PositionBottomCenter()
    {
        var screen = SystemParameters.WorkArea;

        // While a game is redirected, the primary display is the (invisible)
        // virtual one — show on the physical display instead
        if (Services.DisplayManager.ManagedDeviceName is { } device &&
            Services.DisplayManager.GetDisplayBounds(device) is { } bounds)
        {
            var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(this);
            screen = new Rect(bounds.X / dpi.DpiScaleX, bounds.Y / dpi.DpiScaleY,
                              bounds.Width / dpi.DpiScaleX, bounds.Height / dpi.DpiScaleY);
        }

        Left = (screen.Width - ActualWidth) / 2 + screen.Left;
        Top = screen.Bottom - ActualHeight - 48;
    }

    private void FadeOut()
    {
        var anim = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(300));
        anim.Completed += (_, _) =>
        {
            if (_current == this) _current = null;
            Close();
        };
        BeginAnimation(OpacityProperty, anim);
    }

    public static void Show(List<string> changes)
    {
        if (changes.Count == 0) return;
        Show(string.Join("  ·  ", changes));
    }

    /// <summary>
    /// Shows a timed OSD message that auto-closes after 2 seconds.
    /// </summary>
    public static void Show(string message)
    {
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            _current?.Close();
            var win = new OsdWindow(message);
            _current = win;
            win.Show();
        });
    }

    /// <summary>
    /// Shows a persistent OSD message that stays visible until dismissed via <see cref="Dismiss"/>.
    /// The auto-close timer is not started.
    /// </summary>
    public static void ShowPersistent(string message)
    {
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            _current?.Close();
            var win = new OsdWindow(message);
            win._persistent = true;
            _current = win;
            win.Show();
        });
    }

    /// <summary>
    /// Dismisses the current OSD (persistent or timed) immediately with a fade-out.
    /// </summary>
    public static void Dismiss()
    {
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            _current?.FadeOut();
        });
    }
}
