using System.IO;
using UltraRes.Models;

namespace UltraRes.Services;

public static class ConfigService
{
    public static string GetConfigPath()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var dir = Path.Combine(appData, "UltraRes");
        var dest = Path.Combine(dir, "config.ini");

        if (File.Exists(dest))
            return dest;

        Directory.CreateDirectory(dir);

        // migrate from exe-local config
        var exeDir = AppContext.BaseDirectory;
        var localConfig = Path.Combine(exeDir, "config.ini");
        if (File.Exists(localConfig))
        {
            File.Copy(localConfig, dest);
            return dest;
        }

        return dest;
    }

    public static AppConfig Load(string path)
    {
        var cfg = new AppConfig();
        if (!File.Exists(path))
            return cfg;

        var section = "";
        foreach (var rawLine in File.ReadLines(path))
        {
            var line = rawLine.Trim();
            if (string.IsNullOrEmpty(line) || line.StartsWith(';') || line.StartsWith('#'))
                continue;

            // strip inline comments
            var semi = line.IndexOf(';');
            if (semi >= 0) line = line[..semi].Trim();
            var hash = line.IndexOf('#');
            if (hash >= 0) line = line[..hash].Trim();
            if (string.IsNullOrEmpty(line)) continue;

            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                section = line[1..^1].Trim();
                continue;
            }

            var (value, triggers) = SplitKeyValue(line);
            var safeTriggers = NormalizeTriggers(triggers);

            switch (section)
            {
                case "Resolutions":
                    var parts = value.Split('x');
                    if (parts.Length == 2 &&
                        uint.TryParse(parts[0].Trim(), out var w) &&
                        uint.TryParse(parts[1].Trim(), out var h))
                    {
                        cfg.Resolutions.Add(new ResolutionConfig { Width = w, Height = h, Triggers = safeTriggers });
                    }
                    break;

                case "RefreshRates":
                    if (uint.TryParse(value.Trim(), out var hz))
                        cfg.RefreshRates.Add(new RefreshRateConfig { Rate = hz, Triggers = safeTriggers });
                    break;

                case "HDR":
                    var v = value.Trim().ToLowerInvariant();
                    if (v is "on" or "off")
                        cfg.Hdr.Add(new HdrConfig { Enabled = v == "on", Triggers = safeTriggers });
                    break;

                case "ColorProfiles":
                    if (!string.IsNullOrEmpty(value))
                        cfg.ColorProfiles.Add(new ColorProfileConfig { ProfileName = value.Trim(), Triggers = safeTriggers });
                    break;

                case "ScalingOverlay":
                    var profile = ParseScalingProfile(value, safeTriggers);
                    if (profile != null)
                    {
                        cfg.ScalingOverlay.Add(profile);
                        AppLogger.Info("Config", $"Loaded scaling profile: mode={profile.Mode}, factor={profile.Factor}, sharpen={profile.SharpenPercent}, triggers={profile.Triggers}");
                    }
                    else
                    {
                        AppLogger.Warn("Config", $"Failed to parse scaling profile: key='{value}', triggers='{safeTriggers}'");
                    }
                    break;
            }
        }

        return cfg;
    }

    public static void Save(string path, AppConfig cfg)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        using var sw = new StreamWriter(path);
        sw.WriteLine("; UltraRes Configuration");
        sw.WriteLine(";");
        sw.WriteLine("; Format: resolution = trigger1.exe,trigger2.exe");
        sw.WriteLine("; Use 'default' for the value to revert to when no triggers are running");
        sw.WriteLine("; Use 'plugged-in' to trigger when on AC power");
        sw.WriteLine("; Use 'battery' to trigger when on battery power");
        sw.WriteLine("; Leave empty for manual-only switching");
        sw.WriteLine();

        sw.WriteLine("[Resolutions]");
        foreach (var r in cfg.Resolutions)
        {
            var line = $"{r.Width}x{r.Height}";
            if (!string.IsNullOrEmpty(r.Triggers)) line += " = " + r.Triggers;
            sw.WriteLine(line);
        }

        sw.WriteLine();
        sw.WriteLine("[RefreshRates]");
        foreach (var r in cfg.RefreshRates)
        {
            var line = $"{r.Rate}";
            if (!string.IsNullOrEmpty(r.Triggers)) line += " = " + r.Triggers;
            sw.WriteLine(line);
        }

        sw.WriteLine();
        sw.WriteLine("[HDR]");
        foreach (var h in cfg.Hdr)
        {
            var line = h.Enabled ? "on" : "off";
            if (!string.IsNullOrEmpty(h.Triggers)) line += " = " + h.Triggers;
            sw.WriteLine(line);
        }

        sw.WriteLine();
        sw.WriteLine("[ColorProfiles]");
        foreach (var cp in cfg.ColorProfiles)
        {
            var line = cp.ProfileName;
            if (!string.IsNullOrEmpty(cp.Triggers)) line += " = " + cp.Triggers;
            sw.WriteLine(line);
        }

        sw.WriteLine();
        sw.WriteLine("[ScalingOverlay]");
        foreach (var sp in cfg.ScalingOverlay)
        {
            var modeToken = sp.Mode switch
            {
                ScalingMode.Downscale => "downscale",
                ScalingMode.Fsr1 => "fsr1",
                ScalingMode.LanczosUpscale => "lanczos-up",
                ScalingMode.PixelPerfect => "pixel-perfect",
                _ => "downscale"
            };

            var factorToken = sp.Mode != ScalingMode.PixelPerfect
                ? sp.Factor switch
                {
                    ScalingFactor.Area178x => "1.78a",
                    ScalingFactor.Area225x => "2.25a",
                    ScalingFactor.Area400x => "4.0a",
                    _ => "2.25a"
                }
                : "";

            var sharpenToken = sp.Mode == ScalingMode.PixelPerfect
                ? ""
                : sp.SharpenPercent.ToString();

            var line = $"{modeToken},{factorToken},{sharpenToken}";
            if (!string.IsNullOrEmpty(sp.Triggers)) line += " = " + sp.Triggers;
            sw.WriteLine(line);
        }
    }

    public static string NormalizeTriggers(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        // Only allow safe exe names and "default" — strip anything with path separators or invalid chars
        var invalid = System.IO.Path.GetInvalidFileNameChars();
        return string.Join(",", s.Split(',')
            .Select(p => p.Trim())
            .Where(p => !string.IsNullOrEmpty(p) && p.IndexOfAny(invalid) < 0));
    }

    public static List<string> ValidateScalingTriggers(List<ScalingProfileConfig> profiles)
    {
        var seen = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var duplicates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var profile in profiles)
        {
            if (string.IsNullOrWhiteSpace(profile.Triggers))
                continue;

            foreach (var trigger in profile.Triggers.Split(','))
            {
                var t = trigger.Trim();
                if (string.IsNullOrEmpty(t))
                    continue;

                if (seen.ContainsKey(t))
                    duplicates.Add(t);
                else
                    seen[t] = true;
            }
        }

        return duplicates.ToList();
    }

    private static ScalingProfileConfig? ParseScalingProfile(string value, string triggers)
    {
        // value format: mode,factor,sharpen
        var parts = value.Split(',');
        if (parts.Length < 1)
            return null;

        var modeStr = parts[0].Trim().ToLowerInvariant();
        ScalingMode mode;
        switch (modeStr)
        {
            case "downscale": mode = ScalingMode.Downscale; break;
            case "fsr1": mode = ScalingMode.Fsr1; break;
            case "lanczos-up": mode = ScalingMode.LanczosUpscale; break;
            case "pixel-perfect": mode = ScalingMode.PixelPerfect; break;
            default: return null;
        }

        var factorStr = parts.Length > 1 ? parts[1].Trim().ToLowerInvariant() : "";
        var sharpenStr = parts.Length > 2 ? parts[2].Trim() : "";

        var factor = ScalingFactor.Area225x; // default
        if (!string.IsNullOrEmpty(factorStr))
        {
            switch (factorStr)
            {
                case "1.78a": factor = ScalingFactor.Area178x; break;
                case "2.25a": factor = ScalingFactor.Area225x; break;
                case "4.0a": factor = ScalingFactor.Area400x; break;
                default: return null;
            }
        }

        var sharpen = 50; // default
        if (!string.IsNullOrEmpty(sharpenStr))
        {
            if (!int.TryParse(sharpenStr, out sharpen))
                return null;
            if (sharpen < 0 || sharpen > 100)
                return null;
        }

        return new ScalingProfileConfig
        {
            Mode = mode,
            Factor = factor,
            SharpenPercent = sharpen,
            Triggers = triggers
        };
    }

    private static (string value, string triggers) SplitKeyValue(string line)
    {
        var idx = line.IndexOf('=');
        if (idx >= 0)
            return (line[..idx].Trim(), line[(idx + 1)..].Trim());
        return (line, "");
    }
}
