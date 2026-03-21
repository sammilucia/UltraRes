using System.Diagnostics;
using UltraRes.Models;

namespace UltraRes.Services;

public class ProcessWatcher : IDisposable
{
    public event Action<List<string>>? DisplayChanged;
    public event Action<bool>? HdrChanged;
    public event Action<string>? ColorProfileChanged;

    private AppConfig _config = new();

    /// <summary>
    /// Accumulated set of all process names seen since app launch (e.g. "chrome.exe").
    /// Used by the settings UI for autocomplete suggestions.
    /// </summary>
    public static IReadOnlyCollection<string> RunningProcessNames => _knownProcessNames;
    private static readonly HashSet<string> _knownProcessNames = new(StringComparer.OrdinalIgnoreCase);

    public void Start(AppConfig config)
    {
        _config = config;
        // First poll happens via the 1s timer in NotifyIconManager (UI thread).
        // _firstPoll flag ensures defaults are enforced on that first tick.
    }

    public void UpdateConfig(AppConfig config) => _config = config;

    private record Trigger(string[] ExeNames, DisplayManager.Resolution? Res, uint? Rate, bool? Hdr, string? ColorProfile);

    // Called from the main tray logic on a timer
    public void Poll()
    {
        var cfg = _config;
        var running = GetRunningProcesses();
        foreach (var name in running)
            _knownProcessNames.Add(name);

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

        foreach (var t in triggers)
        {
            if (!IsProcessRunning(t.ExeNames, running)) continue;

            if (t.Res is { } res)
            {
                resTriggered = true;
                if (!_activeRes)
                {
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
                    DisplayManager.SetColorProfile(cp);
                    changes.Add(StripProfileExt(cp));
                    ColorProfileChanged?.Invoke(cp);
                    _activeColorProfile = true;
                    _desiredColorProfile = cp;
                }
            }
        }

        // Revert to defaults (also enforce on first poll after startup)
        if (!resTriggered && (_activeRes || _firstPoll) && defaultRes.HasValue)
        {
            DisplayManager.ChangeResolution(defaultRes.Value);
            if (!_firstPoll) changes.Add($"{defaultRes.Value.Width}x{defaultRes.Value.Height}");
            _activeRes = false;
        }
        if (!rateTriggered && (_activeRate || _firstPoll) && defaultRate.HasValue)
        {
            DisplayManager.ChangeRefreshRate(defaultRate.Value);
            if (!_firstPoll) changes.Add($"{defaultRate.Value} Hz");
            _activeRate = false;
        }
        if (!hdrTriggered && (_activeHdr || _firstPoll) && defaultHdr.HasValue)
        {
            DisplayManager.SetHdr(defaultHdr.Value);
            if (!_firstPoll) changes.Add(defaultHdr.Value ? "HDR On" : "HDR Off");
            HdrChanged?.Invoke(defaultHdr.Value);
            _activeHdr = false;
        }
        if (!cpTriggered && (_activeColorProfile || _firstPoll) && defaultColorProfile != null)
        {
            DisplayManager.SetColorProfile(defaultColorProfile);
            if (!_firstPoll) changes.Add(StripProfileExt(defaultColorProfile));
            ColorProfileChanged?.Invoke(defaultColorProfile);
            _activeColorProfile = false;
            _desiredColorProfile = defaultColorProfile;
        }

        // If no color profile trigger or revert happened this poll, but we have a
        // desired profile, verify it's still active. Windows resets the color profile
        // when display mode changes (res/rate/HDR), so we need to re-apply it.
        if (!_firstPoll && _desiredColorProfile != null)
        {
            var actual = DisplayManager.GetCurrentColorProfile();
            if (!string.Equals(Norm(actual), Norm(_desiredColorProfile), StringComparison.OrdinalIgnoreCase))
            {
                DisplayManager.SetColorProfile(_desiredColorProfile);
                ColorProfileChanged?.Invoke(_desiredColorProfile);
            }
        }

        // Fire OSD notification (skip silent first-poll enforcement on startup)
        if (changes.Count > 0 && !_firstPoll)
            DisplayChanged?.Invoke(changes);

        _firstPoll = false;
    }

    private bool _activeRes, _activeRate, _activeHdr, _activeColorProfile;
    private bool _firstPoll = true;
    private string? _desiredColorProfile;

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
                   running.Contains(name);
        });
    }

    private static bool IsDefault(string triggers)
    {
        return triggers.Split(',').All(t => t.Trim().Equals("default", StringComparison.OrdinalIgnoreCase));
    }

    public void Dispose() { }
}
