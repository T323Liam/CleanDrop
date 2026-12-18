using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace CleanDrop.Services;

/// <summary>
/// Runs an uninstaller process inside an isolated hidden Win32 Desktop and a Job Object.
/// Any unexpected GUI window or child-process popup (e.g. self-copying temp uninstallers)
/// is physically trapped off-screen and automatically terminated on timeout or job close.
/// </summary>
public static class HiddenDesktopRunner
{
    public sealed record RunResult(bool CompletedCleanly, int ExitCode, bool TimedOut, string? Error);

    public static async Task<RunResult> RunIsolatedAsync(
        string fileName,
        string arguments,
        TimeSpan timeout,
        CancellationToken ct)
    {
        return await Task.Run(() => RunIsolatedCore(fileName, arguments, timeout, ct), ct);
    }

    private static RunResult RunIsolatedCore(string fileName, string arguments, TimeSpan timeout, CancellationToken ct)
    {
        var desktopName = $"CleanDropHidden_{Guid.NewGuid():N}";
        IntPtr hDesktop = IntPtr.Zero;
        IntPtr hJob = IntPtr.Zero;
        PROCESS_INFORMATION pi = default;
        bool assignedToJob = false;

        try
        {
            hDesktop = CreateDesktopW(
                desktopName,
                null,
                IntPtr.Zero,
                0,
                DESKTOP_ALL_ACCESS,
                IntPtr.Zero);

            hJob = CreateJobObjectW(IntPtr.Zero, null);
            if (hJob != IntPtr.Zero)
            {
                var limitInfo = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
                limitInfo.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
                int size = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
                IntPtr ptr = Marshal.AllocHGlobal(size);
                try
                {
                    Marshal.StructureToPtr(limitInfo, ptr, false);
                    SetInformationJobObject(hJob, JobObjectExtendedLimitInformation, ptr, (uint)size);
                }
                finally
                {
                    Marshal.FreeHGlobal(ptr);
                }
            }

            var si = new STARTUPINFO
            {
                cb = Marshal.SizeOf<STARTUPINFO>(),
                lpDesktop = hDesktop != IntPtr.Zero ? desktopName : null,
                dwFlags = STARTF_USESHOWWINDOW,
                wShowWindow = SW_HIDE
            };

            var cmdLine = new StringBuilder(string.IsNullOrWhiteSpace(arguments)
                ? $"\"{fileName}\""
                : $"\"{fileName}\" {arguments}");

            bool created = CreateProcessW(
                null,
                cmdLine,
                IntPtr.Zero,
                IntPtr.Zero,
                false,
                CREATE_SUSPENDED | CREATE_NO_WINDOW | CREATE_NEW_PROCESS_GROUP,
                IntPtr.Zero,
                null,
                ref si,
                out pi);

            if (!created)
            {
                int err = Marshal.GetLastWin32Error();
                return new RunResult(false, err, false, new Win32Exception(err).Message);
            }

            if (hJob != IntPtr.Zero)
            {
                assignedToJob = AssignProcessToJobObject(hJob, pi.hProcess);
            }

            ResumeThread(pi.hThread);

            var sw = Stopwatch.StartNew();
            bool primaryExited = false;
            int exitCode = 0;

            while (true)
            {
                if (ct.IsCancellationRequested)
                {
                    TerminateJobIfValid(hJob, pi.hProcess, assignedToJob);
                    return new RunResult(false, -1, false, "操作已取消");
                }

                if (!primaryExited)
                {
                    uint waitRes = WaitForSingleObject(pi.hProcess, 150);
                    if (waitRes == WAIT_OBJECT_0)
                    {
                        primaryExited = true;
                        GetExitCodeProcess(pi.hProcess, out uint code);
                        exitCode = unchecked((int)code);
                    }
                }
                else
                {
                    Thread.Sleep(200);
                }

                // Wait until the entire process tree (including self-copied %TEMP% child uninstallers) exits
                if (primaryExited)
                {
                    int activeCount = assignedToJob ? GetActiveJobProcessCount(hJob) : 0;
                    if (activeCount <= 0)
                    {
                        return new RunResult(true, exitCode, false, null);
                    }
                }

                if (sw.Elapsed >= timeout)
                {
                    TerminateJobIfValid(hJob, pi.hProcess, assignedToJob);
                    return new RunResult(false, -2, true, "静默卸载超时（可能卡在隐藏确认框）");
                }
            }
        }
        catch (Exception ex)
        {
            TerminateJobIfValid(hJob, pi.hProcess, assignedToJob);
            return new RunResult(false, -1, false, ex.Message);
        }
        finally
        {
            if (pi.hThread != IntPtr.Zero) CloseHandle(pi.hThread);
            if (pi.hProcess != IntPtr.Zero) CloseHandle(pi.hProcess);
            if (hJob != IntPtr.Zero) CloseHandle(hJob); // KILL_ON_JOB_CLOSE cleans up any stray child
            if (hDesktop != IntPtr.Zero) CloseDesktop(hDesktop);
        }
    }

