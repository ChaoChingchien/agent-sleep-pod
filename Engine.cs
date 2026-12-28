using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;

namespace AgentSleepPod
{
    public class GroupSnapshot
    {
        public string Key;
        public string Label;
        public string Sub;
        public string Badge;
        public string Kind; // Family / Batch
        public string Mode = "Normal"; // Normal / EcoQos / Eco / Frozen
        public bool Managed;
        public int ProcCount;
        public long RamBytes;
        public double CpuCores;
        public string Note = "";
        public bool IsProtectedUi;
        public DateTime Created;
        public double LeaseRemainingSec;
        public string LeaseActor = "";
        public double IoBytesPerSec;
        public List<GroupSnapshot> ChildProcs = new List<GroupSnapshot>(); // detail rows for batches
    }

    public class ControlGroupInfo
    {
        public string Key;
        public string Label;
        public string Kind;
        public string Mode = "Normal";
        public bool Managed;
        public int ProcCount;
        public double CpuCores;
        public double RamMb;
        public bool IsProtectedUi;
        public double LeaseRemainingSec;
        public string LeaseActor = "";
        public string Note = "";
        public int[] Pids = new int[0];
    }

    public class ModeOutcome
    {
        public string Key = "";
        public string Label = "";
        public string ModeBefore = "";
        public string ModeAfter = "";
        public bool Applied;
        public string BlockedReason;
    }

    public class WakeOutcome
    {
        public string Key;
        public string Label;
        public bool ProtectedUi;
        public bool WasLimited;
        public string ModeBefore = "";
        public string ModeAfter = "";
        public double LeaseSeconds;
        public DateTime LeaseUntil;
    }

    public class EngineSnapshot
    {
        public DateTime Time;
        public List<GroupSnapshot> Groups = new List<GroupSnapshot>();
        public long TotalAgentRam;
        public int TotalAgentProcs;
        public int LimitedCount;
        public long SavedEstBytes;
        public int ManagedCount;
        public double SysCpuPct;
        public double FreePhysGb;
        public string ForegroundLabel = "";
    }

    internal sealed class GroupRt
    {
        public string Key;
        public string Kind = "Family";
        public string Label;
        public string Sub = "";
        public string Badge = "";
        public string[] Roots;
        public bool IsProtectedUi;
        public string ConfigMode = "Global";
        public bool Managed = true;
        public string Mode = "Normal"; // applied state: Normal / EcoQos / Eco / Frozen
        public bool ManualState; // true when user explicitly clicked mode button (still wakes on fg for non-frozen)
        public DateTime LastActive = DateTime.Now;
        public DateTime FirstSeen = DateTime.Now;
        public DateTime Created;
        public DateTime LeaseUntil = DateTime.MinValue; // control-plane wake lease: held awake until this time
        public string LeaseActor = "";
        public string LeaseReason = "";
        public double IoRate; // bytes/sec since last tick
        public Dictionary<int, long> PrevIo = new Dictionary<int, long>();
        public Dictionary<int, long[]> OrigWs = new Dictionary<int, long[]>();
        public List<int> Pids = new List<int>();      // group membership (for CPU sum & fg tracking)
        public List<int> TargetPids = new List<int>(); // pids limits apply to
        public Dictionary<int, double> PrevCpu = new Dictionary<int, double>();
        public double CpuCores;
        public long RamBytes;
        public string Note = "";

        public IntPtr Job = IntPtr.Zero;
        public HashSet<int> Assigned = new HashSet<int>();
        public HashSet<int> WsLimited = new HashSet<int>();
        public HashSet<int> EcoSet = new HashSet<int>();
        public HashSet<int> LowPrioSet = new HashSet<int>();
        public Dictionary<int, uint> OrigPrio = new Dictionary<int, uint>();
        public Dictionary<int, long> Suspended = new Dictionary<int, long>(); // pid -> StartTicks
    }

    public static class Engine
    {
        private static readonly object _lock = new object();
        private static Thread _thread;
        private static volatile bool _running;
        private static AppConfig _cfg;
        private static readonly Dictionary<string, GroupRt> _groups = new Dictionary<string, GroupRt>();
        private static readonly Dictionary<int, string> _pidToGroup = new Dictionary<int, string>();
        private static readonly Dictionary<int, long> _protected = new Dictionary<int, long>(); // pid -> start (verified only)
        private static HashSet<int> _protectedSet = new HashSet<int>();
        private static readonly Dictionary<int, JournalEntry> _journal = new Dictionary<int, JournalEntry>();
        private static EngineSnapshot _snap = new EngineSnapshot();
        private static double _prevSysCpuTotal;
        private static DateTime _prevSysTime = DateTime.Now;
        private static bool _needJournalWrite;
        private static int _tick;

        public static readonly HashSet<string> NeverTouch = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "explorer.exe", "dwm.exe", "csrss.exe", "svchost.exe", "services.exe", "lsass.exe", "winlogon.exe", "wininit.exe", "smss.exe", "taskmgr.exe", "msmpeng.exe", "sihost.exe", "conhost.exe" };

