using System.Diagnostics;
using System.Management;
using UltraRes.Models;

namespace UltraRes.Services;

public class ProcessWatcher : IDisposable
{
    // Existing events (unchanged)
    public event Action<List<string>>? DisplayChanged;
    public event Action<bool>? HdrChanged;
    public event Action<string>? ColorProfileChanged;

    // New event for scaling overlay (Task 5.3)
    public event Action<ScalingProfileConfig, bool>? ScalingOverlayTriggered;

    private AppConfig _config = new();

    /// <summary>
    /// Accumulated set of all process names seen since app launch (e.g. "chrome.exe").
    /// Used by the settings UI for autocomplete suggestions.
    /// </summary>
    public static IReadOnlyCollection<string> RunningProcessNames => _knownProcessNames;
    private static readonly HashSet<string> _knownProcessNames = new(StringComparer.OrdinalIgnoreCase);

    // WMI event watchers (Task 5.1)
    private ManagementEventWatcher? _startWatcher;
    private ManagementEventWatcher? _stopWatcher;
    private bool _usingWmiFallback;
    private System.Threading.Timer? _fallbackTimer;

    // Scaling overlay state tracking (Task 5.3)
    private ScalingProfileConfig? _activeScalingProfile;

    // Games started through the launcher (`UltraRes.exe <game>`). They count as
    // running for HDR/refresh/color triggers from the moment the launch is
    // requested, and are excluded from scaling triggers since the launch
    // session owns scaling. While any launch session is active, resolution
    // triggers are ignored entirely: the game's resolution is set by the
    // launch, and changing the physical display mid-session would fight it.
    // Touched only on the UI thread.
    private readonly HashSet<string> _launchedExes = new(StringComparer.OrdinalIgnoreCase);

    private bool _activeRes, _activeRate, _activeHdr, _activeColorProfile;
    private string? _desiredColorProfile;

    private PowerStateWatcher? _powerStateWatcher;

