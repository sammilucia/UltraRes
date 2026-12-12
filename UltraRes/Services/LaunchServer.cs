using System.IO;
using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using UltraRes.Models;

namespace UltraRes.Services;

/// <summary>
/// One line of JSON on the launch pipe.
///   launcher → tray: { "type": "begin", "args": [...] }   then later { "type": "end" }
///   tray → launcher: { "type": "ready", "ok": true, "virtualDisplay": "\\.\DISPLAY5" }
///                    { "type": "ended" }
/// </summary>
public sealed class LaunchMessage
{
    public string Type { get; set; } = "";
    public string[]? Args { get; set; }
    public bool Ok { get; set; }
    public string? VirtualDisplay { get; set; }
    public string? Message { get; set; }

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

    public static LaunchMessage? FromJson(string? line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return null;
        try { return JsonSerializer.Deserialize<LaunchMessage>(line, JsonOptions); }
        catch (JsonException) { return null; }
    }

    /// <summary>Per-logon-session pipe the tray app listens on.</summary>
    public static string PipeName => $"UltraRes_Launch_{Process.GetCurrentProcess().SessionId}";

    public static readonly Encoding Utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
}

/// <summary>
/// Shared by the tray's launch server and the launcher's in-process fallback:
/// resolves the scaling profile and redirects the game onto a virtual display.
/// </summary>
public static class LaunchCoordinator
{
    public static async Task<RedirectSession?> BeginAsync(OverlayLifecycleManager overlay,
        LaunchOptions opts, AppConfig config, CancellationToken ct)
    {
        string exe = opts.GameExeName;
        string gameName = Path.GetFileNameWithoutExtension(exe);

        var profile = opts.ResolveProfile(config);
        if (profile == null)
        {
            AppLogger.Info("Launch", $"No scaling profile or options for {exe}; running it normally");
            return null;
        }

        AppLogger.Info("Launch", $"Redirecting {exe}: mode={profile.Mode}, factor={profile.Factor}, sharpen={profile.SharpenPercent}, size={(opts.Width is { } w ? $"{w}x{opts.Height}" : "auto")}");
        var session = await overlay.BeginRedirectAsync(profile, opts.Width ?? 0, opts.Height ?? 0, gameName, ct)
            .ConfigureAwait(false);

        if (session != null)
        {
            Views.OsdWindow.Show(
                $"{gameName}  ·  {session.RenderWidth}×{session.RenderHeight} → {session.NativeWidth}×{session.NativeHeight}  ·  {ModeLabel(session.Mode)}");
        }
        return session;
    }

    private static string ModeLabel(ScalingMode mode) => mode switch
    {
        ScalingMode.Downscale => "Downscale",
        ScalingMode.Fsr1 => "FSR 1",
        ScalingMode.LanczosUpscale => "Lanczos",
        ScalingMode.PixelPerfect => "Pixel-perfect",
        _ => mode.ToString()
    };
}

/// <summary>
/// Runs in the tray app: accepts launch requests from `UltraRes.exe [options] game.exe`
/// processes and holds the redirect session for as long as the launcher stays
/// connected. A launcher that dies (Steam's Stop button, a crash) drops the
/// pipe, which ends the session and restores the displays.
/// </summary>
public sealed class LaunchServer : IDisposable
{
    private readonly OverlayLifecycleManager _overlay;
    private readonly CancellationTokenSource _cts = new();
    private Task? _acceptLoop;

    public LaunchServer(OverlayLifecycleManager overlay)
    {
        _overlay = overlay;
    }

    public void Start()
    {
        _acceptLoop = Task.Run(AcceptLoopAsync);
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            NamedPipeServerStream pipe;
            try
            {
                pipe = new NamedPipeServerStream(LaunchMessage.PipeName, PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            }
            catch (IOException ex)
            {
                AppLogger.Error("Launch", $"Could not create launch pipe: {ex.Message}");
                return;
            }

            try
            {
                await pipe.WaitForConnectionAsync(_cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                pipe.Dispose();
                return;
            }

            _ = Task.Run(() => HandleClientAsync(pipe));
        }
    }

    private async Task HandleClientAsync(NamedPipeServerStream pipe)
    {
        var ct = _cts.Token;
        string? exeName = null;
        RedirectSession? session = null;

        using (pipe)
        {
            using var reader = new StreamReader(pipe, LaunchMessage.Utf8, false, 1024, leaveOpen: true);
            using var writer = new StreamWriter(pipe, LaunchMessage.Utf8, 1024, leaveOpen: true) { AutoFlush = true };

            try
            {
                var request = LaunchMessage.FromJson(await reader.ReadLineAsync(ct).ConfigureAwait(false));
                if (request?.Type != "begin" || request.Args == null)
                    return;

                LaunchOptions opts;
                try
                {
                    opts = LaunchOptions.Parse(request.Args)!;
                }
                catch (FormatException ex)
                {
                    await writer.WriteLineAsync(new LaunchMessage { Type = "ready", Message = ex.Message }.ToJson()).ConfigureAwait(false);
                    return;
                }

                // Apply this game's resolution/HDR/color triggers now, so the
                // physical mode has settled before the virtual display is sized
                exeName = opts.GameExeName;
                await OnUiThreadAsync(() => App.Watcher.BeginLaunchedSession(exeName)).ConfigureAwait(false);

                try
                {
                    session = await LaunchCoordinator.BeginAsync(_overlay, opts, App.Config, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    AppLogger.Error("Launch", $"Redirect setup failed: {ex}");
                }

                await writer.WriteLineAsync(new LaunchMessage
                {
                    Type = "ready",
                    Ok = session != null,
                    VirtualDisplay = session?.VirtualDisplay
                }.ToJson()).ConfigureAwait(false);

                // Hold the session until the launcher says the game exited, or disconnects
                while (true)
                {
                    var msg = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                    if (msg == null)
                    {
                        AppLogger.Info("Launch", $"Launcher for {exeName} disconnected");
                        break;
                    }
                    if (LaunchMessage.FromJson(msg)?.Type == "end")
                        break;
                }

                if (session != null)
                {
                    await _overlay.EndRedirectAsync(session).ConfigureAwait(false);
                    session = null;
                }
                try
                {
                    await writer.WriteLineAsync(new LaunchMessage { Type = "ended" }.ToJson()).ConfigureAwait(false);
                }
                catch (IOException) { }
            }
            catch (OperationCanceledException) { }
            catch (IOException) { }
            catch (Exception ex)
            {
                AppLogger.Error("Launch", $"Launch session error: {ex}");
            }
            finally
            {
                if (session != null)
                {
                    try { await _overlay.EndRedirectAsync(session).ConfigureAwait(false); }
                    catch (Exception ex) { AppLogger.Error("Launch", $"Ending session failed: {ex.Message}"); }
                }
                if (exeName != null)
                {
                    var name = exeName;
                    await OnUiThreadAsync(() => App.Watcher.EndLaunchedSession(name)).ConfigureAwait(false);
                }
            }
        }
    }

    private static Task OnUiThreadAsync(Action action)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher == null)
        {
            action();
            return Task.CompletedTask;
        }
        return dispatcher.InvokeAsync(action).Task;
    }

    public void Dispose()
    {
        // Not disposed: client handlers may still be observing the token
        _cts.Cancel();
        try { _acceptLoop?.Wait(TimeSpan.FromSeconds(1)); } catch { }
    }
}
