using System;
using System.Collections.Generic;
using System.Diagnostics;
using Microsoft.Win32;

namespace UltraRes.Services;

/// <summary>
/// Handle returned when a virtual monitor is created.
/// </summary>
public record VirtualMonitorHandle(uint MonitorId);

/// <summary>
/// Manages virtual display monitors via registry communication with the IddCx driver.
/// The driver polls HKLM\SOFTWARE\UltraRes\VirtualDisplay for monitor requests.
///
/// Each Monitor_N request has a matching Owner_N (DWORD pid) so that requests
/// left behind by a crashed UltraRes process can be told apart from ones
/// belonging to a running instance (the tray app and a game launcher may
/// both hold monitors).
/// </summary>
public class VirtualDisplayManager : IDisposable
{
    private const string RegistryKey = @"SOFTWARE\UltraRes\VirtualDisplay";

    // Must match MAX_VIRTUAL_MONITORS in the driver (ids double as connector indices)
    private const uint MaxMonitors = 4;

    private readonly List<VirtualMonitorHandle> _activeMonitors = new();
    private readonly object _lock = new();
    private bool _disposed;

    public VirtualDisplayManager()
    {
        RemoveStaleMonitors();
    }

    /// <summary>
    /// Checks whether the driver is installed by looking for the registry key
    /// (created by the driver on init) and the device in PnP.
    /// </summary>
    public bool IsDriverInstalled
    {
        get
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(RegistryKey);
                return key != null;
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>
    /// Creates a virtual monitor by writing a registry value that the driver will pick up.
    /// Format: Monitor_N = "WIDTHxHEIGHTxREFRESH" (the preferred mode), plus
    /// optionally Modes_N = "WxH;WxH;..." for extra resolutions games can choose.
    /// </summary>
    public VirtualMonitorHandle? CreateMonitor(uint width, uint height, uint refreshRate = 60,
        IEnumerable<(uint Width, uint Height)>? extraModes = null)
    {
        AppLogger.Info("VDD", $"CreateMonitor: {width}x{height}@{refreshRate}Hz");

        try
        {
            using var key = Registry.LocalMachine.CreateSubKey(RegistryKey, writable: true);
            if (key == null)
            {
                AppLogger.Error("VDD", "Failed to open or create registry key");
                return null;
            }

            lock (_lock)
            {
                // Lowest id not requested by anyone (this or another UltraRes process)
                uint? id = null;
                for (uint i = 0; i < MaxMonitors; i++)
                {
                    if (key.GetValue($"Monitor_{i}") == null)
                    {
                        id = i;
                        break;
                    }
                }
                if (id == null)
                {
                    AppLogger.Error("VDD", $"All {MaxMonitors} virtual monitor slots are in use");
                    return null;
                }

                // Owner first, so a concurrent stale sweep never sees an ownerless request.
                // Modes before Monitor: the driver reads them when it sees Monitor_N.
                key.SetValue($"Owner_{id}", Environment.ProcessId, RegistryValueKind.DWord);
                if (extraModes != null)
                    key.SetValue($"Modes_{id}", string.Join(";", extraModes.Select(m => $"{m.Width}x{m.Height}")), RegistryValueKind.String);
                else
                    key.DeleteValue($"Modes_{id}", throwOnMissingValue: false);
                key.SetValue($"Monitor_{id}", $"{width}x{height}x{refreshRate}", RegistryValueKind.String);
                AppLogger.Info("VDD", $"Wrote registry: Monitor_{id} = {width}x{height}x{refreshRate}");

                var handle = new VirtualMonitorHandle(id.Value);
                _activeMonitors.Add(handle);
                return handle;
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("VDD", $"CreateMonitor failed: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Destroys a virtual monitor by deleting its registry value.
    /// The driver will detect the removal and depart the monitor.
    /// </summary>
    public bool DestroyMonitor(VirtualMonitorHandle handle)
    {
        AppLogger.Info("VDD", $"DestroyMonitor: id={handle.MonitorId}");

        lock (_lock)
        {
            _activeMonitors.Remove(handle);
        }

        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(RegistryKey, writable: true);
            if (key == null)
            {
                AppLogger.Warn("VDD", "Registry key not found during destroy");
                return false;
            }

            key.DeleteValue($"Monitor_{handle.MonitorId}", throwOnMissingValue: false);
            key.DeleteValue($"Owner_{handle.MonitorId}", throwOnMissingValue: false);
            key.DeleteValue($"Modes_{handle.MonitorId}", throwOnMissingValue: false);
            AppLogger.Info("VDD", $"Deleted registry value: Monitor_{handle.MonitorId}");
            return true;
        }
        catch (Exception ex)
        {
            AppLogger.Error("VDD", $"DestroyMonitor failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Removes monitor requests whose owning process is gone (UltraRes crashed
    /// or was killed mid-session), so the virtual display doesn't linger as an
    /// invisible primary monitor.
    /// </summary>
    private static void RemoveStaleMonitors()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(RegistryKey, writable: true);
            if (key == null)
                return;

            for (uint i = 0; i < MaxMonitors; i++)
            {
                if (key.GetValue($"Monitor_{i}") == null)
                    continue;

                if (key.GetValue($"Owner_{i}") is int ownerPid && IsUltraResProcess(ownerPid))
                    continue;

                AppLogger.Warn("VDD", $"Removing stale virtual monitor request Monitor_{i}");
                key.DeleteValue($"Monitor_{i}", throwOnMissingValue: false);
                key.DeleteValue($"Owner_{i}", throwOnMissingValue: false);
                key.DeleteValue($"Modes_{i}", throwOnMissingValue: false);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("VDD", $"Stale monitor cleanup failed: {ex.Message}");
        }
    }

    private static bool IsUltraResProcess(int pid)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            return !proc.HasExited &&
                   proc.ProcessName.Equals(Process.GetCurrentProcess().ProcessName, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        VirtualMonitorHandle[] monitors;
        lock (_lock)
        {
            monitors = _activeMonitors.ToArray();
        }
        foreach (var monitor in monitors)
        {
            DestroyMonitor(monitor);
        }

        GC.SuppressFinalize(this);
    }
}
