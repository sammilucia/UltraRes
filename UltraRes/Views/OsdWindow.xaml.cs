using System.Windows;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace UltraRes.Views;

public partial class OsdWindow : Window
{
    private static OsdWindow? _current;
    private readonly DispatcherTimer _closeTimer;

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
        _closeTimer.Start();
    }

    private void PositionBottomCenter()
    {
        var screen = SystemParameters.WorkArea;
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

        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            _current?.Close();
            var win = new OsdWindow(string.Join("  ·  ", changes));
            _current = win;
            win.Show();
        });
    }
}
