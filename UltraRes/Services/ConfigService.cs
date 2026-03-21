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
        sw.WriteLine("; Use 'default' for the resolution/rate to revert to when no triggers are running");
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

    private static (string value, string triggers) SplitKeyValue(string line)
    {
        var idx = line.IndexOf('=');
        if (idx >= 0)
            return (line[..idx].Trim(), line[(idx + 1)..].Trim());
        return (line, "");
    }
}
