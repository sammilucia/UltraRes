using System.IO;
using System.Runtime.InteropServices;

namespace UltraRes.Services;

public static class DisplayManager
{
    #region Constants

    private const uint ENUM_CURRENT_SETTINGS = 0xFFFFFFFF;
    private const uint CDS_UPDATEREGISTRY = 0x00000001;
    private const uint DISP_CHANGE_SUCCESSFUL = 0;
    private const uint QDC_ONLY_ACTIVE_PATHS = 0x00000002;
    private const uint DISPLAYCONFIG_DEVICE_INFO_GET_ADVANCED_COLOR_INFO = 9;
    private const uint DISPLAYCONFIG_DEVICE_INFO_SET_ADVANCED_COLOR_STATE = 10;

    private const uint DM_DISPLAYFREQUENCY = 0x00400000;

    #endregion

    #region Structs

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DEVMODE
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmDeviceName;
        public ushort dmSpecVersion;
        public ushort dmDriverVersion;
        public ushort dmSize;
        public ushort dmDriverExtra;
        public uint dmFields;
        public int dmPositionX;
        public int dmPositionY;
        public uint dmDisplayOrientation;
        public uint dmDisplayFixedOutput;
        public short dmColor;
        public short dmDuplex;
        public short dmYResolution;
        public short dmTTOption;
        public short dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmFormName;
        public ushort dmLogPixels;
        public uint dmBitsPerPel;
        public uint dmPelsWidth;
        public uint dmPelsHeight;
        public uint dmDisplayFlags;
        public uint dmDisplayFrequency;
        public uint dmICMMethod;
        public uint dmICMIntent;
        public uint dmMediaType;
        public uint dmDitherType;
        public uint dmReserved1;
        public uint dmReserved2;
        public uint dmPanningWidth;
        public uint dmPanningHeight;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_PATH_SOURCE_INFO
    {
        public LUID adapterId;
        public uint id;
        public uint modeInfoIdx;
        public uint statusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_RATIONAL
    {
        public uint Numerator;
        public uint Denominator;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_PATH_TARGET_INFO
    {
        public LUID adapterId;
        public uint id;
        public uint modeInfoIdx;
        public uint outputTechnology;
        public uint rotation;
        public uint scaling;
        public DISPLAYCONFIG_RATIONAL refreshRate;
        public uint scanLineOrdering;
        public int targetAvailable;
        public uint statusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_PATH_INFO
    {
        public DISPLAYCONFIG_PATH_SOURCE_INFO sourceInfo;
        public DISPLAYCONFIG_PATH_TARGET_INFO targetInfo;
        public uint flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_MODE_INFO
    {
        public uint infoType;
        public uint id;
        public LUID adapterId;
        private unsafe fixed byte modeData[64];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_DEVICE_INFO_HEADER
    {
        public uint type;
        public uint size;
        public LUID adapterId;
        public uint id;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO
    {
        public DISPLAYCONFIG_DEVICE_INFO_HEADER header;
        public uint value;
        public uint colorEncoding;
        public uint bitsPerColorChannel;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_SET_ADVANCED_COLOR_STATE
    {
        public DISPLAYCONFIG_DEVICE_INFO_HEADER header;
        public uint value;
    }

    #endregion

    #region P/Invoke

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int EnumDisplaySettingsW(string? deviceName, uint modeNum, ref DEVMODE devMode);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ChangeDisplaySettingsW(ref DEVMODE devMode, uint flags);

    [DllImport("user32.dll")]
    private static extern int GetDisplayConfigBufferSizes(uint flags, out uint numPathArrayElements, out uint numModeInfoArrayElements);

    [DllImport("user32.dll")]
    private static extern int QueryDisplayConfig(uint flags, ref uint numPathArrayElements,
        [Out] DISPLAYCONFIG_PATH_INFO[] pathArray, ref uint numModeInfoArrayElements,
        [Out] DISPLAYCONFIG_MODE_INFO[] modeInfoArray, IntPtr currentTopologyId);

    [DllImport("user32.dll")]
    private static extern int DisplayConfigGetDeviceInfo(ref DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO requestPacket);

    [DllImport("user32.dll")]
    private static extern int DisplayConfigSetDeviceInfo(ref DISPLAYCONFIG_SET_ADVANCED_COLOR_STATE setPacket);

    [DllImport("mscms.dll", CharSet = CharSet.Unicode)]
    private static extern bool WcsAssociateColorProfileWithDevice(
        uint scope,
        string pProfileName,
        string pDeviceName);

    [DllImport("mscms.dll", CharSet = CharSet.Unicode)]
    private static extern bool WcsDisassociateColorProfileFromDevice(
        uint scope,
        string pProfileName,
        string pDeviceName);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DISPLAY_DEVICE
    {
        public uint cb;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceString;
        public uint StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceKey;
    }

    private const uint DISPLAY_DEVICE_ACTIVE = 0x1;
    private const uint DISPLAY_DEVICE_PRIMARY_DEVICE = 0x4;
    private const uint EDD_GET_DEVICE_INTERFACE_NAME = 0x1;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplayDevicesW(string? lpDevice, uint iDevNum, ref DISPLAY_DEVICE lpDisplayDevice, uint dwFlags);

    #endregion

    #region Public API

    public record struct Resolution(uint Width, uint Height);
    public record struct DisplayInfo(Resolution Resolution, uint RefreshRate);

    public static DisplayInfo? GetCurrentDisplay()
    {
        var dm = new DEVMODE();
        dm.dmSize = (ushort)Marshal.SizeOf<DEVMODE>();
        if (EnumDisplaySettingsW(null, ENUM_CURRENT_SETTINGS, ref dm) == 0)
            return null;
        return new DisplayInfo(new Resolution(dm.dmPelsWidth, dm.dmPelsHeight), dm.dmDisplayFrequency);
    }

    public static List<Resolution> GetAvailableResolutions()
    {
        var seen = new HashSet<Resolution>();
        var list = new List<Resolution>();
        var dm = new DEVMODE();
        dm.dmSize = (ushort)Marshal.SizeOf<DEVMODE>();

        for (uint i = 0; EnumDisplaySettingsW(null, i, ref dm) != 0; i++)
        {
            var res = new Resolution(dm.dmPelsWidth, dm.dmPelsHeight);
            if (seen.Add(res))
                list.Add(res);
        }
        return list;
    }

    public static List<uint> GetAvailableRefreshRates()
    {
        var seen = new HashSet<uint>();
        var list = new List<uint>();
        var dm = new DEVMODE();
        dm.dmSize = (ushort)Marshal.SizeOf<DEVMODE>();

        for (uint i = 0; EnumDisplaySettingsW(null, i, ref dm) != 0; i++)
        {
            if (seen.Add(dm.dmDisplayFrequency))
                list.Add(dm.dmDisplayFrequency);
        }
        return list;
    }

    public static bool ChangeResolution(Resolution res)
    {
        // get current refresh rate
        var dm = new DEVMODE();
        dm.dmSize = (ushort)Marshal.SizeOf<DEVMODE>();
        if (EnumDisplaySettingsW(null, ENUM_CURRENT_SETTINGS, ref dm) == 0)
            return false;
        var currentHz = dm.dmDisplayFrequency;

        // try to find mode matching resolution + current refresh rate
        var mode = new DEVMODE();
        mode.dmSize = (ushort)Marshal.SizeOf<DEVMODE>();
        for (uint i = 0; EnumDisplaySettingsW(null, i, ref mode) != 0; i++)
        {
            if (mode.dmPelsWidth == res.Width && mode.dmPelsHeight == res.Height &&
                mode.dmDisplayFrequency == currentHz)
            {
                return ChangeDisplaySettingsW(ref mode, CDS_UPDATEREGISTRY) == DISP_CHANGE_SUCCESSFUL;
            }
        }

        // fallback: resolution only
        mode.dmSize = (ushort)Marshal.SizeOf<DEVMODE>();
        for (uint i = 0; EnumDisplaySettingsW(null, i, ref mode) != 0; i++)
        {
            if (mode.dmPelsWidth == res.Width && mode.dmPelsHeight == res.Height)
                return ChangeDisplaySettingsW(ref mode, CDS_UPDATEREGISTRY) == DISP_CHANGE_SUCCESSFUL;
        }

        return false;
    }

    public static bool ChangeRefreshRate(uint hz)
    {
        var dm = new DEVMODE();
        dm.dmSize = (ushort)Marshal.SizeOf<DEVMODE>();
        if (EnumDisplaySettingsW(null, ENUM_CURRENT_SETTINGS, ref dm) == 0)
            return false;

        dm.dmDisplayFrequency = hz;
        dm.dmFields = DM_DISPLAYFREQUENCY;
        return ChangeDisplaySettingsW(ref dm, 0) == DISP_CHANGE_SUCCESSFUL;
    }

    public static bool? IsHdrEnabled()
    {
        var paths = GetActivePaths();
        if (paths == null || paths.Length == 0) return null;

        var info = new DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO();
        info.header.type = DISPLAYCONFIG_DEVICE_INFO_GET_ADVANCED_COLOR_INFO;
        info.header.size = (uint)Marshal.SizeOf<DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO>();
        info.header.adapterId = paths[0].targetInfo.adapterId;
        info.header.id = paths[0].targetInfo.id;

        if (DisplayConfigGetDeviceInfo(ref info) != 0)
            return null;

        return (info.value & 0x2) != 0;
    }

    public static bool SetHdr(bool enable)
    {
        var paths = GetActivePaths();
        if (paths == null || paths.Length == 0) return false;

        var state = new DISPLAYCONFIG_SET_ADVANCED_COLOR_STATE();
        state.header.type = DISPLAYCONFIG_DEVICE_INFO_SET_ADVANCED_COLOR_STATE;
        state.header.size = (uint)Marshal.SizeOf<DISPLAYCONFIG_SET_ADVANCED_COLOR_STATE>();
        state.header.adapterId = paths[0].targetInfo.adapterId;
        state.header.id = paths[0].targetInfo.id;
        state.value = enable ? 1u : 0u;

        return DisplayConfigSetDeviceInfo(ref state) == 0;
    }

    private static DISPLAYCONFIG_PATH_INFO[]? GetActivePaths()
    {
        if (GetDisplayConfigBufferSizes(QDC_ONLY_ACTIVE_PATHS, out var pathCount, out var modeCount) != 0)
            return null;

        var paths = new DISPLAYCONFIG_PATH_INFO[pathCount];
        var modes = new DISPLAYCONFIG_MODE_INFO[modeCount];

        if (QueryDisplayConfig(QDC_ONLY_ACTIVE_PATHS, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero) != 0)
            return null;

        return paths;
    }

    public static uint Gcd(uint a, uint b)
    {
        while (b != 0) { var t = b; b = a % b; a = t; }
        return a;
    }

    public static string AspectRatio(uint w, uint h)
    {
        var d = Gcd(w, h);
        return $"{w / d}:{h / d}";
    }

    // ── Color Profiles ──

    private const uint WCS_PROFILE_MANAGEMENT_SCOPE_CURRENT_USER = 1;

    /// <summary>
    /// Lists all installed ICC color profile filenames from the system color directory.
    /// </summary>
    public static List<string> GetInstalledColorProfiles()
    {
        var profiles = new List<string>();
        try
        {
            var colorDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.System),
                "spool", "drivers", "color");
            if (Directory.Exists(colorDir))
            {
                foreach (var f in Directory.GetFiles(colorDir, "*.ic?"))
                    profiles.Add(Path.GetFileName(f));
                foreach (var f in Directory.GetFiles(colorDir, "*.cdmp"))
                    profiles.Add(Path.GetFileName(f));
            }
        }
        catch { /* access denied */ }

        return profiles.Distinct(StringComparer.OrdinalIgnoreCase)
                       .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                       .ToList();
    }


    /// <summary>
    /// Gets the current default ICC color profile name for the primary display.
    /// Reads from registry (DisplayCAL approach) since WcsGetDefaultColorProfile
    /// doesn't work reliably on all systems (especially with HDR).
    /// </summary>
    public static string? GetCurrentColorProfile()
    {
        try
        {
            string? regSubPath = GetPrimaryMonitorRegistrySubPath();
            if (regSubPath == null) return null;

            const string basePath = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ICM\ProfileAssociations\Display";
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(basePath + @"\" + regSubPath);
            var val = key?.GetValue("ICMProfile");
            // REG_MULTI_SZ returns string[], REG_SZ returns string
            // DisplayCAL: "last existing file in the list is active" — but Windows
            // convention for REG_MULTI_SZ ICMProfile is first = active.
            if (val is string[] arr && arr.Length > 0)
                return arr[^1]; // last entry is active (DisplayCAL convention)
            if (val is string s && !string.IsNullOrEmpty(s))
                return s;
        }
        catch { }
        return null;
    }

    /// <summary>
    /// Finds the primary display adapter name via EnumDisplayDevices.
    /// </summary>
    private static string? FindPrimaryAdapter(uint flags = 0)
    {
        var dd = new DISPLAY_DEVICE();
        dd.cb = (uint)Marshal.SizeOf<DISPLAY_DEVICE>();
        for (uint i = 0; EnumDisplayDevicesW(null, i, ref dd, flags); i++)
        {
            if ((dd.StateFlags & DISPLAY_DEVICE_PRIMARY_DEVICE) != 0)
                return dd.DeviceName;
            dd.cb = (uint)Marshal.SizeOf<DISPLAY_DEVICE>();
        }
        return null;
    }

    /// <summary>
    /// Gets the registry sub-path for the primary monitor from its DeviceKey.
    /// Returns the last two segments, e.g. "{guid}\0003" (DisplayCAL's "monkey" approach).
    /// </summary>
    private static string? GetPrimaryMonitorRegistrySubPath()
    {
        string? primaryAdapter = FindPrimaryAdapter();
        if (primaryAdapter == null) return null;

        var mon = new DISPLAY_DEVICE();
        mon.cb = (uint)Marshal.SizeOf<DISPLAY_DEVICE>();
        for (uint i = 0; EnumDisplayDevicesW(primaryAdapter, i, ref mon, 0); i++)
        {
            if ((mon.StateFlags & DISPLAY_DEVICE_ACTIVE) != 0 && !string.IsNullOrEmpty(mon.DeviceKey))
            {
                // DeviceKey is like "\Registry\Machine\System\...\{guid}\0003"
                // We need the last two segments: "{guid}\0003"
                var parts = mon.DeviceKey.Split('\\');
                if (parts.Length >= 2)
                    return parts[^2] + @"\" + parts[^1];
            }
            mon.cb = (uint)Marshal.SizeOf<DISPLAY_DEVICE>();
        }
        return null;
    }

    /// <summary>
    /// Gets the DeviceKey for the primary monitor's active display device.
    /// </summary>
    private static string? GetPrimaryMonitorDeviceKey()
    {
        string? primaryAdapter = FindPrimaryAdapter();
        if (primaryAdapter == null) return null;

        var mon = new DISPLAY_DEVICE();
        mon.cb = (uint)Marshal.SizeOf<DISPLAY_DEVICE>();
        for (uint i = 0; EnumDisplayDevicesW(primaryAdapter, i, ref mon, 0); i++)
        {
            if ((mon.StateFlags & DISPLAY_DEVICE_ACTIVE) != 0 && !string.IsNullOrEmpty(mon.DeviceKey))
                return mon.DeviceKey;
            mon.cb = (uint)Marshal.SizeOf<DISPLAY_DEVICE>();
        }
        return null;
    }

    /// <summary>
    /// Sets the default ICC color profile for the primary display.
    /// Uses WcsAssociateColorProfileWithDevice (DisplayCAL approach) which makes
    /// the associated profile the default. Falls back to registry write.
    /// </summary>
    public static bool SetColorProfile(string profileName)
    {
        // Validate profile name — only allow filename characters (no path traversal)
        if (string.IsNullOrWhiteSpace(profileName) ||
            profileName.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) >= 0)
            return false;

        try
        {
            // DisplayCAL approach: use WcsAssociateColorProfileWithDevice with DeviceKey
            string? deviceKey = GetPrimaryMonitorDeviceKey();
            if (deviceKey != null)
            {
                if (WcsAssociateColorProfileWithDevice(WCS_PROFILE_MANAGEMENT_SCOPE_CURRENT_USER,
                        profileName, deviceKey))
                    return true;
            }

            // Fallback: write directly to registry
            string? regSubPath = GetPrimaryMonitorRegistrySubPath();
            if (regSubPath != null)
            {
                const string basePath = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ICM\ProfileAssociations\Display";
                using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(basePath + @"\" + regSubPath, true);
                if (key != null)
                {
                    key.SetValue("ICMProfile", new[] { profileName }, Microsoft.Win32.RegistryValueKind.MultiString);
                    return true;
                }
            }
        }
        catch { }
        return false;
    }

    #endregion
}