        private static readonly HashSet<string> WbMcpHelperNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "workbuddy-cua.exe", "workbuddy-cu.exe", "browser-mcp.exe", "sandbox-cli.exe", "editor_sdk.exe" };
        private static readonly HashSet<string> ShellOrTaskNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "bash.exe", "python.exe", "pythonw.exe", "powershell.exe", "pwsh.exe", "cmd.exe", "conhost.exe", "sh.exe" };

        public static List<FamilyDef> DefaultFamilies()
        {
            return new List<FamilyDef>
            {
                new FamilyDef { Key="WorkBuddy", Label="WorkBuddy 主程序", Sub="界面与核心守护 · 子进程见下页签", Roots=new[]{"workbuddy-app.exe"}, Badge="P", ProtectUi=true, DefaultManaged=false },
                new FamilyDef { Key="DoubaoWork", Label="豆包 DoubaoWork", Sub="doubaowork.exe", Roots=new[]{"doubaowork.exe"}, Badge="豆", DefaultManaged=true },
                new FamilyDef { Key="Kimi", Label="Kimi", Sub="kimi.exe", Roots=new[]{"kimi.exe"}, Badge="K", DefaultManaged=true },
                new FamilyDef { Key="Muse", Label="Muse 桌面端", Sub="muse.root.exe", Roots=new[]{"muse.root.exe","muse.chromehost.exe"}, Badge="M", DefaultManaged=true },
                new FamilyDef { Key="Gemini", Label="Gemini 桌面端", Sub="gemini.exe", Roots=new[]{"gemini.exe","geminiapplauncher.exe"}, Badge="G", DefaultManaged=true },
                new FamilyDef { Key="Inkstone", Label="Claude / 端砚", Sub="inkstone.exe", Roots=new[]{"inkstone.exe","inkstone-dsh-launcher.exe"}, Badge="C", DefaultManaged=true },
                new FamilyDef { Key="Orca", Label="Orca / DeepSeek", Sub="orca.exe · DSH", Roots=new[]{"orca.exe"}, Badge="O", DefaultManaged=true },
                new FamilyDef { Key="StepCode", Label="StepCode", Sub="stepcode.exe", Roots=new[]{"stepcode.exe"}, Badge="S", DefaultManaged=true },
                new FamilyDef { Key="Qoder", Label="Qoder", Sub="qoder.exe", Roots=new[]{"qoder.exe"}, Badge="Q", DefaultManaged=true }
            };
        }

        public static AppConfig Config { get { lock (_lock) return _cfg; } }
        public static EngineSnapshot Current { get { lock (_lock) return _snap; } }

        public static void Start()
        {
            _cfg = ConfigStore.Load();
            RecoverStaleJournal();
            _running = true;
            _thread = new Thread(Loop) { IsBackground = true, Name = "SleepPodEngine" };
            _thread.Start();
            EnsureAutoStart();
            ConfigStore.Save(_cfg);
        }

        public static void EnsureAutoStart()
        {
            try
            {
                if (Environment.GetEnvironmentVariable("AGENTSLEEPPOD_NO_AUTOSTART") == "1") return;
                string exe = Process.GetCurrentProcess().MainModule.FileName;
                using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true))
                {
                    if (k == null) return;
                    object cur = k.GetValue("AgentSleepPod");
                    if (_cfg.StartWithWindows)
                    {
                        string want = "\"" + exe + "\" --background";
                        if (cur == null || !cur.ToString().Equals(want, StringComparison.OrdinalIgnoreCase)) k.SetValue("AgentSleepPod", want);
                    }
                    else if (cur != null) k.DeleteValue("AgentSleepPod", false);
                }
            }
            catch { }
        }

        private static void Loop()
        {
            var last = DateTime.Now.AddSeconds(-1);
            while (_running)
            {
                try { Tick(); } catch { }
                int ms = (int)(1500 - (DateTime.Now - last).TotalMilliseconds);
                Thread.Sleep(ms < 300 ? 300 : ms);
                last = DateTime.Now;
            }
        }

        private static void Tick()
        {
            var all = Native.Snapshot();
            var now = DateTime.Now;
            try { ControlPlane.RefreshPendingIfDue(); } catch { }
            double elapsed = (now - _prevSysTime).TotalSeconds;
            if (elapsed < 0.5) elapsed = 1.5;

            lock (_lock)
            {
                BuildTopologyAndGroups(all, now, out double sysCpuSum);

                // Foreground & busy detection
                int fgPid = Native.ForegroundPid();
                string fgGroupKey = _pidToGroup.ContainsKey(fgPid) ? _pidToGroup[fgPid] : null;
                string fgLabel = "";
                foreach (var kv in _groups)
                    if (kv.Value.Pids.Contains(fgPid)) { fgGroupKey = kv.Key; break; }

                var gsnaps = new List<GroupSnapshot>();
                long totalRam = 0; int totalProcs = 0, limitedCount = 0, managedCount = 0;
                long savedEst = 0;

                foreach (var g in _groups.Values.OrderBy(x => x.Kind == "Family" ? 0 : 1).ThenBy(x => x.IsProtectedUi ? 0 : 1).ThenBy(x => x.Kind == "Batch" ? -x.Created.Ticks : 0))
                {
                    // CPU / I/O measurement per group using its own previous per-pid maps
                    double cpuSum = 0; long ramSum = 0; int cnt = 0; double dCpu = 0; double dIo = 0;
                    foreach (int pid in g.Pids)
                    {
                        var p = FindProc(all, pid);
                        if (p == null) continue;
                        cnt++; cpuSum += p.Cpu; ramSum += p.Ws;
                        double prev;
                        if (g.PrevCpu.TryGetValue(pid, out prev)) dCpu += Math.Max(0, p.Cpu - prev);
                        long prevIo;
                        if (g.PrevIo.TryGetValue(pid, out prevIo)) dIo += Math.Max(0, p.IoBytes - prevIo);
                    }
                    double ownDelta = dCpu / elapsed;
                    double ioRate = dIo / elapsed;
                    g.IoRate = ioRate;
                    g.PrevCpu = all.Where(p => g.Pids.Contains(p.Pid)).ToDictionary(p => p.Pid, p => p.Cpu);
                    g.PrevIo = all.Where(p => g.Pids.Contains(p.Pid)).ToDictionary(p => p.Pid, p => p.IoBytes);
                    // combine with previous cpuCores sample to smooth
                    g.CpuCores = (g.CpuCores + ownDelta) * 0.5;

                    bool isFg = (fgGroupKey == g.Key) || (fgPid != 0 && g.Pids.Contains(fgPid));

                    // Control-plane wake lease has top priority: while active the group is held fully awake
                    // (or is restored immediately before the control call returns) and auto-host is suspended.
                    bool leaseActive = g.LeaseUntil > now;
                    if (leaseActive)
                    {
                        g.LastActive = now;
                        if (g.Mode != "Normal") RestoreGroupInternal(g, "控制面唤醒租约(" + g.LeaseActor + ")");
                    }
                    else if (g.LeaseUntil != DateTime.MinValue)
                    {
                        g.LeaseUntil = DateTime.MinValue;
                        g.LeaseActor = "";
                        g.LeaseReason = "";
                        g.LastActive = now; // idle countdown restarts from lease expiry
                    }

                    if (isFg || g.CpuCores > 0.18 || g.IoRate > 256 * 1024) g.LastActive = now;

                    if (_cfg.AutoWakeOnForeground && isFg && g.Mode != "Normal")
                    {
                        RestoreGroupInternal(g, "前台激活自动放出");
                    }
                    else if (_cfg.AutoReleaseOnBusyCpu && (g.Mode == "Eco" || g.Mode == "EcoQos") && (ownDelta > 0.15 || g.CpuCores > 0.3 || g.IoRate > 512 * 1024))
                    {
                        // Non-frozen gentle modes scale back to full speed on real work (CPU or I/O bound).
                        // Frozen groups cannot show CPU/IO activity, so they rely on leases / foreground / new-process triggers.
                        RestoreGroupInternal(g, "检测到任务负载自动放出");
                    }

                    // Maintain throttled state on new children
                    if (g.Mode == "EcoQos") MaintainEcoQos(g, all);
                    else if (g.Mode == "Eco") MaintainEco(g, all);
                    else if (g.Mode == "Frozen" && (_tick % 4 == 0))
                    {
                        foreach (int pid in g.TargetPids) if (!IsProtected(pid)) Native.TrimPid(pid);
                    }

                    // Auto-host on idle timeout (never while a lease or pending task inbox exists)
                    if (_cfg.AutoHostEnabled && g.Managed && !g.IsProtectedUi && g.Mode == "Normal" && g.LeaseUntil <= now && ControlPlane.PendingCount(g.Key) == 0)
                    {
                        double idleMin = (now - g.LastActive).TotalMinutes;
                        if ((now - g.FirstSeen).TotalSeconds > 45 && idleMin >= _cfg.IdleMinutes && g.CpuCores < 0.2 && g.IoRate < 256 * 1024)
                        {
                            string m = ResolveAutoMode(g);
                            ApplyModeInternal(g, m, false, "超时自动托管");
                            LogEvent($"自动托管：{g.Label} 已空闲 {idleMin:0.0} 分钟（CPU {g.CpuCores:0.00} 核），进入{ModeName(m)}。");
                        }
                    }

                    totalRam += ramSum; totalProcs += cnt;
                    if (g.Managed) managedCount++;

                    string note = "";
                    if (g.IsProtectedUi) { note = "主界面受保护 · 闲置子进程在下方页签托管"; }
                    else if (g.Mode == "Normal")
                    {
                        if (g.Managed && _cfg.AutoHostEnabled)
                        {
                            double rem = _cfg.IdleMinutes - (now - g.LastActive).TotalMinutes;
                            note = rem > 0 ? $"已托管 · 再闲置 {rem:0.0} 分钟自动节能" : "已托管 · 满足时长，CPU 空闲即自动节能";
                        }
                        else note = "未开启托管 · 全速运行";
                    }
                    else if (g.Mode == "EcoQos")
                    {
                        limitedCount++;
                        note = $"温和效率模式(EcoQoS) · 内存≤{_cfg.MemCapMb}MB/进程 · 有任务自动提速";
                        savedEst += EstimateSaved(g, ramSum);
                    }
                    else if (g.Mode == "Eco")
                    {
                        limitedCount++;
                        note = $"节能限流 · CPU软配额{_cfg.CpuQuotaPct}% · 内存≤{_cfg.MemCapMb}MB/进程";
                        savedEst += EstimateSaved(g, ramSum);
                    }
                    else if (g.Mode == "Frozen")
                    {
                        limitedCount++;
                        note = "深度冻结中 · CPU=0 · 点击窗口或点「放出」唤醒";
                    }
                    if (g.LeaseUntil > now)
                    {
                        double rem = (g.LeaseUntil - now).TotalSeconds;
                        note += $" · 唤醒租约剩 {Math.Ceiling(rem):0}s（{g.LeaseActor}）";
                    }
                    g.Note = note;

                    var gs = new GroupSnapshot
                    {
                        Key = g.Key, Label = g.Label, Sub = g.Sub, Badge = g.Badge, Kind = g.Kind,
                        Mode = g.Mode, Managed = g.Managed, ProcCount = cnt, RamBytes = ramSum,
                        CpuCores = g.CpuCores, Note = note, IsProtectedUi = g.IsProtectedUi, Created = g.Created,
                        LeaseRemainingSec = g.LeaseUntil > now ? Math.Max(0, (g.LeaseUntil - now).TotalSeconds) : 0,
                        LeaseActor = g.LeaseUntil > now ? g.LeaseActor : "",
                        IoBytesPerSec = g.IoRate
                    };
                    gsnaps.Add(gs);
                }

                // If user turned global auto-host OFF, un-manage auto-idle families? Keep manual states; fine.

                double sysPct = 0;
                if (_prevSysCpuTotal > 0)
                    sysPct = Math.Min(100, Math.Max(0, (sysCpuSum - _prevSysCpuTotal) / (elapsed * Environment.ProcessorCount) * 100));
                _prevSysCpuTotal = sysCpuSum; _prevSysTime = now; _tick++;

                _snap = new EngineSnapshot
                {
                    Time = now, Groups = gsnaps, TotalAgentRam = totalRam, TotalAgentProcs = totalProcs,
                    LimitedCount = limitedCount, SavedEstBytes = savedEst, ManagedCount = managedCount,
                    SysCpuPct = sysPct, FreePhysGb = Native.FreePhys() / 1024.0 / 1024.0 / 1024.0,
                    ForegroundLabel = fgLabel
                };

                if (_needJournalWrite) { WriteJournal(); _needJournalWrite = false; }
            }
        }

        private static long EstimateSaved(GroupRt g, long ramSum)
        {
            long cap = (long)_cfg.MemCapMb * 1024 * 1024;
            long allowed = cap * Math.Max(1, g.TargetPids.Count);
            return Math.Max(0, ramSum - allowed);
        }

        private static ProcInfo FindProc(List<ProcInfo> all, int pid)
        {
            foreach (var p in all) if (p.Pid == pid) return p;
            return null;
        }

        private static string ResolveAutoMode(GroupRt g)
        {
            string m = g.ConfigMode;
            if (string.IsNullOrEmpty(m) || m == "Global") m = _cfg.DefaultAutoMode;
            return m;
        }

        public static string ModeName(string m)
        {
            switch (m) { case "EcoQos": return "温和效率模式"; case "Eco": return "节能限流"; case "Frozen": return "深度冻结"; default: return "正常"; }
        }

        private static void BuildTopologyAndGroups(List<ProcInfo> all, DateTime now, out double sysCpuSum)
        {
            sysCpuSum = 0;
            var byPid = new Dictionary<int, ProcInfo>();
            var kids = new Dictionary<int, List<int>>();
            foreach (var p in all) { byPid[p.Pid] = p; sysCpuSum += p.Cpu; }

            foreach (var p in all)
            {
                int ppid = p.Ppid;
                if (ppid <= 0 || ppid == p.Pid || !byPid.ContainsKey(ppid)) continue;
                var par = byPid[ppid];
                if (p.Start > 0 && par.Start > 0 && p.Start < par.Start - 20000000L) continue; // PID reuse guard
                if (!kids.ContainsKey(ppid)) kids[ppid] = new List<int>();
                kids[ppid].Add(p.Pid);
            }

            // Protected = self subtree (verified)
            _protectedSet = new HashSet<int>();
            var pq = new Queue<int>();
            int selfPid = Environment.ProcessId;
            _protectedSet.Add(selfPid); pq.Enqueue(selfPid);
            while (pq.Count > 0)
            {
                int cur = pq.Dequeue();
                if (!kids.ContainsKey(cur)) continue;
                foreach (int c in kids[cur]) if (_protectedSet.Add(c)) pq.Enqueue(c);
            }
            Func<int, bool> isProt = (pid) => _protectedSet.Contains(pid);

            // Track families
            var famDefs = DefaultFamilies();
            var rootToFam = new Dictionary<int, string>();
            foreach (var p in all)
            {
                if (isProt(p.Pid)) continue;
                string n = (p.Name ?? "").ToLowerInvariant();
                foreach (var f in famDefs)
                    if (f.Roots.Contains(n)) { rootToFam[p.Pid] = f.Key; break; }
            }

            var famMembers = new Dictionary<string, List<int>>();
            foreach (var f in famDefs) famMembers[f.Key] = new List<int>();
            // Top-down BFS per root (supports multiple roots per family)
            var owner = new Dictionary<int, string>();
            var q = new Queue<int>();
            foreach (var kv in rootToFam)
            {
                if (!owner.ContainsKey(kv.Key)) { owner[kv.Key] = kv.Value; q.Enqueue(kv.Key); }
            }
            while (q.Count > 0)
            {
                int cur = q.Dequeue();
                string fam = owner[cur];
                if (!kids.ContainsKey(cur)) continue;
                foreach (int c in kids[cur])
                {
                    if (isProt(c) || owner.ContainsKey(c)) continue;
                    owner[c] = fam; q.Enqueue(c);
                }
            }
            foreach (var kv in owner) famMembers[kv.Value].Add(kv.Key);

            // Sync family GroupRt objects
            foreach (var f in famDefs)
            {
                if (!_groups.TryGetValue(f.Key, out var g))
                {
                    g = new GroupRt { Key = f.Key, Kind = "Family", IsProtectedUi = f.ProtectUi, FirstSeen = now, Created = now };
                    _groups[f.Key] = g;
                    FamilyRule rule;
                    if (!_cfg.Families.TryGetValue(f.Key, out rule))
                    {
                        rule = new FamilyRule { Managed = f.DefaultManaged, Mode = "Global" };
                        _cfg.Families[f.Key] = rule;
                    }
                    g.Managed = rule.Managed; g.ConfigMode = rule.Mode ?? "Global";
                }
                g.Label = f.Label; g.Sub = f.Sub; g.Badge = f.Badge;
                var oldPids = g.Pids ?? new List<int>();
                var newPids = famMembers[f.Key];
                // External-activation trigger: a limited family that spawns a brand new root/process is being used
                // (e.g. shortcut / second instance / deep link) -> wake it instead of letting it hang while suspended.
                if (!g.IsProtectedUi && g.Mode != "Normal" && oldPids.Count > 0 && newPids.Any(p => !oldPids.Contains(p)))
                {
                    RestoreGroupInternal(g, "检测到新进程激活");
                }
                g.Pids = newPids;
                g.TargetPids = g.Pids.ToList();
                // Remove gone PIDs from tracking sets
                PruneDeadSets(g, byPid, all);
            }

            // WorkBuddy MCP helper batches
            var wbPids = new HashSet<int>(famMembers["WorkBuddy"]);
            var helpers = new List<ProcInfo>();
            foreach (int pid in wbPids)
            {
                var p = byPid[pid];
                string n = (p.Name ?? "").ToLowerInvariant();
                bool isHelper = WbMcpHelperNames.Contains(n) || (n == "node.exe" && p.MainHwnd == IntPtr.Zero);
                // exclude conhost shells, include MCP node/cua/sandbox/editor_sdk
                if (isHelper && p.Start > 0) helpers.Add(p);
            }
            helpers.Sort((a, b) => a.Start.CompareTo(b.Start));

            var clusters = new List<List<ProcInfo>>();
            foreach (var h in helpers)
            {
                if (clusters.Count == 0 || (new DateTime(h.Start) - new DateTime(clusters[clusters.Count - 1][0].Start)).TotalMinutes > 6)
                    clusters.Add(new List<ProcInfo> { h });
                else clusters[clusters.Count - 1].Add(h);
            }

            var validBatchKeys = new HashSet<string>();
            int bIdx = 0;
            foreach (var cl in clusters)
            {
                bIdx++;
                DateTime bt = cl.Count > 0 ? new DateTime(cl[0].Start).ToLocalTime() : now;
                string bkey = "WBB_" + bt.ToString("yyyyMMddHHmm") + "_" + bIdx;
                // Stable key by cluster start minute (bIdx can shift if first batch disappears, so key by start time + range)
                bkey = "WBB_" + bt.ToString("yyyyMMddHHmmss");
                validBatchKeys.Add(bkey);
                GroupRt bg;
                if (!_groups.TryGetValue(bkey, out bg))
                {
                    bg = new GroupRt { Key = bkey, Kind = "Batch", FirstSeen = now, Created = bt };
                    _groups[bkey] = bg;
                    bg.Label = $"子进程批次 {bt:HH:mm} 启动";
                    bg.Sub = $"{cl.Count} 个 MCP/沙箱主进程 · 含其任务子进程";
                    bg.Badge = "批";
                    // LastActive initialized to creation time
                    bg.LastActive = bt;
                    bg.Managed = !_cfg.BatchManaged.ContainsKey(bkey) || _cfg.BatchManaged[bkey];
                }
                else bg.Managed = !_cfg.BatchManaged.ContainsKey(bkey) || _cfg.BatchManaged[bkey];

                // Members = union of verified subtree for each helper root (excluding WorkBuddy GUI procs and other batches' helpers)
                var memberSet = new HashSet<int>();
                var targetSet = new HashSet<int>();
                var bq = new Queue<int>();
                foreach (var h in cl)
                {
                    if (memberSet.Add(h.Pid)) bq.Enqueue(h.Pid);
                    targetSet.Add(h.Pid);
                }
                while (bq.Count > 0)
                {
                    int cur = bq.Dequeue();
                    if (!kids.ContainsKey(cur)) continue;
                    foreach (int c in kids[cur])
                    {
                        if (isProt(c) || memberSet.Contains(c)) continue;
                        var cp = byPid[c];
                        string cn = (cp.Name ?? "").ToLowerInvariant();
                        if (cn == "workbuddy-app.exe" || cn == "workbuddy.exe") continue; // never pull in GUI
                        memberSet.Add(c); bq.Enqueue(c);
                        if (!ShellOrTaskNames.Contains(cn) && !cn.StartsWith("tsbx-")) targetSet.Add(c);
                    }
                }
                // Only include helpers that still exist
                targetSet.RemoveWhere(pid => !byPid.ContainsKey(pid));
                bg.Pids = memberSet.ToList();
                bg.TargetPids = targetSet.ToList();
                if (string.IsNullOrEmpty(bg.Label)) bg.Label = $"子进程批次 {bt:HH:mm} 启动";
                if (bg.Created == default(DateTime)) bg.Created = bt;
                PruneDeadSets(bg, byPid, all);
            }

            // Remove stale batches and nonexistent families? Keep family objects (0 procs shown); remove batches whose helpers all died and that are not limited
            var toDel = new List<string>();
            foreach (var kv in _groups)
            {
                if (kv.Value.Kind != "Batch") continue;
                if (!validBatchKeys.Contains(kv.Key))
                {
                    if (kv.Value.Mode != "Normal") RestoreGroupInternal(kv.Value, "批次已退出自动清理");
                    toDel.Add(kv.Key);
                }
            }
            foreach (var k in toDel) _groups.Remove(k);

            // Refresh Pid->Group map for quick fg lookup
            _pidToGroup.Clear();
            foreach (var kv in _groups)
                foreach (int pid in kv.Value.Pids)
                    if (!_pidToGroup.ContainsKey(pid)) _pidToGroup[pid] = kv.Key;
        }

        private static void PruneDeadSets(GroupRt g, Dictionary<int, ProcInfo> byPid, List<ProcInfo> all)
        {
            // Only remove processes that no longer EXIST on the machine (byPid); never silently forget a live process that still has limits applied!
            var exists = new HashSet<int>(byPid.Keys);
            foreach (var hset in new[] { g.WsLimited, g.EcoSet, g.LowPrioSet }) hset.RemoveWhere(p => !exists.Contains(p));
            foreach (var k in g.OrigPrio.Keys.Where(k => !exists.Contains(k)).ToList()) g.OrigPrio.Remove(k);
            foreach (var k in g.Suspended.Keys.Where(k => !exists.Contains(k)).ToList()) g.Suspended.Remove(k);
            if (g.Job != IntPtr.Zero) g.Assigned.RemoveWhere(p => !exists.Contains(p));
        }

        private static bool CanTouch(GroupRt g, int pid, List<ProcInfo> all)
        {
            if (IsProtected(pid)) return false;
            foreach (var p in all) if (p.Pid == pid) return !NeverTouch.Contains(p.Name ?? "");
            return false;
        }

        private static bool IsProtected(int pid) { return _protectedSet.Contains(pid); }

        private static void RecordJournal(GroupRt g, int pid, long startTicks)
        {
            JournalEntry ex;
            if (_journal.TryGetValue(pid, out ex))
            {
                if (ex.Start == 0 || startTicks == 0 || ex.Start == startTicks) return;
                // PID was reused by a different process: drop the stale record and journal the new one.
                _journal.Remove(pid);
            }
            uint pr = Native.GetPrio(pid);
            long wsMin = 0, wsMax = 0;
            Native.GetWsLimits(pid, out wsMin, out wsMax);
            _journal[pid] = new JournalEntry
            {
                Pid = pid, Start = startTicks, OrigPrio = pr, GroupKey = g.Key,
                WsLimited = g.WsLimited.Contains(pid), WsMin = wsMin, WsMax = wsMax
            };
            _needJournalWrite = true;
        }

        private static void MaintainEcoQos(GroupRt g, List<ProcInfo> all)
        {
            long cap = (long)_cfg.MemCapMb * 1024 * 1024;
            foreach (int pid in g.TargetPids)
            {
                if (!CanTouch(g, pid, all)) continue;
                RecordJournal(g, pid, all.FirstOrDefault(x => x.Pid == pid)?.Start ?? 0);
                if (!g.OrigPrio.ContainsKey(pid)) { uint pr = Native.GetPrio(pid); if (pr != 0) g.OrigPrio[pid] = pr; }
                if (!g.OrigWs.ContainsKey(pid))
                {
                    long wmin, wmax;
                    if (Native.GetWsLimits(pid, out wmin, out wmax) && wmin > 0 && wmax > 0) g.OrigWs[pid] = new[] { wmin, wmax };
                }
                if (!g.EcoSet.Contains(pid) && Native.SetEcoQos(pid, true)) g.EcoSet.Add(pid);
                Native.SetPrio(pid, Native.IDLE_PRIORITY);
                g.LowPrioSet.Add(pid);
                if (g.WsLimited.Add(pid) || (_tick % 8 == 0)) { Native.LimitWS(pid, cap); }
                if (_tick % 8 == 0) Native.TrimPid(pid);
            }
        }

        private static void MaintainEco(GroupRt g, List<ProcInfo> all)
        {
            if (g.Job == IntPtr.Zero) { g.Job = Native.NewJob(); Native.SetJobCpu(g.Job, _cfg.CpuQuotaPct); }
            long cap = (long)_cfg.MemCapMb * 1024 * 1024;
            foreach (int pid in g.TargetPids)
            {
                if (!CanTouch(g, pid, all)) continue;
                RecordJournal(g, pid, all.FirstOrDefault(x => x.Pid == pid)?.Start ?? 0);
                if (!g.Assigned.Contains(pid)) if (Native.AssignJob(g.Job, pid)) g.Assigned.Add(pid);
                if (!g.OrigPrio.ContainsKey(pid)) { uint pr = Native.GetPrio(pid); if (pr != 0) g.OrigPrio[pid] = pr; }
                if (!g.OrigWs.ContainsKey(pid))
                {
                    long wmin, wmax;
                    if (Native.GetWsLimits(pid, out wmin, out wmax) && wmin > 0 && wmax > 0) g.OrigWs[pid] = new[] { wmin, wmax };
                }
                if (g.LowPrioSet.Add(pid)) Native.SetPrio(pid, Native.BELOW_NORMAL);
                if (g.WsLimited.Add(pid) || (_tick % 8 == 0)) Native.LimitWS(pid, cap);
            }
        }

        private static string FreezeBlockReason(GroupRt g)
        {
            if (g.Kind == "Batch") return "WorkBuddy MCP 子进程批次是共享常驻服务，不支持整体挂起";
            if (g.LeaseUntil > DateTime.Now) return "当前处于唤醒租约期";
            if (ControlPlane.PendingCount(g.Key) > 0) return "存在待领取任务";
            if (!ControlPlane.CanDeepFreeze(g.Key)) return "策略禁止深度冻结";
            return null;
        }

        private static void ApplyModeInternal(GroupRt g, string mode, bool manual, string why)
        {
            if (g.IsProtectedUi) return; // never touch WorkBuddy main UI group
            if (mode == "Frozen")
            {
                string block = FreezeBlockReason(g);
                if (block != null)
                {
                    LogEvent($"深度冻结已拦截：{g.Label}（{block}）→ 改用温和效率模式。");
                    mode = "EcoQos";
                }
            }
            // Clear previous mode first (but preserve Job if going Eco->Eco)
            RestoreLimitsOnly(g);
            g.Mode = "Normal";

            if (mode == "EcoQos") { MaintainEcoQos(g, Native.Snapshot()); g.Mode = "EcoQos"; }
            else if (mode == "Eco") { MaintainEco(g, Native.Snapshot()); g.Mode = "Eco"; }
            else if (mode == "Frozen")
            {
                var all = Native.Snapshot();
                // Journal every target and flush to disk BEFORE suspending, so a crash mid-freeze can always be recovered.
                foreach (int pid in g.TargetPids)
                {
                    if (!CanTouch(g, pid, all)) continue;
                    var p0 = all.FirstOrDefault(x => x.Pid == pid);
                    RecordJournal(g, pid, p0 != null ? p0.Start : 0);
                    JournalEntry je;
                    if (_journal.TryGetValue(pid, out je)) { je.Frozen = true; je.Start = p0 != null ? p0.Start : je.Start; }
                }
                _needJournalWrite = true;
                WriteJournal();
                _needJournalWrite = false;

                foreach (int pid in g.TargetPids)
                {
                    if (!CanTouch(g, pid, all)) continue;
                    var p = all.FirstOrDefault(x => x.Pid == pid);
                    if (Native.SuspendPid(pid) && p != null)
                    {
                        g.Suspended[pid] = p.Start;
                    }
                }
                Thread.Sleep(100);
                foreach (int pid in g.TargetPids) if (!IsProtected(pid)) Native.TrimPid(pid);
                g.Mode = "Frozen";
            }
            if (_needJournalWrite) { WriteJournal(); _needJournalWrite = false; }
            g.ManualState = manual;
            if (g.Mode != "Normal") g.LastActive = DateTime.Now.AddMinutes(-_cfg.IdleMinutes); // mark idle
            if (manual) LogEvent($"{why}：{g.Label} → {ModeName(g.Mode)}。");
        }

        private static void RestoreLimitsOnly(GroupRt g)
        {
            // Resume suspended (only matching StartTime to avoid PID reuse!)
            if (g.Suspended.Count > 0)
            {
                var all = Native.Snapshot();
                foreach (var kv in g.Suspended.ToList())
                {
                    var p = all.FirstOrDefault(x => x.Pid == kv.Key);
                    if (p != null && (kv.Value == 0 || p.Start == kv.Value))
                    { Native.ResumePid(kv.Key); Native.ResumePid(kv.Key); }
                }
                g.Suspended.Clear();
            }
            foreach (int pid in g.EcoSet.ToList()) { Native.SetEcoQos(pid, false); _journal.Remove(pid); }
            g.EcoSet.Clear();
            foreach (int pid in g.LowPrioSet.ToList())
            {
                uint pr;
                if (g.OrigPrio.TryGetValue(pid, out pr) && pr != 0) Native.SetPrio(pid, pr);
                else Native.SetPrio(pid, Native.NORMAL_PRIORITY);
            }
            g.LowPrioSet.Clear(); g.OrigPrio.Clear();
            foreach (int pid in g.WsLimited.ToList())
            {
                long[] orig;
                if (g.OrigWs.TryGetValue(pid, out orig) && orig != null && orig.Length == 2 && orig[0] > 0 && orig[1] > 0)
                    Native.RestoreWS(pid, orig[0], orig[1]);
                else
                    Native.ClearWS(pid);
            }
            g.WsLimited.Clear();
            g.OrigWs.Clear();
            if (g.Job != IntPtr.Zero) { Native.CloseHandle(g.Job); g.Job = IntPtr.Zero; }
            g.Assigned.Clear();

            foreach (var jk in _journal.Where(kv => kv.Value.GroupKey == g.Key).Select(kv => kv.Key).ToList()) _journal.Remove(jk);
            _needJournalWrite = true;
        }

        private static void RestoreGroupInternal(GroupRt g, string why)
        {
            if (g.Mode == "Normal" && g.Job == IntPtr.Zero && g.Suspended.Count == 0) return;
            RestoreLimitsOnly(g);
            g.Mode = "Normal";
            g.ManualState = false;
            g.LastActive = DateTime.Now;
            LogEvent($"自动放出：{g.Label}（{why}）");
        }

        // ---- Public API for UI (thread-safe, run via thread pool to avoid UI block) ----
        public static void SetGroupManaged(string key, bool managed, string kind)
        {
            lock (_lock)
            {
                if (_groups.ContainsKey(key)) _groups[key].Managed = managed;
                if (kind == "Batch") { _cfg.BatchManaged[key] = managed; }
                else if (_cfg.Families.ContainsKey(key)) _cfg.Families[key].Managed = managed;
                ConfigStore.Save(_cfg);
            }
        }

        public static void ApplyManual(IEnumerable<string> keys, string mode)
        {
            var list = keys.ToList();
            lock (_lock)
            {
                foreach (var k in list)
                    if (_groups.ContainsKey(k)) ApplyModeInternal(_groups[k], mode, true, "手动操作");
            }
        }

        public static void RestoreManual(IEnumerable<string> keys)
        {
            lock (_lock)
            {
                foreach (var k in keys)
                    if (_groups.ContainsKey(k)) { RestoreGroupInternal(_groups[k], "手动放出"); }
            }
        }

        public static void RestoreAll()
        {
            lock (_lock)
            {
                foreach (var g in _groups.Values)
                {
                    g.LeaseUntil = DateTime.MinValue; g.LeaseActor = ""; g.LeaseReason = "";
                    RestoreGroupInternal(g, "一键恢复");
                }
                ClearJournal();
            }
        }

        // ---- Control-plane operations (thread-safe) ----

        private static GroupRt FindGroupRt(string target)
        {
            if (string.IsNullOrWhiteSpace(target)) return null;
            string t = target.Trim();
            foreach (var g in _groups.Values)
                if (string.Equals(g.Key, t, StringComparison.OrdinalIgnoreCase)) return g;
            foreach (var g in _groups.Values)
                if (string.Equals(g.Label, t, StringComparison.OrdinalIgnoreCase)) return g;
            return null;
        }

        /// <summary>
        /// Wake / lease a group. Restores limits synchronously before returning so the caller can talk to the agent
        /// immediately; the lease keeps auto-host from putting it back to sleep while the caller works.
        /// </summary>
        public static WakeOutcome RequestWake(string target, int ttlSec, string actor, string reason)
        {
            lock (_lock)
            {
                var g = FindGroupRt(target);
                if (g == null) return null;
                var now = DateTime.Now;
                var res = new WakeOutcome
                {
                    Key = g.Key, Label = g.Label, ProtectedUi = g.IsProtectedUi,
                    ModeBefore = g.Mode, ModeAfter = g.Mode
                };
                if (g.IsProtectedUi)
                {
                    res.WasLimited = false;
                    res.LeaseUntil = DateTime.MinValue;
                    return res;
                }
                if (ttlSec < 5) ttlSec = 5;
                if (ttlSec > 3600) ttlSec = 3600;
                var until = now.AddSeconds(ttlSec);
                if (until < g.LeaseUntil) until = g.LeaseUntil;
                g.LeaseUntil = until;
                g.LeaseActor = string.IsNullOrEmpty(actor) ? "local" : actor;
                g.LeaseReason = reason ?? "";
                bool wasLimited = g.Mode != "Normal";
                res.WasLimited = wasLimited;
                if (wasLimited) RestoreGroupInternal(g, "控制面唤醒(" + g.LeaseActor + ")");
                g.LastActive = now;
                res.ModeAfter = g.Mode;
                res.LeaseUntil = g.LeaseUntil;
                res.LeaseSeconds = Math.Max(0, (g.LeaseUntil - now).TotalSeconds);
                LogEvent($"控制面唤醒：{g.Label}（{g.LeaseActor}，租约 {ttlSec}s{(wasLimited ? "，" + ModeName(res.ModeBefore) + "→" + ModeName(g.Mode) : "，保持" + ModeName(g.Mode))}）");
                return res;
            }
        }

        public static bool ReleaseLease(string target, string actor)
        {
            lock (_lock)
            {
                var g = FindGroupRt(target);
                if (g == null) return false;
                bool had = g.LeaseUntil != DateTime.MinValue;
                g.LeaseUntil = DateTime.MinValue;
                g.LeaseActor = ""; g.LeaseReason = "";
                g.LastActive = DateTime.Now;
                if (had) LogEvent($"释放唤醒租约：{g.Label}（{actor}）");
                return had;
            }
        }

        /// <summary>
        /// Explicit mode switch requested through the control plane (local user only, enforced by the caller).
        /// Protected UI groups are never touched; a Frozen request goes through the same safety gates as
        /// auto-host and is downgraded to EcoQos when blocked (Applied=false + BlockedReason is reported).
        /// Normal resets the idle timer so the group is not immediately re-hosted on the next tick.
        /// </summary>
        public static ModeOutcome SetModeByControl(string target, string mode)
        {
            lock (_lock)
            {
                var g = FindGroupRt(target);
                if (g == null) return null;
                var res = new ModeOutcome { Key = g.Key, Label = g.Label, ModeBefore = g.Mode, ModeAfter = g.Mode };
                if (g.IsProtectedUi)
                {
                    res.BlockedReason = "受保护的主界面组不参与休眠/限速";
                    return res;
                }
                if (mode == "Normal")
                {
                    RestoreLimitsOnly(g);
                    g.Mode = "Normal";
                    g.ManualState = false;
                    g.LastActive = DateTime.Now;
                    if (_needJournalWrite) { WriteJournal(); _needJournalWrite = false; }
                    res.Applied = true;
                    res.ModeAfter = g.Mode;
                    LogEvent($"控制面模式切换：{g.Label} → {ModeName(g.Mode)}。");
                    return res;
                }
                bool blocked = false;
                if (mode == "Frozen")
                {
                    string blk = FreezeBlockReason(g);
                    if (blk != null) { res.BlockedReason = blk; blocked = true; }
                }
                ApplyModeInternal(g, mode, true, "控制面模式切换");
                res.ModeAfter = g.Mode;
                res.Applied = !blocked && g.Mode == mode;
                return res;
            }
        }

        public static List<ControlGroupInfo> GetControlGroups()
        {
            lock (_lock)
            {
                var now = DateTime.Now;
                var list = new List<ControlGroupInfo>();
                foreach (var g in _groups.Values)
                {
                    int cnt = 0; long ram = 0;
                    var snapG = _snap == null ? null : _snap.Groups.FirstOrDefault(x => x.Key == g.Key);
                    if (snapG != null) { ram = snapG.RamBytes; cnt = snapG.ProcCount; }
                    else cnt = g.Pids.Count;
                    list.Add(new ControlGroupInfo
                    {
                        Key = g.Key, Label = g.Label, Kind = g.Kind, Mode = g.Mode, Managed = g.Managed,
                        ProcCount = cnt, CpuCores = g.CpuCores, RamMb = ram / 1024.0 / 1024.0,
                        IsProtectedUi = g.IsProtectedUi,
                        LeaseRemainingSec = g.LeaseUntil > now ? Math.Max(0, (g.LeaseUntil - now).TotalSeconds) : 0,
                        LeaseActor = g.LeaseUntil > now ? g.LeaseActor : "",
                        Note = g.Note,
                        Pids = g.Pids.ToArray()
                    });
                }
                return list;
            }
        }

        public static void LogInfo(string message)
        {
            LogEvent(message);
        }

        public static void ToggleGlobalAuto(bool on)
        {
            lock (_lock) { _cfg.AutoHostEnabled = on; ConfigStore.Save(_cfg); }
            LogEvent(on ? "已开启全局自动托管：超时闲置项将自动收回。" : "已暂停全局自动托管（已有限制保持不变）。");
        }

        public static void UpdateSettings(int idleMin, int memMb, int cpuPct, string defMode, bool autoWake, bool autoBusy, bool autoStart)
        {
            lock (_lock)
            {
                _cfg.IdleMinutes = idleMin; _cfg.MemCapMb = memMb; _cfg.CpuQuotaPct = cpuPct; _cfg.DefaultAutoMode = defMode;
                _cfg.AutoWakeOnForeground = autoWake; _cfg.AutoReleaseOnBusyCpu = autoBusy; _cfg.StartWithWindows = autoStart;
                ConfigStore.Save(_cfg);
                EnsureAutoStart();
            }
        }

        public static void SetFamilyMode(string key, string mode)
        {
            lock (_lock)
            {
                if (_cfg.Families.ContainsKey(key)) _cfg.Families[key].Mode = mode;
                if (_groups.ContainsKey(key)) _groups[key].ConfigMode = mode;
                ConfigStore.Save(_cfg);
            }
        }

        private static readonly List<string> _logs = new List<string>();
        public static event Action<string> Logged;
        private static void LogEvent(string m)
        {
            string line = DateTime.Now.ToString("HH:mm:ss") + "   " + m;
            lock (_logs) { _logs.Add(line); if (_logs.Count > 300) _logs.RemoveAt(0); }
            var ev = Logged; if (ev != null) try { ev(line); } catch { }
        }

        // ---- Crash / stale journal recovery ----
        public static void RecoverStaleJournal()
        {
            try
            {
                if (!File.Exists(ConfigStore.JournalPath)) return;
                var list = JsonSerializer.Deserialize<List<JournalEntry>>(File.ReadAllText(ConfigStore.JournalPath));
                if (list != null && list.Count > 0)
                {
                    var all = Native.Snapshot();
                    int rescued = 0;
                    foreach (var e in list)
                    {
                        var p = all.FirstOrDefault(x => x.Pid == e.Pid);
                        if (p == null) continue;
                        if (e.Start > 0 && p.Start != e.Start) continue; // PID reused, skip
                        Native.ResumePid(p.Pid); Native.ResumePid(p.Pid);
                        Native.SetEcoQos(p.Pid, false);
                        if (e.WsMin > 0 && e.WsMax > 0) Native.RestoreWS(p.Pid, e.WsMin, e.WsMax);
                        else Native.ClearWS(p.Pid);
                        if (e.OrigPrio > 0) Native.SetPrio(p.Pid, e.OrigPrio); else Native.SetPrio(p.Pid, Native.NORMAL_PRIORITY);
                        rescued++;
                    }
                    LogEvent($"崩溃保护：启动时从恢复清单自动解救了 {rescued} 个上次未正常还原的进程。");
                }
            }
            catch { }
            finally { ClearJournal(); }
        }

        private static void WriteJournal()
        {
            try
            {
                Directory.CreateDirectory(ConfigStore.DataDir);
                // sync Frozen flags from runtime groups
                foreach (var g in _groups.Values)
                    foreach (var kv in g.Suspended)
                        if (_journal.ContainsKey(kv.Key)) { _journal[kv.Key].Frozen = true; _journal[kv.Key].Start = kv.Value; }

                var list = _journal.Values.Where(e => e.Start == 0 || IsAliveWithSameStart(e)).ToList();
                string tmp = ConfigStore.JournalPath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(list));
                File.Move(tmp, ConfigStore.JournalPath, true);
            }
            catch { }
        }
        private static bool IsAliveWithSameStart(JournalEntry e)
        {
            try { using (var p = Process.GetProcessById(e.Pid)) return e.Start == 0 || p.StartTime.ToUniversalTime().Ticks == e.Start; } catch { return false; }
        }
        private static void ClearJournal()
        {
            _journal.Clear();
            try { if (File.Exists(ConfigStore.JournalPath)) File.Delete(ConfigStore.JournalPath); } catch { }
        }

        public static void ShutdownAll()
        {
            _running = false;
            try { RestoreAll(); } catch { }
        }
    }
}
