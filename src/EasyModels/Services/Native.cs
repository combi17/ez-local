using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;

namespace EasyModels.Services;

/// <summary>Windows calls the runner needs: a kill-on-close job, Ctrl+C to a console child, and port owners.</summary>
public static class Native
{
    // ---------------------------------------------------------------- Job Object

    static IntPtr _appJob;

    /// <summary>
    /// Puts this app in a job that kills every process in it when the app's handle closes, including when the app
    /// crashes or is killed from Task Manager (PLAN 5.2). Children started afterwards join the job automatically.
    /// Returns false if Windows refused; the caller then assigns each engine to a job of its own.
    /// </summary>
    public static bool PutAppInKillOnCloseJob()
    {
        if (_appJob != IntPtr.Zero) return true;
        var job = CreateKillOnCloseJob();
        if (job == IntPtr.Zero) return false;
        if (!AssignProcessToJobObject(job, Process.GetCurrentProcess().Handle))
        {
            CloseHandle(job);
            return false;
        }
        _appJob = job; // never closed: it lives as long as the app
        return true;
    }

    public static bool AppInJob => _appJob != IntPtr.Zero;

    /// <summary>A job of its own for one engine process (used only if the app job could not be made).</summary>
    public static IntPtr AssignToNewJob(Process p)
    {
        var job = CreateKillOnCloseJob();
        if (job != IntPtr.Zero && !AssignProcessToJobObject(job, p.Handle))
        {
            CloseHandle(job);
            return IntPtr.Zero;
        }
        return job;
    }

    public static void CloseJob(IntPtr job)
    {
        if (job != IntPtr.Zero) CloseHandle(job);
    }

    static IntPtr CreateKillOnCloseJob()
    {
        var job = CreateJobObject(IntPtr.Zero, null);
        if (job == IntPtr.Zero) return IntPtr.Zero;
        var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
        info.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
        var size = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
        var ptr = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(info, ptr, false);
            if (!SetInformationJobObject(job, JobObjectExtendedLimitInformation, ptr, (uint)size))
            {
                CloseHandle(job);
                return IntPtr.Zero;
            }
        }
        finally { Marshal.FreeHGlobal(ptr); }
        return job;
    }

    // ---------------------------------------------------------------- Ctrl+C

    static readonly object CtrlLock = new();

    /// <summary>
    /// Sends Ctrl+C to a console process started with CreateNoWindow, the way pressing Ctrl+C in a terminal does,
    /// so llama-server can shut down cleanly. Returns false if it could not be delivered.
    /// </summary>
    public static bool SendCtrlC(int pid)
    {
        lock (CtrlLock)
        {
            FreeConsole();
            if (!AttachConsole((uint)pid)) return false;
            try
            {
                SetConsoleCtrlHandler(IntPtr.Zero, true); // do not stop ourselves
                return GenerateConsoleCtrlEvent(CTRL_C_EVENT, 0);
            }
            finally
            {
                // Give the event time to arrive before detaching, then listen to Ctrl+C again.
                Thread.Sleep(100);
                FreeConsole();
                SetConsoleCtrlHandler(IntPtr.Zero, false);
            }
        }
    }

    /// <summary>
    /// A child inherits "ignore Ctrl+C" from its parent (test runners and some launchers start with it set), and a
    /// child that ignores Ctrl+C cannot be stopped cleanly. Clearing it here before each start fixes that.
    /// </summary>
    public static void LetChildrenReceiveCtrlC()
    {
        lock (CtrlLock) SetConsoleCtrlHandler(IntPtr.Zero, false);
    }

    // ---------------------------------------------------------------- port owners

    /// <summary>The process id listening on a TCP port (IPv4 or IPv6), or null.</summary>
    public static int? ListenerPid(int port)
    {
        return Find(AF_INET) ?? Find(AF_INET6);

        int? Find(int family)
        {
            int size = 0;
            GetExtendedTcpTable(IntPtr.Zero, ref size, false, family, TCP_TABLE_OWNER_PID_LISTENER, 0);
            var buf = Marshal.AllocHGlobal(size);
            try
            {
                if (GetExtendedTcpTable(buf, ref size, false, family, TCP_TABLE_OWNER_PID_LISTENER, 0) != 0) return null;
                var count = Marshal.ReadInt32(buf);
                var rowSize = family == AF_INET ? 24 : 56;   // MIB_TCPROW_OWNER_PID / MIB_TCP6ROW_OWNER_PID
                var portOffset = family == AF_INET ? 8 : 20;
                var pidOffset = family == AF_INET ? 20 : 52;
                for (int i = 0; i < count; i++)
                {
                    var row = buf + 4 + i * rowSize;
                    var raw = Marshal.ReadInt32(row + portOffset);
                    var p = (ushort)IPAddress.NetworkToHostOrder((short)(raw & 0xFFFF));
                    if (p == port) return Marshal.ReadInt32(row + pidOffset);
                }
                return null;
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
    }

    // ---------------------------------------------------------------- declarations

    const int JobObjectExtendedLimitInformation = 9;
    const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000;
    const uint CTRL_C_EVENT = 0;
    const int AF_INET = 2, AF_INET6 = 23, TCP_TABLE_OWNER_PID_LISTENER = 3;

    [StructLayout(LayoutKind.Sequential)]
    struct JOBOBJECT_BASIC_LIMIT_INFORMATION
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
    struct IO_COUNTERS
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
        public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr CreateJobObject(IntPtr attrs, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint length);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CloseHandle(IntPtr h);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool AttachConsole(uint pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool FreeConsole();

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetConsoleCtrlHandler(IntPtr handler, bool add);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GenerateConsoleCtrlEvent(uint ev, uint groupId);

    [DllImport("iphlpapi.dll", SetLastError = true)]
    static extern uint GetExtendedTcpTable(IntPtr table, ref int size, bool order, int family, int tableClass, uint reserved);

    public static string LastError => new Win32Exception(Marshal.GetLastWin32Error()).Message;
}
