using System.Windows;
using WinForms = System.Windows.Forms;

namespace UltraRes;

public static class Program
{
    [STAThread]
    static void Main()
    {
        WinForms.Application.EnableVisualStyles();
        WinForms.Application.SetCompatibleTextRenderingDefault(false);

        var app = new App();
        app.InitializeComponent();
        app.Run();
    }
}
