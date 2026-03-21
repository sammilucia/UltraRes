using System.Windows;
using Wpf.Ui.Controls;

namespace UltraRes.Views;

public partial class PickerWindow : FluentWindow
{
    public int SelectedIndex { get; private set; } = -1;

    public PickerWindow(string title, List<string> options)
    {
        InitializeComponent();
        Title = title;
        TitleBarControl.Title = title;
        Combo.ItemsSource = options;
        if (options.Count > 0) Combo.SelectedIndex = 0;
        Wpf.Ui.Appearance.SystemThemeWatcher.Watch(this);
    }

    private void Add_Click(object sender, RoutedEventArgs e)
    {
        if (Combo.SelectedIndex >= 0)
        {
            SelectedIndex = Combo.SelectedIndex;
            DialogResult = true;
            Close();
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => Close();
}
