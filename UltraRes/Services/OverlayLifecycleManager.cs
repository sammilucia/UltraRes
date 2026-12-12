using System.IO;
using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UltraRes.Models;

namespace UltraRes.Services;

/// <summary>
/// A game redirected onto a virtual display: it renders at RenderWidth x
/// RenderHeight on <see cref="VirtualDisplay"/> and the overlay scales that
/// onto <see cref="PhysicalDisplay"/>.
/// </summary>
public sealed record RedirectSession(
    string VirtualDisplay, string PhysicalDisplay,
    uint RenderWidth, uint RenderHeight, uint NativeWidth, uint NativeHeight,
    ScalingMode Mode);

/// <summary>
/// Owns the virtual display + OverlayHost for one scaling session at a time.
///
/// Two kinds of session:
///  - Trigger: started by ProcessWatcher when a configured exe is running. The
///    game is already running, so it's captured where it is (upscale modes) or
///    moved onto a virtual display (downscale).
///  - Launch: started by the game launcher (`UltraRes.exe [options] game.exe`)
///    BEFORE the game runs, so the game starts on the virtual display. Trigger
///    events are ignored while a launch session is active.
///
/// All session changes are serialized by <see cref="_gate"/>.
/// </summary>
public class OverlayLifecycleManager : IDisposable
{
    private enum SessionKind { None, Trigger, Launch }

    private readonly VirtualDisplayManager _virtualDisplayManager;
    private readonly string _overlayHostExePath;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private SessionKind _kind = SessionKind.None;
    private CancellationTokenSource? _triggerStartCts;
    private RedirectSession? _launchSession;
    private Process? _hostProcess;
    private IpcClient? _ipcClient;
    private VirtualMonitorHandle? _monitorHandle;
    private TaskCompletionSource<bool>? _readyTcs;
    private bool _primarySwapped;
    private bool _disposed;

    public bool IsOverlayActive { get; private set; }
    public ScalingProfileConfig? ActiveProfile { get; private set; }

    public event Action<string>? StatusChanged;
    public event Action<string>? ErrorOccurred;

    public OverlayLifecycleManager(VirtualDisplayManager virtualDisplayManager, string overlayHostExePath)
    {
        _virtualDisplayManager = virtualDisplayManager;
        _overlayHostExePath = overlayHostExePath;
    }

    // ───────────────────────────── Trigger sessions ─────────────────────────────

    public async Task StartOverlayAsync(ScalingProfileConfig profile)
    {
        var cts = new CancellationTokenSource();
        Interlocked.Exchange(ref _triggerStartCts, cts)?.Cancel();

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_kind == SessionKind.Launch)
            {
                AppLogger.Info("Overlay", "Ignoring scaling trigger: a launched game owns the overlay");
                return;
            }
            if (_kind != SessionKind.None)
                await StopSessionAsync().ConfigureAwait(false);

