using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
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
    public static PowerStateWatcher PowerWatcher { get; } = new();
    public static OverlayLifecycleManager? OverlayManager { get; private set; }

    private SingleInstanceGuard? _guard;
    private NotifyIconManager? _trayManager;
    private VirtualDisplayManager? _virtualDisplayManager;
    private LaunchServer? _launchServer;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        AppLogger.Init();
        AppLogger.Info("App", "UltraRes starting");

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

            // Task 13.3: Resolve OverlayHost.exe path relative to the application binary
            var overlayHostExePath = ResolveOverlayHostPath();

            // Task 13.1: Create OverlayLifecycleManager
            _virtualDisplayManager = new VirtualDisplayManager();
            OverlayManager = new OverlayLifecycleManager(_virtualDisplayManager, overlayHostExePath);

            _trayManager = new NotifyIconManager();
            _trayManager.Initialize(Config);

            // Accept game launches from `UltraRes.exe [options] game.exe`
            _launchServer = new LaunchServer(OverlayManager);
            _launchServer.Start();

            // Task 13.1: Subscribe ProcessWatcher.ScalingOverlayTriggered to overlay lifecycle
            Watcher.ScalingOverlayTriggered += OnScalingOverlayTriggered;

            PowerWatcher.Start();
            Watcher.Start(Config, PowerWatcher);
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

    /// <summary>
    /// Task 13.3: Locates OverlayHost.exe in the same directory as the UltraRes application binary.
    /// </summary>
    private static string ResolveOverlayHostPath()
    {
        var appDir = Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;
        var path = Path.Combine(appDir, "OverlayHost.exe");

        if (!File.Exists(path))
            AppLogger.Warn("App", $"OverlayHost.exe not found at '{path}' — scaling is unavailable");

        return path;
    }

    /// <summary>
    /// Task 13.1: Handles ScalingOverlayTriggered events from ProcessWatcher.
    /// Fire-and-forget with error logging.
    /// </summary>
    private static void OnScalingOverlayTriggered(ScalingProfileConfig profile, bool isStart)
    {
        AppLogger.Info("App", $"OnScalingOverlayTriggered: isStart={isStart}, mode={profile.Mode}, triggers={profile.Triggers}");
        if (OverlayManager is null)
        {
            AppLogger.Error("App", "OverlayManager is null!");
            return;
        }

        if (isStart)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await OverlayManager.StartOverlayAsync(profile).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    AppLogger.Error("App", $"Error starting overlay: {ex}");
                }
            });
        }
        else
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await OverlayManager.StopOverlayAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    AppLogger.Error("App", $"Error stopping overlay: {ex}");
                }
            });
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        AppLogger.Info("App", "UltraRes shutting down");
        _trayManager?.Dispose();
        _launchServer?.Dispose();

        // Dispose overlay manager before watcher to ensure clean shutdown
        OverlayManager?.Dispose();
        OverlayManager = null;

        _virtualDisplayManager?.Dispose();
        _guard?.Dispose();
        PowerWatcher.Dispose();
        Watcher.Dispose();
        AppLogger.Shutdown();
        base.OnExit(e);
    }
}
