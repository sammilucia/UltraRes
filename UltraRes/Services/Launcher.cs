using System.IO;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using WinForms = System.Windows.Forms;

namespace UltraRes.Services;

/// <summary>
/// `UltraRes.exe [options] game.exe [args]` — the launcher process. It lives
/// exactly as long as the game (so Steam tracks playtime and its Stop button
/// work as usual):
///
///  1. Ask the tray app to set up a virtual display for the game (starting
///     the tray app if needed). The tray app owns the session, so the displays
///     are restored even if this process is killed.
///  2. Start the game, which comes up on the virtual display (now primary).
///  3. Keep the game's windows on the virtual display, wait for the whole
///     process tree to exit, then end the session.
///
/// The game is always launched, even if the redirect can't be set up.
/// </summary>
public static class Launcher
{
    [DllImport("user32.dll")]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr value);
    private static readonly IntPtr DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = new(-4);

    private const string SingleInstanceMutex = @"Global\UltraRes_SingleInstance";

    public static int Run(string[] args)
    {
        SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
        // Appends: Steam may start several launchers for one game
        AppLogger.Init("launcher.log", append: true);
        AppLogger.Info("Launcher", $"Launcher started (pid {Environment.ProcessId}, parent {ParentProcessName()}): {string.Join(" ", args.Select(GameProcess.QuoteArgument))}");

        LaunchOptions opts;
        try
        {
            opts = LaunchOptions.Parse(args)!;
        }
        catch (FormatException ex)
        {
            AppLogger.Error("Launcher", $"Bad arguments: {ex.Message}");
            WinForms.MessageBox.Show($"{ex.Message}\n\n{LaunchOptions.Usage}", "UltraRes",
                WinForms.MessageBoxButtons.OK, WinForms.MessageBoxIcon.Warning);
            return 2;
        }

        try
        {
            return RunAsync(opts).GetAwaiter().GetResult();
        }
        finally
        {
            AppLogger.Shutdown();
        }
    }

    private static string ParentProcessName()
    {
        try
        {
            using var self = Process.GetCurrentProcess();
            using var query = new System.Management.ManagementObjectSearcher(
                $"SELECT ParentProcessId FROM Win32_Process WHERE ProcessId = {self.Id}");
            foreach (var row in query.Get())
            {
                using var parent = Process.GetProcessById(Convert.ToInt32(row["ParentProcessId"]));
                return $"{parent.ProcessName} {parent.Id}";
            }
        }
        catch { }
        return "unknown";
    }

    private static async Task<int> RunAsync(LaunchOptions opts)
    {
        await using var session = await LaunchSession.StartAsync(opts).ConfigureAwait(false);

        GameProcess game;
        try
        {
            game = GameProcess.Start(opts.Command);
        }
        catch (Exception ex)
        {
            AppLogger.Error("Launcher", $"Could not start game: {ex}");
            WinForms.MessageBox.Show($"Could not start {opts.Command[0]}:\n\n{ex.Message}", "UltraRes",
                WinForms.MessageBoxButtons.OK, WinForms.MessageBoxIcon.Error);
            return 1;
        }

        using (game)
        {
            using var stopTracking = new CancellationTokenSource();
            var tracking = session.VirtualDisplay != null
                ? KeepWindowsOnDisplayAsync(game, session.VirtualDisplay, stopTracking.Token)
                : Task.CompletedTask;

            int exitCode = await game.WaitForExitAsync().ConfigureAwait(false);
            AppLogger.Info("Launcher", $"Game exited with code {exitCode}");

            stopTracking.Cancel();
            try { await tracking.ConfigureAwait(false); } catch (OperationCanceledException) { }
            return exitCode;
        }
    }

    /// <summary>
    /// Games sometimes restore a saved window position, which can now be on the
    /// physical display (it moved when the virtual display became primary).
    /// Pull any such window back onto the virtual display.
    /// </summary>
    private static async Task KeepWindowsOnDisplayAsync(GameProcess game, string display, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            if (DisplayManager.GetDisplayBounds(display) == null)
                return; // session ended early (overlay failed) — leave the game where Windows put it

            foreach (var hwnd in WindowUtil.FindMainWindows(game.GetProcessIds()))
                WindowUtil.MoveWindowToDisplay(hwnd, display);

            await Task.Delay(1000, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The redirect session for one launch, held by the tray app (preferred) or
    /// in this process if the tray app can't be reached.
    /// </summary>
    private abstract class LaunchSession : IAsyncDisposable
    {
        public string? VirtualDisplay { get; protected set; }

        public abstract ValueTask DisposeAsync();

        public static async Task<LaunchSession> StartAsync(LaunchOptions opts)
        {
            var pipe = await ConnectToTrayAsync().ConfigureAwait(false);
            if (pipe != null)
            {
                var traySession = new TraySession(pipe);
                if (await traySession.BeginAsync(opts).ConfigureAwait(false))
                    return traySession;
                await traySession.DisposeAsync().ConfigureAwait(false);
            }

            AppLogger.Warn("Launcher", "Tray app unreachable — running the session in the launcher");
            var local = new InProcessSession();
            await local.BeginAsync(opts).ConfigureAwait(false);
            return local;
        }

        private static async Task<NamedPipeClientStream?> ConnectToTrayAsync()
        {
            var pipe = await TryConnectAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
            if (pipe != null)
                return pipe;

            if (!Mutex.TryOpenExisting(SingleInstanceMutex, out var mutex))
                StartTrayApp();
            else
                mutex.Dispose();

            return await TryConnectAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
        }

        private static async Task<NamedPipeClientStream?> TryConnectAsync(TimeSpan timeout)
        {
            var pipe = new NamedPipeClientStream(".", LaunchMessage.PipeName, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            try
            {
                using var cts = new CancellationTokenSource(timeout);
                await pipe.ConnectAsync(cts.Token).ConfigureAwait(false);
                return pipe;
            }
            catch (Exception ex) when (ex is OperationCanceledException or TimeoutException or IOException)
            {
                pipe.Dispose();
                return null;
            }
        }

        /// <summary>
        /// Starts the tray app via Explorer so it isn't our child: Steam treats
        /// the game as running while any process it started is alive, and the
        /// tray app should outlive the game.
        /// </summary>
        private static void StartTrayApp()
        {
            var exe = Environment.ProcessPath;
            if (exe == null)
                return;
            AppLogger.Info("Launcher", "Starting the UltraRes tray app");
            try
            {
                Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { exe }, UseShellExecute = false })?.Dispose();
            }
            catch (Exception ex)
            {
                AppLogger.Warn("Launcher", $"Could not start tray app: {ex.Message}");
            }
        }
    }

    private sealed class TraySession : LaunchSession
    {
        private readonly NamedPipeClientStream _pipe;
        private readonly StreamReader _reader;
        private readonly StreamWriter _writer;

        public TraySession(NamedPipeClientStream pipe)
        {
            _pipe = pipe;
            _reader = new StreamReader(pipe, LaunchMessage.Utf8, false, 1024, leaveOpen: true);
            _writer = new StreamWriter(pipe, LaunchMessage.Utf8, 1024, leaveOpen: true) { AutoFlush = true };
        }

        /// <summary>
        /// False only if the request couldn't be sent. Once the tray app has
        /// it, it owns the session (even if its reply is late), so there must
        /// be no in-process fallback that would set up a second display.
        /// </summary>
        public async Task<bool> BeginAsync(LaunchOptions opts)
        {
            try
            {
                await _writer.WriteLineAsync(new LaunchMessage { Type = "begin", Args = opts.RawArgs }.ToJson())
                    .ConfigureAwait(false);
            }
            catch (IOException ex)
            {
                AppLogger.Warn("Launcher", $"Could not reach tray app: {ex.Message}");
                return false;
            }

            try
            {
                // Creating the virtual display and swapping primary takes a few seconds
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
                var reply = LaunchMessage.FromJson(await _reader.ReadLineAsync(cts.Token).ConfigureAwait(false));
                VirtualDisplay = reply is { Type: "ready", Ok: true } ? reply.VirtualDisplay : null;
                AppLogger.Info("Launcher", VirtualDisplay != null
                    ? $"Tray app redirected the game to {VirtualDisplay}"
                    : $"Tray app didn't redirect the game{(reply?.Message != null ? $": {reply.Message}" : "")}; running it normally");
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException)
            {
                AppLogger.Warn("Launcher", $"Tray app did not respond ({ex.Message}); running the game normally");
            }
            return true;
        }

        public override async ValueTask DisposeAsync()
        {
            try
            {
                // Wait for the displays to be restored before exiting, so the
                // desktop is back to normal by the time Steam sees the game close
                await _writer.WriteLineAsync(new LaunchMessage { Type = "end" }.ToJson()).ConfigureAwait(false);
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                await _reader.ReadLineAsync(cts.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }

            _reader.Dispose();
            _writer.Dispose();
            await _pipe.DisposeAsync().ConfigureAwait(false);
        }
    }

    private sealed class InProcessSession : LaunchSession
    {
        private VirtualDisplayManager? _vdd;
        private OverlayLifecycleManager? _overlay;
        private RedirectSession? _session;

        public async Task BeginAsync(LaunchOptions opts)
        {
            try
            {
                var config = ConfigService.Load(ConfigService.GetConfigPath());
                var hostPath = Path.Combine(AppContext.BaseDirectory, "OverlayHost.exe");
                _vdd = new VirtualDisplayManager();
                _overlay = new OverlayLifecycleManager(_vdd, hostPath);
                _session = await LaunchCoordinator.BeginAsync(_overlay, opts, config, CancellationToken.None)
                    .ConfigureAwait(false);
                VirtualDisplay = _session?.VirtualDisplay;
            }
            catch (Exception ex)
            {
                AppLogger.Error("Launcher", $"Redirect setup failed: {ex}");
            }
        }

        public override async ValueTask DisposeAsync()
        {
            if (_overlay != null && _session != null)
                await _overlay.EndRedirectAsync(_session).ConfigureAwait(false);
            _overlay?.Dispose();
            _vdd?.Dispose();
        }
    }
}