            _kind = SessionKind.Trigger;
            if (!await StartTriggerSessionAsync(profile, cts.Token).ConfigureAwait(false))
                await StopSessionAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            AppLogger.Info("Overlay", "Scaling trigger start cancelled");
            await StopSessionAsync().ConfigureAwait(false);
        }
        finally
        {
            Interlocked.CompareExchange(ref _triggerStartCts, null, cts);
            cts.Dispose();
            _gate.Release();
        }
    }

    public async Task StopOverlayAsync()
    {
        // Abort a trigger start that's still waiting for the game window
        try { _triggerStartCts?.Cancel(); } catch (ObjectDisposedException) { }

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_kind == SessionKind.Trigger)
                await StopSessionAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<bool> StartTriggerSessionAsync(ScalingProfileConfig profile, CancellationToken ct)
    {
        string gameName = GetFirstTriggerName(profile.Triggers);
        AppLogger.Info("Overlay", $"Scaling overlay starting for {gameName}: mode={profile.Mode}, factor={profile.Factor}, sharpen={profile.SharpenPercent}");

        // Res/HDR triggers for this game fire just before us; give the mode change time to land
        await Task.Delay(2000, ct).ConfigureAwait(false);

        if (profile.Mode == ScalingMode.Downscale)
        {
            // Render above native on a virtual display, then move the game onto it
            var session = await CreateRedirectAsync(profile, 0, 0, gameName, ct).ConfigureAwait(false);
            if (session == null)
                return false;

            IntPtr hwnd = await WaitForGameWindowAsync(profile.Triggers, gameName, ct).ConfigureAwait(false);
            if (hwnd == IntPtr.Zero)
                return false;
            WindowUtil.MoveWindowToDisplay(hwnd, session.VirtualDisplay);

            return await LaunchHostAsync(profile, BuildRedirectArgs(session.Mode, profile, session), gameName, ct)
                .ConfigureAwait(false);
        }

        // Upscale modes: the game runs in a window; scale it up to fill its display
        IntPtr gameHwnd = await WaitForGameWindowAsync(profile.Triggers, gameName, ct).ConfigureAwait(false);
        if (gameHwnd == IntPtr.Zero)
            return false;

        string? output = DisplayManager.GetDisplayForWindow(gameHwnd);
        if (output == null)
        {
            AppLogger.Error("Overlay", "Could not determine which display the game window is on");
            return false;
        }

        var args = new List<string> { "--hwnd", $"0x{gameHwnd:X}", "--output-display", output };
        args.AddRange(ScalingArgs(profile.Mode, profile));
        return await LaunchHostAsync(profile, args, gameName, ct).ConfigureAwait(false);
    }

    private async Task<IntPtr> WaitForGameWindowAsync(string? triggers, string gameName, CancellationToken ct)
    {
        AppLogger.Info("Overlay", $"Waiting for {gameName} window...");
        ShowOsdPersistent($"Waiting for {gameName} to start...");
        try
        {
            for (int attempt = 0; attempt < 60; attempt++)
            {
                IntPtr hwnd = WindowUtil.FindWindowForTriggers(triggers);
                if (hwnd != IntPtr.Zero)
                {
                    AppLogger.Info("Overlay", $"Found {gameName} window: 0x{hwnd:X}");
                    return hwnd;
                }
                await Task.Delay(1000, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            DismissOsd();
        }

        AppLogger.Error("Overlay", $"Game window not found after 60s for {gameName}");
        ErrorOccurred?.Invoke($"Could not find {gameName} window");
        return IntPtr.Zero;
    }

    // ───────────────────────────── Launch sessions ─────────────────────────────

    /// <summary>
    /// Sets up a virtual display for a game that is about to be launched and
    /// starts the overlay. <paramref name="renderWidth"/>/<paramref name="renderHeight"/>
    /// of 0 derive the render size from the profile. Returns null if the game
    /// should just run normally (no scaling needed, or setup failed).
    /// </summary>
    public async Task<RedirectSession?> BeginRedirectAsync(ScalingProfileConfig profile,
        uint renderWidth, uint renderHeight, string gameName, CancellationToken ct)
    {
        try { _triggerStartCts?.Cancel(); } catch (ObjectDisposedException) { }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_kind != SessionKind.None)
                await StopSessionAsync().ConfigureAwait(false);

            _kind = SessionKind.Launch;
            var session = await CreateRedirectAsync(profile, renderWidth, renderHeight, gameName, ct)
                .ConfigureAwait(false);
            if (session != null &&
                await LaunchHostAsync(profile, BuildRedirectArgs(session.Mode, profile, session), gameName, ct)
                    .ConfigureAwait(false))
            {
                _launchSession = session;
                return session;
            }

            await StopSessionAsync().ConfigureAwait(false);
            return null;
        }
        catch
        {
            await StopSessionAsync().ConfigureAwait(false);
            throw;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Ends a launch session. No-op if <paramref name="session"/> has already
    /// ended or was replaced by a newer launch.
    /// </summary>
    public async Task EndRedirectAsync(RedirectSession session)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_kind == SessionKind.Launch && ReferenceEquals(session, _launchSession))
                await StopSessionAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    // ───────────────────────────── Shared setup ─────────────────────────────

    /// <summary>
    /// Creates a virtual display at the render size and makes it primary, so
    /// newly created game windows (and exclusive fullscreen) land on it.
    /// Caller must hold the gate.
    /// </summary>
    private async Task<RedirectSession?> CreateRedirectAsync(ScalingProfileConfig profile,
        uint renderWidth, uint renderHeight, string gameName, CancellationToken ct)
    {
        string? physical = DisplayManager.GetPrimaryDisplayDeviceName();
        var native = physical != null ? DisplayManager.GetDisplayInfo(physical) : null;
        if (physical == null || native == null)
        {
            AppLogger.Error("Overlay", "Could not read the primary display mode");
            return null;
        }
        uint nativeW = native.Value.Resolution.Width;
        uint nativeH = native.Value.Resolution.Height;

        if (renderWidth == 0 || renderHeight == 0)
            (renderWidth, renderHeight) = ScalingMath.ComputeRenderResolution(nativeW, nativeH, profile);

        if (renderWidth == nativeW && renderHeight == nativeH)
        {
            AppLogger.Info("Overlay", $"Render size equals native {nativeW}x{nativeH} — nothing to scale");
            return null;
        }

        // The direction of scaling is fixed by the sizes; keep the user's mode
        // where it fits, otherwise pick the matching default.
        var mode = profile.Mode;
        bool upscaling = renderWidth < nativeW || renderHeight < nativeH;
        if (upscaling && mode == ScalingMode.Downscale)
            mode = ScalingMode.LanczosUpscale;
        else if (!upscaling && mode != ScalingMode.Downscale)
            mode = ScalingMode.Downscale;
        if (mode != profile.Mode)
            AppLogger.Info("Overlay", $"Using {mode} instead of {profile.Mode} for {renderWidth}x{renderHeight} → {nativeW}x{nativeH}");

        AppLogger.Info("Overlay", $"Creating virtual display {renderWidth}x{renderHeight}@{native.Value.RefreshRate}Hz for {gameName} (physical {physical} {nativeW}x{nativeH})");
        ShowOsd($"Creating virtual display {renderWidth}×{renderHeight}");

        // Snapshot BEFORE requesting the monitor — the driver can add it within one poll
        var before = DisplayManager.GetActiveDisplayNames();

        // Match the physical refresh rate so the game isn't paced at 60 Hz, and
        // offer a range of resolutions around native so the game's own settings
        // can pick a different render size (the overlay adapts to whatever it is)
        _monitorHandle = _virtualDisplayManager.CreateMonitor(renderWidth, renderHeight, native.Value.RefreshRate,
            ScalingMath.VirtualDisplayModes(nativeW, nativeH));
        if (_monitorHandle is null)
        {
            ErrorOccurred?.Invoke("Virtual display driver not available");
            return null;
        }

        string? vdd = await DisplayManager.WaitForNewDisplayAsync(before, TimeSpan.FromSeconds(3), ct)
            .ConfigureAwait(false);
        if (vdd == null)
        {
            // The monitor usually has arrived by now but Windows mirrored it
            // onto an existing display (Duplicate / "PC screen only" projection)
            AppLogger.Info("Overlay", "Virtual display not on its own desktop yet — extending the desktop");
            DisplayManager.ExtendDesktop();
            vdd = await DisplayManager.WaitForNewDisplayAsync(before, TimeSpan.FromSeconds(12), ct)
                .ConfigureAwait(false);
        }
        if (vdd == null)
        {
            AppLogger.Error("Overlay", "Virtual display did not appear within 15 seconds");
            ErrorOccurred?.Invoke("Virtual display did not appear");
            return null;
        }

        // Keep display triggers (resolution, HDR, color profile) on the physical display
        DisplayManager.ManagedDeviceName = physical;
        _primarySwapped = true;
        if (!DisplayManager.MakeDisplayPrimary(vdd))
        {
            AppLogger.Error("Overlay", "Failed to make the virtual display primary");
            ErrorOccurred?.Invoke("Failed to make virtual display primary");
            return null;
        }
        AppLogger.Info("Overlay", $"Virtual display {vdd} is now primary");

        // Extending can switch the physical display to the mode Windows saved
        // for this display layout; put it back to what it was
        var current = DisplayManager.GetDisplayInfo(physical);
        if (current != null && current.Value.Resolution != native.Value.Resolution)
        {
            AppLogger.Info("Overlay", $"Restoring {physical} to {nativeW}x{nativeH} (layout change set {current.Value.Resolution.Width}x{current.Value.Resolution.Height})");
            DisplayManager.ChangeResolution(native.Value.Resolution);
        }

        // Let Windows settle the topology change
        await Task.Delay(1000, ct).ConfigureAwait(false);

        return new RedirectSession(vdd, physical, renderWidth, renderHeight, nativeW, nativeH, mode);
    }

    private static List<string> BuildRedirectArgs(ScalingMode mode, ScalingProfileConfig profile, RedirectSession session)
    {
        var args = new List<string>
        {
            "--capture-display", session.VirtualDisplay,
            "--output-display", session.PhysicalDisplay
        };
        args.AddRange(ScalingArgs(mode, profile));
        return args;
    }

    private static IEnumerable<string> ScalingArgs(ScalingMode mode, ScalingProfileConfig profile)
    {
        yield return "--mode";
        yield return ModeToken(mode);
        if (mode != ScalingMode.PixelPerfect)
        {
            yield return "--sharpen";
            yield return ScalingMath.ValidateSharpenPercent(profile.SharpenPercent).ToString();
        }
    }

    public static string ModeToken(ScalingMode mode) => mode switch
    {
        ScalingMode.Downscale => "downscale",
        ScalingMode.Fsr1 => "fsr1",
        ScalingMode.LanczosUpscale => "lanczos-up",
        ScalingMode.PixelPerfect => "pixel-perfect",
        _ => "downscale"
    };

    /// <summary>
    /// Starts OverlayHost and waits for it to report ready. Caller must hold the gate.
    /// </summary>
    private async Task<bool> LaunchHostAsync(ScalingProfileConfig profile, List<string> args,
        string gameName, CancellationToken ct)
    {
        if (!File.Exists(_overlayHostExePath))
        {
            AppLogger.Error("Overlay", $"OverlayHost.exe not found at '{_overlayHostExePath}'");
            ErrorOccurred?.Invoke("OverlayHost.exe is missing");
            return false;
        }

        string pipeName = IpcClient.GeneratePipeName(Environment.ProcessId);
        args.Add("--pipe");
        args.Add(pipeName);

        var startInfo = new ProcessStartInfo
        {
            FileName = _overlayHostExePath,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var arg in args)
            startInfo.ArgumentList.Add(arg);

        AppLogger.Info("Overlay", $"Launching OverlayHost: {string.Join(" ", args)}");

        var host = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        host.Exited += OnHostProcessExited;
        _hostProcess = host;
        _ipcClient = new IpcClient();
        _readyTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        try
        {
            if (!host.Start())
            {
                AppLogger.Error("Overlay", "Failed to start OverlayHost process");
                return false;
            }

            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectCts.CancelAfter(TimeSpan.FromSeconds(10));
            await _ipcClient.ConnectAsync(pipeName, connectCts.Token).ConfigureAwait(false);

            _ipcClient.MessageReceived += OnIpcMessageReceived;
            _ipcClient.Disconnected += OnIpcDisconnected;

            using var readyCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            readyCts.CancelAfter(TimeSpan.FromSeconds(10));
            await using var reg = readyCts.Token.Register(() => _readyTcs.TrySetResult(false));

            if (!await _readyTcs.Task.ConfigureAwait(false))
            {
                ct.ThrowIfCancellationRequested();
                AppLogger.Error("Overlay", "OverlayHost did not become ready");
                ErrorOccurred?.Invoke("Overlay failed to start");
                return false;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppLogger.Error("Overlay", $"OverlayHost launch/IPC failed: {ex.Message}");
            return false;
        }

        IsOverlayActive = true;
        ActiveProfile = profile;
        AppLogger.Info("Overlay", $"Scaling overlay ACTIVE for {gameName}");
        StatusChanged?.Invoke("Overlay active");
        return true;
    }

    // ───────────────────────────── Host events ─────────────────────────────

    private void OnHostProcessExited(object? sender, EventArgs e)
    {
        _readyTcs?.TrySetResult(false);
        _ = HandleHostFailureAsync(sender as Process, "Overlay host exited unexpectedly");
    }

    private void OnIpcDisconnected()
    {
        _readyTcs?.TrySetResult(false);
        _ = HandleHostFailureAsync(_hostProcess, "IPC connection to overlay host lost");
    }

    private void OnIpcMessageReceived(IpcMessage msg)
    {
        switch (msg.Type)
        {
            case IpcMessageType.StatusReady:
                _readyTcs?.TrySetResult(true);
                break;

            case IpcMessageType.StatusError:
                string detail = DescribeError(msg.Payload);
                AppLogger.Error("Overlay", $"OverlayHost error: {detail}");
                // Fails a pending start immediately; once active, the host exits on its own if fatal
                _readyTcs?.TrySetResult(false);
                break;

            case IpcMessageType.StatusCaptureLost:
                AppLogger.Warn("Overlay", "OverlayHost lost capture of its target");
                break;

            case IpcMessageType.StatusShuttingDown:
                AppLogger.Info("Overlay", "OverlayHost is shutting down");
                break;
        }
    }

    private static string DescribeError(byte[] payload)
    {
        if (payload.Length < 4)
            return "(no details)";
        uint code = BinaryPrimitives.ReadUInt32LittleEndian(payload);
        string text = Encoding.UTF8.GetString(payload, 4, payload.Length - 4);
        return $"code {code}: {text}";
    }

    /// <summary>
    /// The host died or dropped IPC while running: tear the session down
    /// (which also restores the displays — a launched game then moves back to
    /// the physical display rather than being stranded on an invisible one).
    /// </summary>
    private async Task HandleHostFailureAsync(Process? host, string reason)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (host == null || !ReferenceEquals(host, _hostProcess) || !IsOverlayActive)
                return;

            AppLogger.Error("Overlay", reason);
            ErrorOccurred?.Invoke(reason);
            await StopSessionAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    // ───────────────────────────── Teardown ─────────────────────────────

    /// <summary>
    /// Stops the host (gracefully, then by force), restores the primary display
    /// and removes the virtual display. Caller must hold the gate.
    /// </summary>
    private async Task StopSessionAsync()
    {
        if (_kind == SessionKind.None && _hostProcess == null && _monitorHandle == null)
            return;

        string gameName = ActiveProfile != null ? GetFirstTriggerName(ActiveProfile.Triggers) : "game";
        AppLogger.Info("Overlay", $"Scaling session stopping ({_kind}) for {gameName}");

        var host = _hostProcess;
        _hostProcess = null;
        if (host != null)
            host.Exited -= OnHostProcessExited;

        if (_ipcClient is not null)
        {
            _ipcClient.MessageReceived -= OnIpcMessageReceived;
            _ipcClient.Disconnected -= OnIpcDisconnected;
            try
            {
                using var sendCts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                await _ipcClient.SendAsync(new IpcMessage(IpcMessageType.CmdShutdown, Array.Empty<byte>()), sendCts.Token)
                    .ConfigureAwait(false);
            }
            catch
            {
                // Pipe may already be broken — fall through to force kill
            }
        }

        if (host != null)
        {
            try
            {
                if (!host.HasExited)
                {
                    using var exitCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    await host.WaitForExitAsync(exitCts.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                try { host.Kill(); } catch { }
                AppLogger.Warn("Overlay", "Force-killed OverlayHost");
            }
            catch (InvalidOperationException)
            {
                // Never started
            }
            host.Dispose();
        }

        _ipcClient?.Dispose();
        _ipcClient = null;

        CleanupDisplays();

        _kind = SessionKind.None;
        _launchSession = null;
        IsOverlayActive = false;
        ActiveProfile = null;
        _readyTcs = null;
        StatusChanged?.Invoke("Overlay stopped");
    }

    /// <summary>Restore primary BEFORE destroying the virtual monitor.</summary>
    private void CleanupDisplays()
    {
        if (_primarySwapped)
        {
            AppLogger.Info("Overlay", "Restoring physical display as primary");
            DisplayManager.RestorePrimaryDisplay();
            _primarySwapped = false;
        }
        DisplayManager.ManagedDeviceName = null;

        if (_monitorHandle is not null)
        {
            _virtualDisplayManager.DestroyMonitor(_monitorHandle);
            _monitorHandle = null;
        }
    }

    // ───────────────────────────── Helpers ─────────────────────────────

    /// <summary>
    /// Extracts a friendly game name from the first trigger (strips .exe extension).
    /// </summary>
    private static string GetFirstTriggerName(string? triggers)
    {
        if (string.IsNullOrEmpty(triggers))
            return "game";
        var first = triggers.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        if (string.IsNullOrEmpty(first))
            return "game";
        return first.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? first[..^4]
            : first;
    }

    private static void ShowOsd(string message) =>
        System.Windows.Application.Current?.Dispatcher.BeginInvoke(() => Views.OsdWindow.Show(message));

    private static void ShowOsdPersistent(string message) =>
        System.Windows.Application.Current?.Dispatcher.BeginInvoke(() => Views.OsdWindow.ShowPersistent(message));

    private static void DismissOsd() =>
        System.Windows.Application.Current?.Dispatcher.BeginInvoke(() => Views.OsdWindow.Dismiss());

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try { _triggerStartCts?.Cancel(); } catch (ObjectDisposedException) { }

        // Best-effort synchronous cleanup on exit: wait briefly for an in-flight
        // start to notice cancellation, then tear down regardless.
        bool gotGate = _gate.Wait(TimeSpan.FromSeconds(5));
        try
        {
            StopSessionAsync().GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            AppLogger.Error("Overlay", $"Cleanup on dispose failed: {ex.Message}");
            CleanupDisplays();
        }
        finally
        {
            if (gotGate) _gate.Release();
        }

        GC.SuppressFinalize(this);
    }
}
