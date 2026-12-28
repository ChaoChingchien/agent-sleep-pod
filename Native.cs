using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace AgentSleepPod
{
    public sealed class ProcInfo
    {
        public int Pid;
        public int Ppid;
        public string Name;
        public double Cpu;
        public long Ws; // working set bytes
        public long IoBytes; // cumulative I/O bytes (read + write + other transfers)
        public long Start; // UTC ticks of process start, 0 if unknown
        public IntPtr MainHwnd;
        public string Title = "";
        public bool VisibleWin;
        public bool Minimized;
    }

    public static class Native
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct JOBOBJECT_BASIC_LIMIT_INFORMATION        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize;
            public UIntPtr MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public IntPtr Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }
        [StructLayout(LayoutKind.Sequential)]
        public struct IO_COUNTERS { public ulong a, b, c, d, e, f; }
        [StructLayout(LayoutKind.Sequential)]
        public struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
            public IO_COUNTERS IoInfo;
            public UIntPtr ProcessMemoryLimit;
            public UIntPtr JobMemoryLimit;
            public UIntPtr PeakProcessMemoryUsed;
            public UIntPtr PeakJobMemoryUsed;
        }
        [StructLayout(LayoutKind.Sequential)]
        public struct JOBOBJECT_CPU_RATE_CONTROL_INFORMATION
        {
            public uint ControlFlags;
            public uint CpuRate;
        }
        [StructLayout(LayoutKind.Sequential)]
        public struct PROCESS_POWER_THROTTLING_STATE
        {
            public uint Version;
            public uint ControlMask;
            public uint StateMask;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr CreateJobObject(IntPtr a, string n);
        [DllImport("kernel32.dll")] public static extern bool SetInformationJobObject(IntPtr j, int cls, IntPtr info, uint len);
        [DllImport("kernel32.dll")] public static extern bool AssignProcessToJobObject(IntPtr j, IntPtr p);
        [DllImport("kernel32.dll")] public static extern IntPtr OpenProcess(uint a, bool i, int pid);
        [DllImport("kernel32.dll")] public static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll")] public static extern bool SetPriorityClass(IntPtr h, uint prio);
        [DllImport("kernel32.dll")] public static extern uint GetPriorityClass(IntPtr h);
        [DllImport("psapi.dll")] public static extern bool EmptyWorkingSet(IntPtr h);
        [DllImport("ntdll.dll")] public static extern int NtSuspendProcess(IntPtr h);
        [DllImport("ntdll.dll")] public static extern int NtResumeProcess(IntPtr h);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool SetProcessInformation(IntPtr h, int cls, ref PROCESS_POWER_THROTTLING_STATE s, uint size);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool SetProcessWorkingSetSizeEx(IntPtr h, IntPtr min, IntPtr max, uint flags);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetProcessWorkingSetSizeEx(IntPtr h, out IntPtr min, out IntPtr max, out uint flags);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetProcessIoCounters(IntPtr h, out PROC_IO_COUNTERS counters);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetNamedPipeClientProcessId(IntPtr hPipe, out uint clientPid);

        /// <summary>PID of the process connected to the server end of a named pipe (0 when unavailable).</summary>
        public static int PipeClientPid(IntPtr hPipe)
        {
            try { uint pid; if (GetNamedPipeClientProcessId(hPipe, out pid)) return (int)pid; } catch { }
            return 0;
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct PROC_IO_COUNTERS
        {
            public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
            public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
        }

        [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
        [DllImport("user32.dll")] public static extern bool EnumWindows(EnumWindowsProc p, IntPtr l);
        public delegate bool EnumWindowsProc(IntPtr h, IntPtr l);
        [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr h);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
        [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
        [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
        [DllImport("user32.dll")] public static extern bool BringWindowToTop(IntPtr h);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool Process32FirstW(IntPtr h, ref PROCESSENTRY32 pe);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool Process32NextW(IntPtr h, ref PROCESSENTRY32 pe);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct PROCESSENTRY32
        {
            public uint dwSize;
            public uint cntUsage;
            public uint th32ProcessID;
            public IntPtr th32DefaultHeapID;
            public uint th32ModuleID;
            public uint cntThreads;
            public uint th32ParentProcessID;
            public int pcPriClassBase;
            public uint dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string szExeFile;
        }

        public const uint BELOW_NORMAL = 0x4000;
        public const uint IDLE_PRIORITY = 0x0040;
        public const uint NORMAL_PRIORITY = 0x0020;

        public static List<ProcInfo> Snapshot()
        {
            var result = new List<ProcInfo>(700);
            var meta = new Dictionary<int, ProcInfo>();
            foreach (var p in Process.GetProcesses())
            {
                var info = new ProcInfo();
                try
                {
                    info.Pid = p.Id;
                    try { info.Cpu = p.TotalProcessorTime.TotalSeconds; } catch { }
                    try { info.Ws = p.WorkingSet64; } catch { }
                    try { info.Start = p.StartTime.ToUniversalTime().Ticks; } catch { }
                    try
                    {
                        PROC_IO_COUNTERS io;
                        if (GetProcessIoCounters(p.Handle, out io))
                            info.IoBytes = (long)(io.ReadTransferCount + io.WriteTransferCount + io.OtherTransferCount);
                    }
                    catch { }
                    try { info.MainHwnd = p.MainWindowHandle; } catch { }
                    meta[info.Pid] = info;
                }
                catch { }
                p.Dispose();
            }

            // Window map for visible / minimized state and titles
            var hwndOwner = new Dictionary<IntPtr, int>();
            EnumWindows((h, l) =>
            {
                if (IsWindowVisible(h))
                {
                    uint pid; GetWindowThreadProcessId(h, out pid);
                    if (pid != 0)
                    {
                        hwndOwner[h] = (int)pid;
                        if (!meta.ContainsKey((int)pid)) return true;
                        var mi = meta[(int)pid];
                        // Prefer main window or non-empty title window
                        if (mi.MainHwnd == IntPtr.Zero || string.IsNullOrEmpty(mi.Title))
                        {
                            var sb = new StringBuilder(256);
                            GetWindowText(h, sb, 256);
                            if (sb.Length > 0 || h == mi.MainHwnd)
                            {
                                mi.VisibleWin = true;
                                mi.Minimized = IsIconic(h);
                                mi.Title = sb.ToString();
                            }
                        }
                    }
                }
                return true;
            }, IntPtr.Zero);

            IntPtr hSnap = CreateToolhelp32Snapshot(2, 0);
            if (hSnap != IntPtr.Zero && hSnap != new IntPtr(-1))
            {
                PROCESSENTRY32 pe = new PROCESSENTRY32();
                pe.dwSize = (uint)Marshal.SizeOf(typeof(PROCESSENTRY32));
                if (Process32FirstW(hSnap, ref pe))
                {
                    do
                    {
                        int id = (int)pe.th32ProcessID;
                        ProcInfo mi;
                        if (meta.TryGetValue(id, out mi)) { mi.Ppid = (int)pe.th32ParentProcessID; mi.Name = pe.szExeFile; result.Add(mi); }
                        else result.Add(new ProcInfo { Pid = id, Ppid = (int)pe.th32ParentProcessID, Name = pe.szExeFile });
                    } while (Process32NextW(hSnap, ref pe));
                }
                CloseHandle(hSnap);
            }
            // Include any meta not in toolhelp (rare protected processes)
            var present = new HashSet<int>();
            foreach (var r in result) present.Add(r.Pid);
            foreach (var kv in meta) if (!present.Contains(kv.Key)) result.Add(kv.Value);
            return result;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MEMORYSTATUSEX
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
        }
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX m);
        public static ulong FreePhys() { var m = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX)) }; return GlobalMemoryStatusEx(ref m) ? m.ullAvailPhys : 0; }

        public static IntPtr OpenForSet(int pid) { return OpenProcess(0x0200 | 0x1000 | 0x0100, false, pid); } // SET_INFORMATION | QUERY_LIMITED | SET_QUOTA

        public static bool SetPrio(int pid, uint prio)
        {
            IntPtr h = OpenProcess(0x0200, false, pid);
            if (h == IntPtr.Zero) return false;
            bool ok = SetPriorityClass(h, prio); CloseHandle(h); return ok;
        }
        public static uint GetPrio(int pid)
        {
            IntPtr h = OpenProcess(0x1000, false, pid);
            if (h == IntPtr.Zero) return 0;
            uint p = GetPriorityClass(h); CloseHandle(h); return p;
        }
        public static bool SetEcoQos(int pid, bool enable)
        {
            IntPtr h = OpenProcess(0x0200 | 0x1000, false, pid);
            if (h == IntPtr.Zero) return false;
            uint flags = 0x1 | 0x4; // EXECUTION_SPEED | IGNORE_TIMER_RESOLUTION
            var st = new PROCESS_POWER_THROTTLING_STATE { Version = 1, ControlMask = flags, StateMask = enable ? flags : 0u };
            bool ok = SetProcessInformation(h, 4, ref st, (uint)Marshal.SizeOf(typeof(PROCESS_POWER_THROTTLING_STATE)));
            CloseHandle(h);
            return ok;
        }
        public static bool LimitWS(int pid, long maxBytes)
        {
            long minB = Math.Min(16L * 1024 * 1024, maxBytes / 4);
            if (minB < 4L * 1024 * 1024) minB = 4L * 1024 * 1024;
            IntPtr h = OpenForSet(pid);
            if (h == IntPtr.Zero) return false;
            bool ok = SetProcessWorkingSetSizeEx(h, new IntPtr(minB), new IntPtr(maxBytes), 0);
            CloseHandle(h);
            return ok;
        }
        public static bool GetWsLimits(int pid, out long minBytes, out long maxBytes)
        {
            minBytes = 0; maxBytes = 0;
            IntPtr h = OpenProcess(0x1000 | 0x0400, false, pid); // QUERY_LIMITED | QUERY_INFORMATION
            if (h == IntPtr.Zero) return false;
            IntPtr mn, mx; uint fl;
            bool ok = GetProcessWorkingSetSizeEx(h, out mn, out mx, out fl);
            CloseHandle(h);
            if (ok) { minBytes = mn.ToInt64(); maxBytes = mx.ToInt64(); }
            return ok;
        }
        public static bool RestoreWS(int pid, long minBytes, long maxBytes)
        {
            if (minBytes <= 0 || maxBytes <= 0) return ClearWS(pid);
            IntPtr h = OpenForSet(pid);
            if (h == IntPtr.Zero) return false;
            bool ok = SetProcessWorkingSetSizeEx(h, new IntPtr(minBytes), new IntPtr(maxBytes), 0);
            CloseHandle(h);
            return ok;
        }
        public static bool ClearWS(int pid)
        {
            IntPtr h = OpenForSet(pid);
            if (h == IntPtr.Zero) h = OpenProcess(0x0200 | 0x0100, false, pid);
            if (h == IntPtr.Zero) return false;
            // (-1,-1) on Windows ONLY trims pages and leaves min/max limits unchanged!
            // Restore the measured Windows default soft working-set bounds: min 200KB (204800), max 1380KB (1413120).
            bool ok = SetProcessWorkingSetSizeEx(h, new IntPtr(204800), new IntPtr(1413120), 0);
            CloseHandle(h);
            return ok;
        }
        public static bool TrimPid(int pid)
        {
            IntPtr h = OpenForSet(pid);
            if (h == IntPtr.Zero) return false;
            bool ok = EmptyWorkingSet(h); CloseHandle(h); return ok;
        }
        public static bool SuspendPid(int pid)
        {
            IntPtr h = OpenProcess(0x0800, false, pid);
            if (h == IntPtr.Zero) return false;
            int st = NtSuspendProcess(h); CloseHandle(h); return st >= 0;
        }
        public static bool ResumePid(int pid)
        {
            IntPtr h = OpenProcess(0x0800, false, pid);
            if (h == IntPtr.Zero) return false;
            int st = NtResumeProcess(h); CloseHandle(h); return st >= 0;
        }
        public static IntPtr NewJob() { return CreateJobObject(IntPtr.Zero, null); }
        public static bool SetJobCpu(IntPtr job, int pct)
        {
            if (job == IntPtr.Zero || pct <= 0) return false;
            var cc = new JOBOBJECT_CPU_RATE_CONTROL_INFORMATION { ControlFlags = 5, CpuRate = (uint)(pct * 100) };
            int len = Marshal.SizeOf(typeof(JOBOBJECT_CPU_RATE_CONTROL_INFORMATION));
            IntPtr p = Marshal.AllocHGlobal(len);
            Marshal.StructureToPtr(cc, p, false);
            bool ok = SetInformationJobObject(job, 15, p, (uint)len);
            Marshal.FreeHGlobal(p);
            return ok;
        }
        public static bool AssignJob(IntPtr job, int pid)
        {
            IntPtr h = OpenProcess(0x0100 | 0x0001, false, pid);
            if (h == IntPtr.Zero) return false;
            bool ok = AssignProcessToJobObject(job, h); CloseHandle(h); return ok;
        }
        public static int ForegroundPid()
        {
            IntPtr f = GetForegroundWindow();
            uint pid = 0; GetWindowThreadProcessId(f, out pid); return (int)pid;
        }
    }
}
