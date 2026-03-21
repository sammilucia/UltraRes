namespace UltraRes.Models;

public class AppConfig
{
    public List<ResolutionConfig> Resolutions { get; set; } = new();
    public List<RefreshRateConfig> RefreshRates { get; set; } = new();
    public List<HdrConfig> Hdr { get; set; } = new();
    public List<ColorProfileConfig> ColorProfiles { get; set; } = new();
}

public class ResolutionConfig
{
    public uint Width { get; set; }
    public uint Height { get; set; }
    public string Triggers { get; set; } = "";
}

public class RefreshRateConfig
{
    public uint Rate { get; set; }
    public string Triggers { get; set; } = "";
}

public class HdrConfig
{
    public bool Enabled { get; set; }
    public string Triggers { get; set; } = "";
}

public class ColorProfileConfig
{
    public string ProfileName { get; set; } = "";
    public string Triggers { get; set; } = "";
}
