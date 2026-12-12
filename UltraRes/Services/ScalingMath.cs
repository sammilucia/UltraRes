using System;
using UltraRes.Models;

namespace UltraRes.Services;

public static class ScalingMath
{
    public static (uint Width, uint Height) ComputeSuperResolution(uint nativeW, uint nativeH, ScalingFactor factor)
    {
        double multiplier = factor switch
        {
            ScalingFactor.Area178x => Math.Sqrt(1.78),   // ~1.3342 linear
            ScalingFactor.Area225x => 1.5,                // sqrt(2.25) = 1.5
            ScalingFactor.Area400x => 2.0,                // sqrt(4.0) = 2.0
            _ => 1.0
        };

        uint w = (uint)(Math.Round(nativeW * multiplier / 2.0) * 2);
        uint h = (uint)(Math.Round(nativeH * multiplier / 2.0) * 2);
        return (w, h);
    }

    /// <summary>
    /// Resolution the game renders at (the virtual display size) for a profile.
    /// Downscale renders above native; the upscale modes render below it by the
    /// same area factor. Pixel-perfect renders at an exact half so every game
    /// pixel becomes a 2×2 block.
    /// </summary>
    public static (uint Width, uint Height) ComputeRenderResolution(uint nativeW, uint nativeH, ScalingProfileConfig profile)
    {
        switch (profile.Mode)
        {
            case ScalingMode.Downscale:
                return ComputeSuperResolution(nativeW, nativeH, profile.Factor);
            case ScalingMode.PixelPerfect:
                return (nativeW / 2, nativeH / 2);
            default:
                var (superW, _) = ComputeSuperResolution(nativeW, nativeH, profile.Factor);
                double linear = (double)superW / nativeW;
                uint w = (uint)(Math.Round(nativeW / linear / 2.0) * 2);
                uint h = (uint)(Math.Round(nativeH / linear / 2.0) * 2);
                return (w, h);
        }
    }

    /// <summary>
    /// Resolutions the virtual display offers besides the requested one:
    /// native scaled down (for upscaling) and up (for supersampling), keeping
    /// native's aspect ratio. Even dimensions only.
    /// </summary>
    public static List<(uint Width, uint Height)> VirtualDisplayModes(uint nativeW, uint nativeH)
    {
        double[] scales = { 0.5, 2.0 / 3.0, 0.75, 1.0, Math.Sqrt(1.78), 1.5, 2.0 };
        var modes = new List<(uint, uint)>();
        foreach (var scale in scales)
        {
            uint w = (uint)(Math.Round(nativeW * scale / 2.0) * 2);
            uint h = (uint)(Math.Round(nativeH * scale / 2.0) * 2);
            if (w <= 16384 && h <= 16384 && !modes.Contains((w, h)))
                modes.Add((w, h));
        }
        return modes;
    }

    public static (int ScaleFactor, int OffsetX, int OffsetY) ComputePixelPerfectGeometry(
        uint srcW, uint srcH, uint tgtW, uint tgtH)
    {
        int n = 1;
        while (srcW * (uint)(n + 1) <= tgtW && srcH * (uint)(n + 1) <= tgtH)
            n++;

        int offsetX = (int)(tgtW - srcW * (uint)n) / 2;
        int offsetY = (int)(tgtH - srcH * (uint)n) / 2;
        return (n, offsetX, offsetY);
    }

    public static string GetScalingFactorLabel(ScalingFactor factor) => factor switch
    {
        ScalingFactor.Area178x => "1.78x area",
        ScalingFactor.Area225x => "2.25x area",
        ScalingFactor.Area400x => "4.0x area",
        _ => factor.ToString()
    };

    public static int ValidateSharpenPercent(int value) => Math.Clamp(value, 0, 100);
}
