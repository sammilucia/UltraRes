using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace UltraRes.Services;

/// <summary>
/// A launched game and every process it spawns. The game is started
/// suspended and placed in a job object before it runs, so stub launchers
/// that start the real game and exit are still tracked: the game counts as
/// running until the whole tree has exited.
/// </summary>
public sealed class GameProcess : IDisposable
{
    #region P/Invoke

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public int cb;
        public string? lpReserved, lpDesktop, lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess, hThread;
        public int dwProcessId, dwThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_ACCOUNTING_INFORMATION
    {
        public long TotalUserTime, TotalKernelTime, ThisPeriodTotalUserTime, ThisPeriodTotalKernelTime;
        public uint TotalPageFaultCount, TotalProcesses, ActiveProcesses, TotalTerminatedProcesses;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessW(string? lpApplicationName, StringBuilder lpCommandLine,
        IntPtr lpProcessAttributes, IntPtr lpThreadAttributes, bool bInheritHandles, uint dwCreationFlags,
        IntPtr lpEnvironment, string? lpCurrentDirectory, ref STARTUPINFO lpStartupInfo,
        out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateJobObjectW(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool QueryInformationJobObject(IntPtr hJob, int infoClass, IntPtr info,
        int infoLength, IntPtr returnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(IntPtr hThread);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(IntPtr hProcess, out uint exitCode);

    [DllImport("kernel32.dll")]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    private const uint CREATE_SUSPENDED = 0x00000004;
    private const int JobObjectBasicAccountingInformation = 1;
    private const int JobObjectBasicProcessIdList = 3;
    private const uint WAIT_OBJECT_0 = 0;
    private const int MaxListedProcesses = 256;

    #endregion

    private IntPtr _job;
    private IntPtr _process;
    private readonly Process? _shellProcess; // fallback when CreateProcess can't run the command

    public int ProcessId { get; }

    private GameProcess(IntPtr job, IntPtr process, int pid)
    {
        _job = job;
        _process = process;
        ProcessId = pid;
    }

    private GameProcess(Process shellProcess)
    {
        _shellProcess = shellProcess;
        ProcessId = shellProcess.Id;
    }

    /// <summary>
    /// Starts the game. The working directory and environment are inherited
    /// (Steam sets both up for the game).
    /// </summary>
    public static GameProcess Start(IReadOnlyList<string> command)
    {
        var commandLine = new StringBuilder(string.Join(" ", command.Select(QuoteArgument)));
        var si = new STARTUPINFO { cb = Marshal.SizeOf<STARTUPINFO>() };

        if (!CreateProcessW(null, commandLine, IntPtr.Zero, IntPtr.Zero, false, CREATE_SUSPENDED,
                IntPtr.Zero, null, ref si, out var pi))
        {
            // Not a directly runnable exe (a .bat, a shortcut, a URL...) — let the shell handle it
            int error = Marshal.GetLastWin32Error();
            AppLogger.Warn("Launcher", $"CreateProcess failed ({new Win32Exception(error).Message}), using shell execute");
            var psi = new ProcessStartInfo(command[0]) { UseShellExecute = true };
            foreach (var arg in command.Skip(1))
                psi.ArgumentList.Add(arg);
            var shellProcess = Process.Start(psi)
                ?? throw new InvalidOperationException($"Could not start '{command[0]}'");
            return new GameProcess(shellProcess);
        }

        IntPtr job = CreateJobObjectW(IntPtr.Zero, null);
        if (job == IntPtr.Zero || !AssignProcessToJobObject(job, pi.hProcess))
        {
            // Only possible on pre-Windows 8 nested jobs; track the root process alone
            AppLogger.Warn("Launcher", $"Could not place game in a job object (error {Marshal.GetLastWin32Error()}); only the root process is tracked");
            if (job != IntPtr.Zero) CloseHandle(job);
            job = IntPtr.Zero;
        }

        ResumeThread(pi.hThread);
        CloseHandle(pi.hThread);

        AppLogger.Info("Launcher", $"Started game pid {pi.dwProcessId}: {commandLine}");
        return new GameProcess(job, pi.hProcess, pi.dwProcessId);
    }

    /// <summary>Ids of all live processes in the game's tree.</summary>
    public HashSet<uint> GetProcessIds()
    {
        var ids = new HashSet<uint>();
        if (_job == IntPtr.Zero)
        {
            ids.Add((uint)ProcessId);
            return ids;
        }

        int size = 8 + IntPtr.Size * MaxListedProcesses;
        IntPtr buffer = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.WriteInt32(buffer, 0, MaxListedProcesses);
            if (QueryInformationJobObject(_job, JobObjectBasicProcessIdList, buffer, size, IntPtr.Zero))
            {
                int count = Marshal.ReadInt32(buffer, 4);
                for (int i = 0; i < count; i++)
                    ids.Add((uint)Marshal.ReadIntPtr(buffer, 8 + i * IntPtr.Size));
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
        return ids;
    }

    /// <summary>
    /// Completes when every process in the game's tree has exited, with the
    /// root process's exit code.
    /// </summary>
    public async Task<int> WaitForExitAsync(CancellationToken ct = default)
    {
        if (_shellProcess != null)
        {
            await _shellProcess.WaitForExitAsync(ct).ConfigureAwait(false);
            return _shellProcess.ExitCode;
        }

        while (!ct.IsCancellationRequested)
        {
            if (_job != IntPtr.Zero ? ActiveProcessCount() == 0 : WaitForSingleObject(_process, 0) == WAIT_OBJECT_0)
                break;
            await Task.Delay(500, ct).ConfigureAwait(false);
        }

        GetExitCodeProcess(_process, out uint exitCode);
        return unchecked((int)exitCode);
    }

    private uint ActiveProcessCount()
    {
        int size = Marshal.SizeOf<JOBOBJECT_BASIC_ACCOUNTING_INFORMATION>();
        IntPtr buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (!QueryInformationJobObject(_job, JobObjectBasicAccountingInformation, buffer, size, IntPtr.Zero))
                return 0;
            return Marshal.PtrToStructure<JOBOBJECT_BASIC_ACCOUNTING_INFORMATION>(buffer).ActiveProcesses;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    /// <summary>
    /// Quotes one argument per the CommandLineToArgvW / MSVC CRT rules, so the
    /// game sees exactly the arguments we were given.
    /// </summary>
    public static string QuoteArgument(string arg)
    {
        if (arg.Length > 0 && arg.IndexOfAny(new[] { ' ', '\t', '\n', '\v', '"' }) < 0)
            return arg;

        var sb = new StringBuilder("\"");
        int backslashes = 0;
        foreach (char c in arg)
        {
            if (c == '\\')
            {
                backslashes++;
                continue;
            }
            if (c == '"')
                sb.Append('\\', backslashes * 2 + 1);
            else
                sb.Append('\\', backslashes);
            backslashes = 0;
            sb.Append(c);
        }
        sb.Append('\\', backslashes * 2);
        sb.Append('"');
        return sb.ToString();
    }

    public void Dispose()
    {
        _shellProcess?.Dispose();
        if (_process != IntPtr.Zero) { CloseHandle(_process); _process = IntPtr.Zero; }
        if (_job != IntPtr.Zero) { CloseHandle(_job); _job = IntPtr.Zero; }
    }
}
