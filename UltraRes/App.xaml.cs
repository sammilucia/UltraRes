using System.Windows;
using UltraRes.Models;
using UltraRes.Services;
using WinForms = System.Windows.Forms;

namespace UltraRes;

public partial class App : Application
{
    public static AppConfig Config { get; set; } = new();
    public static string ConfigPath { get; private set; } = "";
    public static ProcessWatcher Watcher { get; } = new();

    private SingleInstanceGuard? _guard;
    private NotifyIconManager? _trayManager;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        try
        {
            _guard = new SingleInstanceGuard();
            if (!_guard.IsOwned)
            {
                Shutdown();
                return;
            }

            ConfigPath = ConfigService.GetConfigPath();
            Config = ConfigService.Load(ConfigPath);

            _trayManager = new NotifyIconManager();
            _trayManager.Initialize(Config);

            Watcher.Start(Config);
        }
        catch (Exception ex)
        {
            WinForms.MessageBox.Show(
                $"UltraRes failed to start:\n\n{ex}",
                "UltraRes Error",
                WinForms.MessageBoxButtons.OK,
                WinForms.MessageBoxIcon.Error);
            Shutdown();
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _trayManager?.Dispose();
        _guard?.Dispose();
        Watcher.Dispose();
        base.OnExit(e);
    }
}
