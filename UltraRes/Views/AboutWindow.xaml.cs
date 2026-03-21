using System.Windows;
using Wpf.Ui.Controls;

namespace UltraRes.Views;

public partial class AboutWindow : FluentWindow
{
    public AboutWindow()
    {
        InitializeComponent();
        Wpf.Ui.Appearance.SystemThemeWatcher.Watch(this);
    }

    private void Ok_Click(object sender, RoutedEventArgs e) => Close();
}