    private static void TerminateJobIfValid(IntPtr hJob, IntPtr hProcess, bool assignedToJob)
    {
        bool terminated = false;
        if (assignedToJob && hJob != IntPtr.Zero)
        {
            terminated = TerminateJobObject(hJob, 1);
        }

        if (!terminated && hProcess != IntPtr.Zero)
        {
            TerminateProcess(hProcess, 1);
        }
    }

    private static int GetActiveJobProcessCount(IntPtr hJob)
    {
        if (hJob == IntPtr.Zero) return 0;

        int bufferSize = Marshal.SizeOf<JOBOBJECT_BASIC_PROCESS_ID_LIST>() + IntPtr.Size * 32;
        IntPtr buffer = Marshal.AllocHGlobal(bufferSize);
        try
        {
            if (QueryInformationJobObject(hJob, JobObjectBasicProcessIdList, buffer, (uint)bufferSize, out _))
            {
                var list = Marshal.PtrToStructure<JOBOBJECT_BASIC_PROCESS_ID_LIST>(buffer);
                return (int)list.NumberOfProcessIdsInList;
            }
            // ERROR_MORE_DATA (234) means there are more active processes than fit in our buffer
            return Marshal.GetLastWin32Error() == 234 ? 1 : 0;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    #region Win32 Interop

    private const uint DESKTOP_ALL_ACCESS = 0x000F01FF;
    private const uint CREATE_SUSPENDED = 0x00000004;
    private const uint CREATE_NEW_PROCESS_GROUP = 0x00000200;
    private const uint CREATE_NO_WINDOW = 0x08000000;
    private const int STARTF_USESHOWWINDOW = 0x00000001;
    private const short SW_HIDE = 0;
    private const uint WAIT_OBJECT_0 = 0x00000000;
    private const int JobObjectBasicProcessIdList = 3;
    private const int JobObjectExtendedLimitInformation = 9;
    private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x00002000;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public int dwX;
        public int dwY;
        public int dwXSize;
        public int dwYSize;
        public int dwXCountChars;
        public int dwYCountChars;
        public int dwFillAttribute;
        public int dwFlags;
        public short wShowWindow;
        public short cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput;
        public IntPtr hStdOutput;
        public IntPtr hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public uint dwProcessId;
        public uint dwThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_PROCESS_ID_LIST
    {
        public uint NumberOfAssignedProcesses;
        public uint NumberOfProcessIdsInList;
        public UIntPtr ProcessIdList;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateDesktopW(
        string lpszDesktop,
        string? lpszDevice,
        IntPtr pDevmode,
        uint dwFlags,
        uint dwDesiredAccess,
        IntPtr lpsa);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseDesktop(IntPtr hDesktop);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObjectW(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(
        IntPtr hJob,
        int infoType,
        IntPtr lpJobObjectInfo,
        uint cbJobObjectInfoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool QueryInformationJobObject(
        IntPtr hJob,
        int infoType,
        IntPtr lpJobObjectInfo,
        uint cbJobObjectInfoLength,
        out uint lpReturnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateJobObject(IntPtr hJob, uint uExitCode);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessW(
        string? lpApplicationName,
        StringBuilder lpCommandLine,
        IntPtr lpProcessAttributes,
        IntPtr lpThreadAttributes,
        bool bInheritHandles,
        uint dwCreationFlags,
        IntPtr lpEnvironment,
        string? lpCurrentDirectory,
        ref STARTUPINFO lpStartupInfo,
        out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(IntPtr hThread);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(IntPtr hProcess, out uint lpExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateProcess(IntPtr hProcess, uint uExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    #endregion
}