    public void Start(AppConfig config, PowerStateWatcher? powerStateWatcher = null)
    {
        _config = config;
        _powerStateWatcher = powerStateWatcher;

        // Subscribe to power state changes to re-evaluate triggers
        if (_powerStateWatcher != null)
            _powerStateWatcher.PowerStateChanged += OnPowerStateChanged;

        // Task 5.2: Startup enumeration — populate known processes and apply active triggers
        var running = GetRunningProcesses();
        foreach (var name in running)
            _knownProcessNames.Add(name);

        // Apply any already-active triggers (replaces _firstPoll logic)
        ApplyTriggers(running, isStartup: true);

        // Task 5.1 / 5.2: Try WMI subscriptions, fall back to polling on failure
        try
        {
            SubscribeWmiEvents();
        }
        catch (ManagementException ex)
        {
            _usingWmiFallback = true;
            System.Diagnostics.Debug.WriteLine(
                $"[ProcessWatcher] WMI subscription failed, falling back to 1s polling: {ex.Message}");
            // Poll on the UI thread: trigger handlers rebuild the tray menu
            _fallbackTimer = new System.Threading.Timer(
                _ => System.Windows.Application.Current?.Dispatcher.InvokeAsync(Poll),
                null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        }
    }

    /// <summary>Whether WMI subscriptions failed and we're using the 1-second polling fallback.</summary>
    public bool IsUsingWmiFallback => _usingWmiFallback;

    public void UpdateConfig(AppConfig config) => _config = config;

    /// <summary>A launcher session for this exe is starting. Call on the UI thread.</summary>
    public void BeginLaunchedSession(string exeName)
    {
        _launchedExes.Add(exeName);
        Poll();
    }

    /// <summary>A launcher session for this exe has ended. Call on the UI thread.</summary>
    public void EndLaunchedSession(string exeName)
    {
        _launchedExes.Remove(exeName);
        Poll();
    }

    private record Trigger(string[] ExeNames, DisplayManager.Resolution? Res, uint? Rate, bool? Hdr, string? ColorProfile);

    // Task 5.1: Subscribe to WMI process start/stop events
    private void SubscribeWmiEvents()
    {
        // We filter in the callback, not in WQL, because WQL OR chains
        // for many process names are fragile.
        _startWatcher = new ManagementEventWatcher(
            new WqlEventQuery("SELECT * FROM Win32_ProcessStartTrace"));
        _startWatcher.EventArrived += OnWmiProcessStart;
        _startWatcher.Start();

        _stopWatcher = new ManagementEventWatcher(
            new WqlEventQuery("SELECT * FROM Win32_ProcessStopTrace"));
        _stopWatcher.EventArrived += OnWmiProcessStop;
        _stopWatcher.Start();
    }

    private void OnWmiProcessStart(object sender, EventArrivedEventArgs e)
    {
        var processName = e.NewEvent["ProcessName"]?.ToString();
        if (string.IsNullOrEmpty(processName)) return;

        _knownProcessNames.Add(processName);

        if (!MatchesAnyTrigger(processName)) return;

        // WMI callbacks arrive on thread pool threads — dispatch to UI thread
        System.Windows.Application.Current?.Dispatcher.InvokeAsync(() => Poll());
    }

    private void OnWmiProcessStop(object sender, EventArrivedEventArgs e)
    {
        var processName = e.NewEvent["ProcessName"]?.ToString();
        if (string.IsNullOrEmpty(processName)) return;

        if (!MatchesAnyTrigger(processName)) return;

        // WMI callbacks arrive on thread pool threads — dispatch to UI thread
        System.Windows.Application.Current?.Dispatcher.InvokeAsync(() => Poll());
    }

    private void OnPowerStateChanged(PowerStateWatcher.PowerState newState)
    {
        AppLogger.Info("Trigger", $"Power state changed to {newState}, re-evaluating triggers");
        Poll();
    }

    /// <summary>
    /// Checks if a process name matches any configured trigger across all trigger types.
    /// </summary>
    private bool MatchesAnyTrigger(string processName)
    {
        var cfg = _config;

        foreach (var r in cfg.Resolutions)
        {
            if (TriggersContain(r.Triggers, processName)) return true;
        }
        foreach (var r in cfg.RefreshRates)
        {
            if (TriggersContain(r.Triggers, processName)) return true;
        }
        foreach (var h in cfg.Hdr)
        {
            if (TriggersContain(h.Triggers, processName)) return true;
        }
        foreach (var cp in cfg.ColorProfiles)
        {
            if (TriggersContain(cp.Triggers, processName)) return true;
        }
        foreach (var sp in cfg.ScalingOverlay)
        {
            if (TriggersContain(sp.Triggers, processName)) return true;
        }

        return false;
    }

    private static bool TriggersContain(string? triggers, string processName)
    {
        if (string.IsNullOrEmpty(triggers)) return false;
        var names = triggers.Split(',', StringSplitOptions.TrimEntries);
        return names.Any(n => n.Equals(processName, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Re-evaluates all triggers against currently running processes.
    /// Called by WMI event handlers and by the fallback timer.
    /// </summary>
    public void Poll()
    {
        var running = GetRunningProcesses();
        foreach (var name in running)
            _knownProcessNames.Add(name);
        running.UnionWith(_launchedExes);

        ApplyTriggers(running, isStartup: false);
    }

    private void ApplyTriggers(HashSet<string> running, bool isStartup)
    {
        var cfg = _config;

        // Build defaults and triggers from config
        DisplayManager.Resolution? defaultRes = null;
        uint? defaultRate = null;
        bool? defaultHdr = null;
        string? defaultColorProfile = null;
        var triggers = new List<Trigger>();

        foreach (var r in cfg.Resolutions)
        {
            var names = (r.Triggers ?? "").Split(',', StringSplitOptions.TrimEntries);
            if (names.Any(n => n.Equals("default", StringComparison.OrdinalIgnoreCase)))
                defaultRes = new DisplayManager.Resolution(r.Width, r.Height);
            if (!string.IsNullOrEmpty(r.Triggers) && !IsDefault(r.Triggers))
                triggers.Add(new Trigger(names, new DisplayManager.Resolution(r.Width, r.Height), null, null, null));
        }

        foreach (var r in cfg.RefreshRates)
        {
            var names = (r.Triggers ?? "").Split(',', StringSplitOptions.TrimEntries);
            if (names.Any(n => n.Equals("default", StringComparison.OrdinalIgnoreCase)))
                defaultRate = r.Rate;
            if (!string.IsNullOrEmpty(r.Triggers) && !IsDefault(r.Triggers))
                triggers.Add(new Trigger(names, null, r.Rate, null, null));
        }

        foreach (var h in cfg.Hdr)
        {
            var names = (h.Triggers ?? "").Split(',', StringSplitOptions.TrimEntries);
            if (names.Any(n => n.Equals("default", StringComparison.OrdinalIgnoreCase)))
                defaultHdr = h.Enabled;
            if (!string.IsNullOrEmpty(h.Triggers) && !IsDefault(h.Triggers))
                triggers.Add(new Trigger(names, null, null, h.Enabled, null));
        }

        foreach (var cp in cfg.ColorProfiles)
        {
            var names = (cp.Triggers ?? "").Split(',', StringSplitOptions.TrimEntries);
            if (names.Any(n => n.Equals("default", StringComparison.OrdinalIgnoreCase)))
                defaultColorProfile = cp.ProfileName;
            if (!string.IsNullOrEmpty(cp.Triggers) && !IsDefault(cp.Triggers))
                triggers.Add(new Trigger(names, null, null, null, cp.ProfileName));
        }

        bool resTriggered = false, rateTriggered = false, hdrTriggered = false, cpTriggered = false;
        var changes = new List<string>();

        bool launchSessionActive = _launchedExes.Count > 0;

        foreach (var t in triggers)
        {
            if (!IsTriggerActive(t.ExeNames, running)) continue;

            if (t.Res is { } res && !launchSessionActive)
            {
                resTriggered = true;
                if (!_activeRes)
                {
                    AppLogger.Info("Trigger", $"Changing resolution to {res.Width}x{res.Height} for {string.Join(",", t.ExeNames)}");
                    DisplayManager.ChangeResolution(res);
                    changes.Add($"{res.Width}x{res.Height}");
                    _activeRes = true;
                }
            }
            if (t.Rate is { } rate)
            {
                rateTriggered = true;
                if (!_activeRate)
                {
                    AppLogger.Info("Trigger", $"Changing refresh rate to {rate}Hz for {string.Join(",", t.ExeNames)}");
                    DisplayManager.ChangeRefreshRate(rate);
                    changes.Add($"{rate} Hz");
                    _activeRate = true;
                }
            }
            if (t.Hdr is { } hdr)
            {
                hdrTriggered = true;
                if (!_activeHdr)
                {
                    AppLogger.Info("Trigger", $"Setting HDR {(hdr ? "On" : "Off")} for {string.Join(",", t.ExeNames)}");
                    DisplayManager.SetHdr(hdr);
                    changes.Add(hdr ? "HDR On" : "HDR Off");
                    HdrChanged?.Invoke(hdr);
                    _activeHdr = true;
                }
            }
            if (t.ColorProfile is { } cp)
            {
                cpTriggered = true;
                if (!_activeColorProfile)
                {
                    AppLogger.Info("Trigger", $"Setting color profile {cp} for {string.Join(",", t.ExeNames)}");
                    DisplayManager.SetColorProfile(cp);
                    changes.Add(StripProfileExt(cp));
                    ColorProfileChanged?.Invoke(cp);
                    _activeColorProfile = true;
                    _desiredColorProfile = cp;
                }
            }
        }

        // Revert to defaults when triggers stop (also enforce on startup)
        if (!resTriggered && !launchSessionActive && (_activeRes || isStartup) && defaultRes.HasValue)
        {
            if (!isStartup) AppLogger.Info("Trigger", $"Reverting resolution to default {defaultRes.Value.Width}x{defaultRes.Value.Height}");
            DisplayManager.ChangeResolution(defaultRes.Value);
            if (!isStartup) changes.Add($"{defaultRes.Value.Width}x{defaultRes.Value.Height}");
            _activeRes = false;
        }
        if (!rateTriggered && (_activeRate || isStartup) && defaultRate.HasValue)
        {
            if (!isStartup) AppLogger.Info("Trigger", $"Reverting refresh rate to default {defaultRate.Value}Hz");
            DisplayManager.ChangeRefreshRate(defaultRate.Value);
            if (!isStartup) changes.Add($"{defaultRate.Value} Hz");
            _activeRate = false;
        }
        if (!hdrTriggered && (_activeHdr || isStartup) && defaultHdr.HasValue)
        {
            if (!isStartup) AppLogger.Info("Trigger", $"Reverting HDR to default {(defaultHdr.Value ? "On" : "Off")}");
            DisplayManager.SetHdr(defaultHdr.Value);
            if (!isStartup) changes.Add(defaultHdr.Value ? "HDR On" : "HDR Off");
            HdrChanged?.Invoke(defaultHdr.Value);
            _activeHdr = false;
        }
        if (!cpTriggered && (_activeColorProfile || isStartup) && defaultColorProfile != null)
        {
            if (!isStartup) AppLogger.Info("Trigger", $"Reverting color profile to default {defaultColorProfile}");
            DisplayManager.SetColorProfile(defaultColorProfile);
            if (!isStartup) changes.Add(StripProfileExt(defaultColorProfile));
            ColorProfileChanged?.Invoke(defaultColorProfile);
            _activeColorProfile = false;
            _desiredColorProfile = defaultColorProfile;
        }

        // Re-apply desired color profile if Windows reset it (display mode changes do this)
        if (!isStartup && _desiredColorProfile != null)
        {
            var actual = DisplayManager.GetCurrentColorProfile();
            if (!string.Equals(Norm(actual), Norm(_desiredColorProfile), StringComparison.OrdinalIgnoreCase))
            {
                DisplayManager.SetColorProfile(_desiredColorProfile);
                ColorProfileChanged?.Invoke(_desiredColorProfile);
            }
        }

        // Task 5.3: Process scaling overlay triggers (launcher-managed games excluded)
        var scalingCandidates = new HashSet<string>(running, StringComparer.OrdinalIgnoreCase);
        scalingCandidates.ExceptWith(_launchedExes);
        ProcessScalingOverlayTriggers(scalingCandidates);

        // Fire OSD notification (skip silent startup enforcement)
        if (changes.Count > 0 && !isStartup)
            DisplayChanged?.Invoke(changes);
    }

    // Task 5.3: Check scaling overlay profiles and fire events
    private void ProcessScalingOverlayTriggers(HashSet<string> running)
    {
        var cfg = _config;
        ScalingProfileConfig? matchedProfile = null;

        foreach (var profile in cfg.ScalingOverlay)
        {
            if (string.IsNullOrEmpty(profile.Triggers)) continue;
            var names = profile.Triggers.Split(',', StringSplitOptions.TrimEntries);
            if (IsTriggerActive(names, running))
            {
                matchedProfile = profile;
                break;
            }
        }

        if (matchedProfile != null && _activeScalingProfile == null)
        {
            // Scaling trigger started
            AppLogger.Info("ProcessWatcher", $"Scaling trigger START: mode={matchedProfile.Mode}, triggers={matchedProfile.Triggers}");
            _activeScalingProfile = matchedProfile;
            ScalingOverlayTriggered?.Invoke(matchedProfile, true);
        }
        else if (matchedProfile != null && _activeScalingProfile != null
                 && !ReferenceEquals(matchedProfile, _activeScalingProfile))
        {
            // Different profile matched — stop old, start new
            var oldProfile = _activeScalingProfile;
            _activeScalingProfile = null;
            ScalingOverlayTriggered?.Invoke(oldProfile, false);
            _activeScalingProfile = matchedProfile;
            ScalingOverlayTriggered?.Invoke(matchedProfile, true);
        }
        else if (matchedProfile == null && _activeScalingProfile != null)
        {
            // Scaling trigger stopped
            AppLogger.Info("ProcessWatcher", $"Scaling trigger STOP: {_activeScalingProfile.Triggers}");
            var oldProfile = _activeScalingProfile;
            _activeScalingProfile = null;
            ScalingOverlayTriggered?.Invoke(oldProfile, false);
        }
    }

    private static string Norm(string? s)
        => string.IsNullOrEmpty(s) ? "" : System.IO.Path.GetFileName(s).Trim();

    private static string StripProfileExt(string name)
        => System.IO.Path.GetFileNameWithoutExtension(name);

    private static HashSet<string> GetRunningProcesses()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in Process.GetProcesses())
        {
            try { set.Add(p.ProcessName + ".exe"); }
            catch { /* access denied for some system processes */ }
            finally { p.Dispose(); }
        }
        return set;
    }

    private static bool IsProcessRunning(string[] exeNames, HashSet<string> running)
    {
        return exeNames.Any(n =>
        {
            var name = n.Trim();
            return !string.IsNullOrEmpty(name) &&
                   !name.Equals("default", StringComparison.OrdinalIgnoreCase) &&
                   !name.Equals("plugged-in", StringComparison.OrdinalIgnoreCase) &&
                   !name.Equals("battery", StringComparison.OrdinalIgnoreCase) &&
                   running.Contains(name);
        });
    }

    /// <summary>
    /// Checks if a trigger set matches based on exe names OR power state keywords.
    /// </summary>
    private bool IsTriggerActive(string[] exeNames, HashSet<string> running)
    {
        // First check exe-based triggers
        if (IsProcessRunning(exeNames, running))
            return true;

        // Then check power state keywords
        if (_powerStateWatcher == null) return false;

        var currentPower = _powerStateWatcher.CurrentState;
        return exeNames.Any(n =>
        {
            var name = n.Trim();
            return name.Equals("plugged-in", StringComparison.OrdinalIgnoreCase) &&
                   currentPower == PowerStateWatcher.PowerState.PluggedIn;
        }) || exeNames.Any(n =>
        {
            var name = n.Trim();
            return name.Equals("battery", StringComparison.OrdinalIgnoreCase) &&
                   currentPower == PowerStateWatcher.PowerState.Battery;
        });
    }

    private static bool IsDefault(string triggers)
    {
        return triggers.Split(',').All(t => t.Trim().Equals("default", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Returns true if the trigger string contains ONLY special keywords (default, plugged-in, battery)
    /// with no exe-based triggers.
    /// </summary>
    private static bool IsSpecialOnly(string triggers)
    {
        string[] specialKeywords = ["default", "plugged-in", "battery"];
        return triggers.Split(',').All(t =>
            specialKeywords.Contains(t.Trim(), StringComparer.OrdinalIgnoreCase));
    }

    public void Dispose()
    {
        // Unsubscribe WMI watchers
        if (_startWatcher != null)
        {
            _startWatcher.Stop();
            _startWatcher.Dispose();
            _startWatcher = null;
        }
        if (_stopWatcher != null)
        {
            _stopWatcher.Stop();
            _stopWatcher.Dispose();
            _stopWatcher = null;
        }

        // Dispose fallback timer
        _fallbackTimer?.Dispose();
        _fallbackTimer = null;
    }
}
