using System.IO;
using System.Globalization;
using UltraRes.Models;

namespace UltraRes.Services;

/// <summary>
/// Command line for launching a game through UltraRes, gamescope-style:
///
///   UltraRes.exe [options] [--] &lt;game command&gt; [game args...]
///
/// e.g. as Steam launch options: "C:\Program Files\UltraRes\UltraRes.exe" -w 1280 -h 720 %command%
///
/// Options override the game's [ScalingOverlay] profile from the config (matched
/// by exe name). Parsing stops at the first non-option token or at "--"; the
/// rest is the game command, passed through untouched.
/// </summary>
public sealed class LaunchOptions
{
    public string? Mode { get; set; }
    public string? Factor { get; set; }
    public int? Sharpen { get; set; }
    public uint? Width { get; set; }
    public uint? Height { get; set; }

    /// <summary>The launcher's arguments as given (forwarded to the tray app).</summary>
    public string[] RawArgs { get; private set; } = Array.Empty<string>();

    /// <summary>Game executable/command followed by its arguments.</summary>
    public List<string> Command { get; } = new();

    public string GameExeName => Path.GetFileName(Command.Count > 0 ? Command[0] : "");

    public bool HasOverrides => Mode != null || Factor != null || Sharpen != null || Width != null;

    public const string Usage =
        "Usage: UltraRes.exe [options] [--] <game command> [args...]\n\n" +
        "Runs the game on a virtual display and scales it onto your monitor.\n" +
        "Without options, uses the game's Scaling Overlay profile from Settings.\n\n" +
        "Options:\n" +
        "  -w, --width <px>      Render width (virtual display size)\n" +
        "  -h, --height <px>     Render height\n" +
        "  -m, --mode <mode>     downscale | fsr1 | lanczos-up | pixel-perfect\n" +
        "  -f, --factor <area>   1.78a | 2.25a | 4.0a (render size relative to native)\n" +
        "  -s, --sharpen <0-100> Sharpening strength\n\n" +
        "Steam: set the game's launch options to\n" +
        "  \"C:\\Program Files\\UltraRes\\UltraRes.exe\" %command%";

    /// <summary>
    /// Parses launcher arguments. Returns null when <paramref name="args"/> is
    /// empty (normal tray startup). Throws <see cref="FormatException"/> for
    /// malformed options; the message is user-facing.
    /// </summary>
    public static LaunchOptions? Parse(string[] args)
    {
        if (args.Length == 0)
            return null;

        var opts = new LaunchOptions { RawArgs = args };
        int i = 0;
        for (; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg == "--")
            {
                i++;
                break;
            }
            if (!arg.StartsWith('-'))
                break;

            string Value()
            {
                if (i + 1 >= args.Length)
                    throw new FormatException($"Missing value for {arg}");
                return args[++i];
            }

            switch (arg)
            {
                case "-w" or "--width":
                    opts.Width = ParseSize(arg, Value());
                    break;
                case "-h" or "--height":
                    opts.Height = ParseSize(arg, Value());
                    break;
                case "-m" or "--mode":
                    opts.Mode = Value().ToLowerInvariant();
                    if (ParseMode(opts.Mode) == null)
                        throw new FormatException($"Unknown mode '{opts.Mode}'");
                    break;
                case "-f" or "--factor":
                    opts.Factor = Value().ToLowerInvariant();
                    if (ParseFactor(opts.Factor) == null)
                        throw new FormatException($"Unknown factor '{opts.Factor}'");
                    break;
                case "-s" or "--sharpen":
                    if (!int.TryParse(Value(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var sharpen) ||
                        sharpen < 0 || sharpen > 100)
                        throw new FormatException($"{arg} must be 0-100");
                    opts.Sharpen = sharpen;
                    break;
                default:
                    throw new FormatException($"Unknown option '{arg}'");
            }
        }

        if ((opts.Width == null) != (opts.Height == null))
            throw new FormatException("--width and --height must be given together");

        for (; i < args.Length; i++)
            opts.Command.Add(args[i]);

        if (opts.Command.Count == 0)
            throw new FormatException("No game command given");

        return opts;
    }

    /// <summary>
    /// The scaling profile for this launch: the config profile whose triggers
    /// include the game exe, with command line options applied on top. Null if
    /// there's neither (the game then runs normally).
    /// </summary>
    public ScalingProfileConfig? ResolveProfile(AppConfig config)
    {
        string exe = GameExeName;
        var configured = config.ScalingOverlay.FirstOrDefault(p =>
            (p.Triggers ?? "").Split(',', StringSplitOptions.TrimEntries)
                .Any(t => t.Equals(exe, StringComparison.OrdinalIgnoreCase)));

        if (configured == null && !HasOverrides)
            return null;

        var profile = new ScalingProfileConfig
        {
            Mode = configured?.Mode ?? ScalingMode.Downscale,
            Factor = configured?.Factor ?? ScalingFactor.Area225x,
            SharpenPercent = configured?.SharpenPercent ?? 50,
            Triggers = exe
        };
        if (Mode != null) profile.Mode = ParseMode(Mode)!.Value;
        if (Factor != null) profile.Factor = ParseFactor(Factor)!.Value;
        if (Sharpen != null) profile.SharpenPercent = Sharpen.Value;

        // With an explicit render size the scaling direction follows the size
        // (see OverlayLifecycleManager.CreateRedirectAsync)
        return profile;
    }

    private static uint ParseSize(string arg, string value)
    {
        if (!uint.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var size) ||
            size < 320 || size > 16384)
            throw new FormatException($"{arg} must be a pixel size between 320 and 16384");
        // The virtual display needs even dimensions
        return size & ~1u;
    }

    private static ScalingMode? ParseMode(string mode) => mode switch
    {
        "downscale" => ScalingMode.Downscale,
        "fsr1" => ScalingMode.Fsr1,
        "lanczos-up" => ScalingMode.LanczosUpscale,
        "pixel-perfect" => ScalingMode.PixelPerfect,
        _ => null
    };

    private static ScalingFactor? ParseFactor(string factor) => factor switch
    {
        "1.78a" => ScalingFactor.Area178x,
        "2.25a" => ScalingFactor.Area225x,
        "4.0a" => ScalingFactor.Area400x,
        _ => null
    };
}
