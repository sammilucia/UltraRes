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
    private const uint DM_PELSWIDTH = 0x00080000;
    private const uint DM_PELSHEIGHT = 0x00100000;
    private const uint DM_POSITION = 0x00000020;

    private const uint CDS_SET_PRIMARY = 0x00000010;
    private const uint CDS_NORESET = 0x10000000;
    private const uint CDS_RESET = 0x40000000;

    // SetDisplayConfig flags
    private const uint SDC_APPLY = 0x00000080;
    private const uint SDC_TOPOLOGY_INTERNAL = 0x00000001;
    private const uint SDC_TOPOLOGY_CLONE = 0x00000002;
    private const uint SDC_TOPOLOGY_EXTEND = 0x00000004;
    private const uint SDC_TOPOLOGY_EXTERNAL = 0x00000008;
    private const uint SDC_USE_DATABASE_CURRENT = 0x0000000F;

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
        // Union of source/target/desktop-image modes (48 bytes, so the struct is
        // 64 like the native one). Source mode: position.x @12, position.y @16.
        public unsafe fixed byte modeData[48];

        public unsafe int PositionX
        {
            get { fixed (byte* p = modeData) return *(int*)(p + 12); }
            set { fixed (byte* p = modeData) *(int*)(p + 12) = value; }
        }

        public unsafe int PositionY
        {
            get { fixed (byte* p = modeData) return *(int*)(p + 16); }
            set { fixed (byte* p = modeData) *(int*)(p + 16) = value; }
        }
    }

    private const uint DISPLAYCONFIG_MODE_INFO_TYPE_SOURCE = 1;
    private const uint SDC_USE_SUPPLIED_DISPLAY_CONFIG = 0x00000020;
    private const uint SDC_SAVE_TO_DATABASE = 0x00000200;
    private const uint SDC_ALLOW_CHANGES = 0x00000400;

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

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DISPLAYCONFIG_SOURCE_DEVICE_NAME
    {
        public DISPLAYCONFIG_DEVICE_INFO_HEADER header;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string viewGdiDeviceName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFOEX
    {
        public uint cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szDevice;
    }

    #endregion

    #region P/Invoke

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int EnumDisplaySettingsW(string? deviceName, uint modeNum, ref DEVMODE devMode);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ChangeDisplaySettingsW(ref DEVMODE devMode, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int ChangeDisplaySettingsExW(
        string? lpszDeviceName, ref DEVMODE lpDevMode, IntPtr hwnd, uint dwflags, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int ChangeDisplaySettingsExW(
        string? lpszDeviceName, IntPtr lpDevMode, IntPtr hwnd, uint dwflags, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern int GetDisplayConfigBufferSizes(uint flags, out uint numPathArrayElements, out uint numModeInfoArrayElements);

    [DllImport("user32.dll")]
    private static extern int QueryDisplayConfig(uint flags, ref uint numPathArrayElements,
        [Out] DISPLAYCONFIG_PATH_INFO[] pathArray, ref uint numModeInfoArrayElements,
        [Out] DISPLAYCONFIG_MODE_INFO[] modeInfoArray, IntPtr currentTopologyId);

    [DllImport("user32.dll")]
    private static extern int SetDisplayConfig(
        uint numPathArrayElements,
        [In] DISPLAYCONFIG_PATH_INFO[]? pathArray,
        uint numModeInfoArrayElements,
        [In] DISPLAYCONFIG_MODE_INFO[]? modeInfoArray,
        uint flags);

    [DllImport("user32.dll")]
    private static extern int DisplayConfigGetDeviceInfo(ref DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO requestPacket);

    [DllImport("user32.dll")]
    private static extern int DisplayConfigGetDeviceInfo(ref DISPLAYCONFIG_SOURCE_DEVICE_NAME requestPacket);

    [DllImport("user32.dll")]
    private static extern int DisplayConfigSetDeviceInfo(ref DISPLAYCONFIG_SET_ADVANCED_COLOR_STATE setPacket);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFOEX lpmi);

    private const uint MONITOR_DEFAULTTONEAREST = 2;
    private const uint DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME = 1;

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

    /// <summary>
    /// GDI device name (e.g. \\.\DISPLAY1) that resolution, refresh, HDR and
    /// color profile changes act on. Null means the current primary display.
    /// Set while a virtual display has been made primary, so triggers and the
    /// tray menu keep controlling the physical display.
    /// </summary>
    public static string? ManagedDeviceName { get; set; }

    public static DisplayInfo? GetCurrentDisplay() => GetDisplayInfo(ManagedDeviceName);

    /// <summary>Current mode of a display (null device name = primary).</summary>
    public static DisplayInfo? GetDisplayInfo(string? deviceName)
    {
        var dm = new DEVMODE();
        dm.dmSize = (ushort)Marshal.SizeOf<DEVMODE>();
        if (EnumDisplaySettingsW(deviceName, ENUM_CURRENT_SETTINGS, ref dm) == 0)
            return null;
        return new DisplayInfo(new Resolution(dm.dmPelsWidth, dm.dmPelsHeight), dm.dmDisplayFrequency);
    }

    public static List<Resolution> GetAvailableResolutions()
    {
        var seen = new HashSet<Resolution>();
        var list = new List<Resolution>();
        var dm = new DEVMODE();
        dm.dmSize = (ushort)Marshal.SizeOf<DEVMODE>();

        for (uint i = 0; EnumDisplaySettingsW(ManagedDeviceName, i, ref dm) != 0; i++)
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

        for (uint i = 0; EnumDisplaySettingsW(ManagedDeviceName, i, ref dm) != 0; i++)
        {
            if (seen.Add(dm.dmDisplayFrequency))
                list.Add(dm.dmDisplayFrequency);
        }
        return list;
    }

    public static bool ChangeResolution(Resolution res)
    {
        var device = ManagedDeviceName;

        // get current refresh rate
        var dm = new DEVMODE();
        dm.dmSize = (ushort)Marshal.SizeOf<DEVMODE>();
        if (EnumDisplaySettingsW(device, ENUM_CURRENT_SETTINGS, ref dm) == 0)
            return false;
        var currentHz = dm.dmDisplayFrequency;

        // try to find mode matching resolution + current refresh rate
        var mode = new DEVMODE();
        mode.dmSize = (ushort)Marshal.SizeOf<DEVMODE>();
        for (uint i = 0; EnumDisplaySettingsW(device, i, ref mode) != 0; i++)
        {
            if (mode.dmPelsWidth == res.Width && mode.dmPelsHeight == res.Height &&
                mode.dmDisplayFrequency == currentHz)
            {
                return ChangeDisplaySettingsExW(device, ref mode, IntPtr.Zero, CDS_UPDATEREGISTRY, IntPtr.Zero) == DISP_CHANGE_SUCCESSFUL;
            }
        }

        // fallback: resolution only
        mode.dmSize = (ushort)Marshal.SizeOf<DEVMODE>();
        for (uint i = 0; EnumDisplaySettingsW(device, i, ref mode) != 0; i++)
        {
            if (mode.dmPelsWidth == res.Width && mode.dmPelsHeight == res.Height)
                return ChangeDisplaySettingsExW(device, ref mode, IntPtr.Zero, CDS_UPDATEREGISTRY, IntPtr.Zero) == DISP_CHANGE_SUCCESSFUL;
        }

        return false;
    }

    public static bool ChangeRefreshRate(uint hz)
    {
        var device = ManagedDeviceName;
        var dm = new DEVMODE();
        dm.dmSize = (ushort)Marshal.SizeOf<DEVMODE>();
        if (EnumDisplaySettingsW(device, ENUM_CURRENT_SETTINGS, ref dm) == 0)
            return false;

        dm.dmDisplayFrequency = hz;
        dm.dmFields = DM_DISPLAYFREQUENCY;
        return ChangeDisplaySettingsExW(device, ref dm, IntPtr.Zero, 0, IntPtr.Zero) == DISP_CHANGE_SUCCESSFUL;
    }

    public static bool? IsHdrEnabled()
    {
        var path = GetManagedPath();
        if (path == null) return null;

        var info = new DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO();
        info.header.type = DISPLAYCONFIG_DEVICE_INFO_GET_ADVANCED_COLOR_INFO;
        info.header.size = (uint)Marshal.SizeOf<DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO>();
        info.header.adapterId = path.Value.targetInfo.adapterId;
        info.header.id = path.Value.targetInfo.id;

        if (DisplayConfigGetDeviceInfo(ref info) != 0)
            return null;

        return (info.value & 0x2) != 0;
    }

    public static bool SetHdr(bool enable)
    {
        var path = GetManagedPath();
        if (path == null) return false;

        var state = new DISPLAYCONFIG_SET_ADVANCED_COLOR_STATE();
        state.header.type = DISPLAYCONFIG_DEVICE_INFO_SET_ADVANCED_COLOR_STATE;
        state.header.size = (uint)Marshal.SizeOf<DISPLAYCONFIG_SET_ADVANCED_COLOR_STATE>();
        state.header.adapterId = path.Value.targetInfo.adapterId;
        state.header.id = path.Value.targetInfo.id;
        state.value = enable ? 1u : 0u;

        return DisplayConfigSetDeviceInfo(ref state) == 0;
    }

    /// <summary>
    /// The active display path whose source is the managed display (or the
    /// primary). Falls back to the first path if the source name can't be read.
    /// </summary>
    private static DISPLAYCONFIG_PATH_INFO? GetManagedPath()
    {
        var paths = GetActivePaths();
        if (paths == null || paths.Length == 0) return null;

        string? device = ManagedDeviceName ?? FindPrimaryAdapter();
        if (device != null)
        {
            foreach (var path in paths)
            {
                if (string.Equals(GetSourceGdiName(path), device, StringComparison.OrdinalIgnoreCase))
                    return path;
            }
        }
        return paths[0];
    }

    /// <summary>Desktop position and size of a display, in physical pixels.</summary>
    public static (int X, int Y, int Width, int Height)? GetDisplayBounds(string deviceName)
    {
        var dm = new DEVMODE();
        dm.dmSize = (ushort)Marshal.SizeOf<DEVMODE>();
        if (EnumDisplaySettingsW(deviceName, ENUM_CURRENT_SETTINGS, ref dm) == 0)
            return null;
        return (dm.dmPositionX, dm.dmPositionY, (int)dm.dmPelsWidth, (int)dm.dmPelsHeight);
    }

    /// <summary>GDI device name of the display a window is (mostly) on.</summary>
    public static string? GetDisplayForWindow(IntPtr hwnd)
    {
        var monitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
        if (monitor == IntPtr.Zero) return null;
        var info = new MONITORINFOEX { cbSize = (uint)Marshal.SizeOf<MONITORINFOEX>() };
        return GetMonitorInfoW(monitor, ref info) ? info.szDevice : null;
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

    // ── Display Topology (VDD Primary Swap) ──

    /// <summary>
    /// Saved display topology state for restoring after VDD session ends.
    /// </summary>
    public class SavedDisplayTopology
    {
        public string OriginalPrimaryDeviceName { get; init; } = "";
        public int OriginalPrimaryX { get; init; }
        public int OriginalPrimaryY { get; init; }
    }

    private static SavedDisplayTopology? _savedTopology;

    /// <summary>
    /// Finds the GDI device name (e.g. \\.\DISPLAY3) for a display whose
    /// adapter DeviceString contains the given substring (case-insensitive).
    /// </summary>
    public static string? FindDisplayByAdapterName(string adapterSubstring)
    {
        var dd = new DISPLAY_DEVICE();
        dd.cb = (uint)Marshal.SizeOf<DISPLAY_DEVICE>();
        for (uint i = 0; EnumDisplayDevicesW(null, i, ref dd, 0); i++)
        {
            if ((dd.StateFlags & DISPLAY_DEVICE_ACTIVE) != 0)
            {
                // Search in DeviceString (adapter description) and DeviceID
                bool match = dd.DeviceString.Contains(adapterSubstring, StringComparison.OrdinalIgnoreCase) ||
                             dd.DeviceID.Contains(adapterSubstring, StringComparison.OrdinalIgnoreCase) ||
                             dd.DeviceName.Contains(adapterSubstring, StringComparison.OrdinalIgnoreCase);

                AppLogger.Info("DisplayManager", $"EnumDisplay[{i}]: Name={dd.DeviceName}, String={dd.DeviceString}, ID={dd.DeviceID}, Active={(dd.StateFlags & DISPLAY_DEVICE_ACTIVE) != 0}, Match={match}");

                if (match)
                    return dd.DeviceName;
            }
            dd.cb = (uint)Marshal.SizeOf<DISPLAY_DEVICE>();
        }
        return null;
    }

    /// <summary>
    /// Gets the GDI device name of the current primary display.
    /// </summary>
    public static string? GetPrimaryDisplayDeviceName()
    {
        return FindPrimaryAdapter();
    }

    /// <summary>
    /// Makes the specified display the primary monitor and moves all other
    /// displays so the new primary is at (0,0). Saves the current topology
    /// for later restoration via <see cref="RestorePrimaryDisplay"/>.
    /// </summary>
    public static bool MakeDisplayPrimary(string targetDeviceName)
    {
        // Save current primary for restoration
        string? currentPrimary = FindPrimaryAdapter();
        if (currentPrimary == null)
            return false;

        if (currentPrimary.Equals(targetDeviceName, StringComparison.OrdinalIgnoreCase))
            return true; // already primary

        var primaryDm = new DEVMODE();
        primaryDm.dmSize = (ushort)Marshal.SizeOf<DEVMODE>();
        EnumDisplaySettingsW(currentPrimary, ENUM_CURRENT_SETTINGS, ref primaryDm);

        _savedTopology = new SavedDisplayTopology
        {
            OriginalPrimaryDeviceName = currentPrimary,
            OriginalPrimaryX = primaryDm.dmPositionX,
            OriginalPrimaryY = primaryDm.dmPositionY
        };

        if (!MakeDisplayPrimaryInternal(targetDeviceName))
        {
            _savedTopology = null;
            return false;
        }

        AppLogger.Info("DisplayManager", $"Made {targetDeviceName} primary (was {currentPrimary})");
        return true;
    }

    /// <summary>
    /// Restores the primary display to the one saved by <see cref="MakeDisplayPrimary"/>.
    /// </summary>
    public static bool RestorePrimaryDisplay()
    {
        if (_savedTopology == null)
            return false;

        string originalPrimary = _savedTopology.OriginalPrimaryDeviceName;
        _savedTopology = null;

        // The original primary should now be at some offset; we need to make it
        // primary again by shifting everything so it's at (0,0).
        bool ok = MakeDisplayPrimaryInternal(originalPrimary);
        AppLogger.Info("DisplayManager", $"Restored {originalPrimary} as primary: {ok}");
        return ok;
    }

    /// <summary>
    /// Makes a display primary by shifting every display so the target sits at
    /// (0,0), batched with CDS_NORESET and applied at once.
    /// </summary>
    private static bool MakeDisplayPrimaryInternal(string targetDeviceName)
    {
        // The modern display configuration API is authoritative; the legacy
        // ChangeDisplaySettingsEx path can report success while Windows' saved
        // layout silently wins.
        if (MakeDisplayPrimaryCcd(targetDeviceName) && IsPrimary(targetDeviceName))
            return true;

        AppLogger.Warn("DisplayManager", $"SetDisplayConfig didn't make {targetDeviceName} primary, trying legacy API");
        MakeDisplayPrimaryLegacy(targetDeviceName);

        if (IsPrimary(targetDeviceName))
            return true;
        AppLogger.Error("DisplayManager", $"Could not make {targetDeviceName} primary (primary is {FindPrimaryAdapter()})");
        return false;
    }

    private static bool IsPrimary(string deviceName) =>
        string.Equals(FindPrimaryAdapter(), deviceName, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Shifts every active source so the target's source sits at (0,0), which
    /// makes it primary, and applies that layout with SetDisplayConfig.
    /// </summary>
    private static bool MakeDisplayPrimaryCcd(string targetDeviceName)
    {
        if (GetDisplayConfigBufferSizes(QDC_ONLY_ACTIVE_PATHS, out var pathCount, out var modeCount) != 0)
            return false;
        var paths = new DISPLAYCONFIG_PATH_INFO[pathCount];
        var modes = new DISPLAYCONFIG_MODE_INFO[modeCount];
        if (QueryDisplayConfig(QDC_ONLY_ACTIVE_PATHS, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero) != 0)
            return false;

        uint targetModeIdx = uint.MaxValue;
        for (int i = 0; i < pathCount; i++)
        {
            if (string.Equals(GetSourceGdiName(paths[i]), targetDeviceName, StringComparison.OrdinalIgnoreCase))
            {
                targetModeIdx = paths[i].sourceInfo.modeInfoIdx;
                break;
            }
        }
        if (targetModeIdx >= modeCount || modes[targetModeIdx].infoType != DISPLAYCONFIG_MODE_INFO_TYPE_SOURCE)
        {
            AppLogger.Warn("DisplayManager", $"No active source mode for {targetDeviceName}");
            return false;
        }

        int offsetX = modes[targetModeIdx].PositionX;
        int offsetY = modes[targetModeIdx].PositionY;
        for (int i = 0; i < modeCount; i++)
        {
            if (modes[i].infoType != DISPLAYCONFIG_MODE_INFO_TYPE_SOURCE)
                continue;
            modes[i].PositionX -= offsetX;
            modes[i].PositionY -= offsetY;
        }

        int result = SetDisplayConfig(pathCount, paths, modeCount, modes,
            SDC_APPLY | SDC_USE_SUPPLIED_DISPLAY_CONFIG | SDC_SAVE_TO_DATABASE | SDC_ALLOW_CHANGES);
        if (result != 0)
            AppLogger.Warn("DisplayManager", $"SetDisplayConfig (primary {targetDeviceName}) failed: {result}");
        return result == 0;
    }

    private static string? GetSourceGdiName(DISPLAYCONFIG_PATH_INFO path)
    {
        var source = new DISPLAYCONFIG_SOURCE_DEVICE_NAME();
        source.header.type = DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME;
        source.header.size = (uint)Marshal.SizeOf<DISPLAYCONFIG_SOURCE_DEVICE_NAME>();
        source.header.adapterId = path.sourceInfo.adapterId;
        source.header.id = path.sourceInfo.id;
        return DisplayConfigGetDeviceInfo(ref source) == 0 ? source.viewGdiDeviceName : null;
    }

    /// <summary>
    /// Legacy fallback: shift every display with ChangeDisplaySettingsEx,
    /// batched with CDS_NORESET and applied at once.
    /// </summary>
    private static void MakeDisplayPrimaryLegacy(string targetDeviceName)
    {
        var targetDm = new DEVMODE();
        targetDm.dmSize = (ushort)Marshal.SizeOf<DEVMODE>();
        if (EnumDisplaySettingsW(targetDeviceName, ENUM_CURRENT_SETTINGS, ref targetDm) == 0)
            return;

        int offsetX = targetDm.dmPositionX;
        int offsetY = targetDm.dmPositionY;

        var dd = new DISPLAY_DEVICE();
        dd.cb = (uint)Marshal.SizeOf<DISPLAY_DEVICE>();
        for (uint i = 0; EnumDisplayDevicesW(null, i, ref dd, 0); i++)
        {
            if ((dd.StateFlags & DISPLAY_DEVICE_ACTIVE) == 0)
            {
                dd.cb = (uint)Marshal.SizeOf<DISPLAY_DEVICE>();
                continue;
            }

            var dm = new DEVMODE();
            dm.dmSize = (ushort)Marshal.SizeOf<DEVMODE>();
            if (EnumDisplaySettingsW(dd.DeviceName, ENUM_CURRENT_SETTINGS, ref dm) == 0)
            {
                dd.cb = (uint)Marshal.SizeOf<DISPLAY_DEVICE>();
                continue;
            }

            dm.dmPositionX -= offsetX;
            dm.dmPositionY -= offsetY;
            dm.dmFields = DM_POSITION;

            uint flags = CDS_UPDATEREGISTRY | CDS_NORESET;
            if (dd.DeviceName.Equals(targetDeviceName, StringComparison.OrdinalIgnoreCase))
                flags |= CDS_SET_PRIMARY;

            ChangeDisplaySettingsExW(dd.DeviceName, ref dm, IntPtr.Zero, flags, IntPtr.Zero);
            dd.cb = (uint)Marshal.SizeOf<DISPLAY_DEVICE>();
        }

        int result = ChangeDisplaySettingsExW(null, IntPtr.Zero, IntPtr.Zero, 0, IntPtr.Zero);
        if (result != DISP_CHANGE_SUCCESSFUL)
            AppLogger.Warn("DisplayManager", $"Applying primary display {targetDeviceName} failed: {result}");
    }

    /// <summary>
    /// GDI device names of all active displays. Take this snapshot BEFORE
    /// requesting a virtual display, then pass it to <see cref="WaitForNewDisplayAsync"/>.
    /// </summary>
    /// <summary>
    /// Switches Windows to "Extend" (like Win+P → Extend). Needed when Windows
    /// mirrors a newly connected virtual monitor onto an existing display
    /// instead of giving it its own desktop. Once the virtual monitor is
    /// removed, Windows restores its saved layout for the remaining displays.
    /// </summary>
    public static bool ExtendDesktop()
    {
        int result = SetDisplayConfig(0, null, 0, null, SDC_APPLY | SDC_TOPOLOGY_EXTEND);
        AppLogger.Info("DisplayManager", $"Switching to extended desktop: {(result == 0 ? "ok" : $"error {result}")}");
        return result == 0;
    }

    public static HashSet<string> GetActiveDisplayNames()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var dd = new DISPLAY_DEVICE();
        dd.cb = (uint)Marshal.SizeOf<DISPLAY_DEVICE>();
        for (uint i = 0; EnumDisplayDevicesW(null, i, ref dd, 0); i++)
        {
            if ((dd.StateFlags & DISPLAY_DEVICE_ACTIVE) != 0)
                names.Add(dd.DeviceName);
            dd.cb = (uint)Marshal.SizeOf<DISPLAY_DEVICE>();
        }
        return names;
    }

    /// <summary>
    /// Waits for a display to appear that wasn't in <paramref name="before"/>.
    /// IddCx virtual displays appear as new DISPLAY entries (e.g. \.\DISPLAY2).
    /// Returns the GDI device name of the new display, or null on timeout.
    /// </summary>
    public static async Task<string?> WaitForNewDisplayAsync(HashSet<string> before, TimeSpan timeout,
        CancellationToken ct = default)
    {
        AppLogger.Info("DisplayManager", $"WaitForDisplay: {before.Count} active displays before: {string.Join(", ", before)}");

        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            await Task.Delay(250, ct).ConfigureAwait(false);

            foreach (var name in GetActiveDisplayNames())
            {
                if (!before.Contains(name))
                {
                    AppLogger.Info("DisplayManager", $"WaitForDisplay: new display found: {name}");
                    return name;
                }
            }
        }
        return null;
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
        string? primaryAdapter = ManagedDeviceName ?? FindPrimaryAdapter();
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
        string? primaryAdapter = ManagedDeviceName ?? FindPrimaryAdapter();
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
