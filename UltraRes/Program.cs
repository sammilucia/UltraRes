using System.Windows;
using UltraRes.Services;
using WinForms = System.Windows.Forms;

namespace UltraRes;

public static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        WinForms.Application.EnableVisualStyles();
        WinForms.Application.SetCompatibleTextRenderingDefault(false);

        // `UltraRes.exe [options] game.exe [args]` launches a game (e.g. from
        // Steam launch options) instead of starting the tray app
        if (args.Length > 0)
            return Launcher.Run(args);

        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }
}
