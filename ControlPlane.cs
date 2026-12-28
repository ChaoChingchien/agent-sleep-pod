using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;

namespace AgentSleepPod
{
    /// <summary>
    /// Always-on control plane hosted by the pod process itself.
    /// It is never throttled or suspended, and it stays responsive while agent groups are in Eco / Frozen.
    /// Core primitives: ping/status, wake/lease/release, task inbox, permission check, notify/show.
    /// </summary>
    public static class ControlPlane
    {
        public const string Version = "2.1";

        private static string PipeName
        {
            get
            {
                string suffix = ConfigStore.InstanceSuffix;
                return "AgentSleepPod_Control_v1" + (string.IsNullOrEmpty(suffix) ? "" : "_" + suffix);
            }
        }
        private static string PolicyPath { get { return Path.Combine(ConfigStore.DataDir, "policy.json"); } }
        private static string TasksPath { get { return Path.Combine(ConfigStore.DataDir, "tasks.json"); } }
        private static string AuditPath { get { return Path.Combine(ConfigStore.DataDir, "audit.log"); } }

        private static readonly JsonSerializerOptions JsonOpts = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        private static readonly object _policyLock = new object();
        private static PolicyConfig _policy = new PolicyConfig();

        private static readonly object _taskLock = new object();
        private static List<InboxTask> _tasks = new List<InboxTask>();
        private static readonly Dictionary<string, Queue<DateTime>> _taskHist = new Dictionary<string, Queue<DateTime>>(StringComparer.OrdinalIgnoreCase);
        private static volatile ConcurrentDictionary<string, int> _pendingCounts = new ConcurrentDictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        private static DateTime _lastPendingRefreshUtc = DateTime.MinValue;

        private static readonly object _rateLock = new object();
        private static readonly Dictionary<string, Queue<DateTime>> _wakeHist = new Dictionary<string, Queue<DateTime>>(StringComparer.OrdinalIgnoreCase);
        private static readonly Queue<DateTime> _globalWakeHist = new Queue<DateTime>();

        private static volatile bool _running;
        private static Action _onShow;
        private static Action<string, string> _onNotify;
        private static Action _onShutdown;

        public sealed class ApiException : Exception
        {
            public string Code { get; private set; }
            public int RetryAfterMs { get; set; }
            public ApiException(string code, string message) : base(message) { Code = code; }
        }

        // ---------------- lifecycle ----------------

        public static void Init(Action onShow, Action<string, string> onNotify, Action onShutdown)
        {
            _onShow = onShow;
            _onNotify = onNotify;
            _onShutdown = onShutdown;
            LoadPolicy();
            LoadTasks();
        }

        public static void StartServer()
        {
            if (_running) return;
            _running = true;
            var t = new Thread(AcceptLoop) { IsBackground = true, Name = "SleepPodControlPlane" };
            t.Start();
            Log("控制面已就绪：本地命名管道 " + PipeName + "（版本 " + Version + "）");
        }

        private static void AcceptLoop()
        {
            while (_running)
            {
                NamedPipeServerStream pipe = null;
                try
                {
                    pipe = new NamedPipeServerStream(PipeName, PipeDirection.InOut,
                        NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                    pipe.WaitForConnection();
                    var p = pipe;
                    ThreadPool.QueueUserWorkItem(_ => HandleClient(p));
                    pipe = null;
                }
                catch
                {
                    try { if (pipe != null) pipe.Dispose(); } catch { }
                    Thread.Sleep(250);
                }
            }
        }

        private static void HandleClient(NamedPipeServerStream pipe)
        {
            try
            {
                // OS-reported caller PID (same-user pipe, cannot be spoofed by the client).
                int callerPid = 0;
                try { callerPid = Native.PipeClientPid(pipe.SafePipeHandle.DangerousGetHandle()); } catch { }
                using (pipe)
                using (var reader = new StreamReader(pipe, new UTF8Encoding(false), false, 4096, true))
                using (var writer = new StreamWriter(pipe, new UTF8Encoding(false), 4096, true) { AutoFlush = true })
                {
                    while (true)
                    {
                        string line;
                        bool tooLong;
                        if (!TryReadLine(reader, 1024 * 1024, out line, out tooLong)) break;
                        if (tooLong)
                        {
                            writer.WriteLine(ErrorJson("BAD_REQUEST", "请求超过 1MB 上限", null));
                            break;
                        }
                        string resp = Dispatch(line, callerPid);
                        writer.WriteLine(resp);
                    }
                }
            }
            catch { }
        }

        /// <summary>Reads one line with a hard character cap so a hostile/buggy client cannot make us buffer unbounded input.</summary>
        private static bool TryReadLine(StreamReader reader, int maxChars, out string line, out bool tooLong)
        {
            line = null; tooLong = false;
            var sb = new StringBuilder();
            while (true)
            {
                int c = reader.Read();
                if (c < 0)
                {
                    if (sb.Length == 0) return false;
                    line = sb.ToString();
                    return true;
                }
                if (c == '\n')
                {
                    if (sb.Length > 0 && sb[sb.Length - 1] == '\r') sb.Length--;
                    line = sb.ToString();
                    return true;
                }
                if (sb.Length >= maxChars) { tooLong = true; line = null; return true; }
                sb.Append((char)c);
            }
        }

        private static void Log(string msg)
        {
            try { Engine.LogInfo("控制面：" + msg); } catch { }
        }

        // ---------------- policy ----------------

        private static PolicyConfig ReadPolicyFile()
        {
            try
            {
                if (File.Exists(PolicyPath))
                {
                    var p = JsonSerializer.Deserialize<PolicyConfig>(File.ReadAllText(PolicyPath));
                    if (p != null)
                    {
                        if (p.Agents == null) p.Agents = new Dictionary<string, AgentPolicy>();
                        return p;
                    }
                }
            }
            catch { }
            return new PolicyConfig();
        }

        private static void WritePolicyLocked()
        {
            Directory.CreateDirectory(ConfigStore.DataDir);
            string tmp = PolicyPath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_policy, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(tmp, PolicyPath, true);
        }

        private static void LoadPolicy()
        {
            lock (_policyLock)
            {
                _policy = ReadPolicyFile();
                try
                {
                    if (!File.Exists(PolicyPath)) WritePolicyLocked();
                }
                catch { }
            }
        }

        /// <summary>Re-reads policy.json without restarting the pod (control plane `policy reload`).</summary>
        private static PolicyConfig ReloadPolicyFromDisk()
        {
            lock (_policyLock)
            {
                _policy = ReadPolicyFile();
                return _policy;
            }
        }

        private static PolicyConfig GetPolicy()
        {
            lock (_policyLock)
            {
                // Return a shallow copy so callers never hold the lock.
                var c = new PolicyConfig
                {
                    GlobalMaxLeaseSec = _policy.GlobalMaxLeaseSec,
                    GlobalWakePerMinute = _policy.GlobalWakePerMinute,
                    MaxPendingTasksPerAgent = _policy.MaxPendingTasksPerAgent,
                    DefaultTaskTtlHours = _policy.DefaultTaskTtlHours,
                    MaxPayloadChars = _policy.MaxPayloadChars,
                    VerifyAgentCaller = _policy.VerifyAgentCaller,
                    Agents = new Dictionary<string, AgentPolicy>()
                };
                foreach (var kv in _policy.Agents)
                    c.Agents[kv.Key] = new AgentPolicy
                    {
                        AcceptTasks = kv.Value.AcceptTasks,
                        AllowWake = kv.Value.AllowWake,
                        AllowDeepFreeze = kv.Value.AllowDeepFreeze,
                        AllowWakeOthers = kv.Value.AllowWakeOthers,
                        MaxLeaseSec = kv.Value.MaxLeaseSec,
                        WakePerMinute = kv.Value.WakePerMinute,
                        TasksPerMinute = kv.Value.TasksPerMinute
                    };
                return c;
            }
        }

        private static AgentPolicy FindPolicy(PolicyConfig p, string key)
        {
            if (p != null && p.Agents != null && !string.IsNullOrEmpty(key))
            {
                foreach (var kv in p.Agents)
                    if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase)) return kv.Value;
            }
            return new AgentPolicy();
        }

        private static AgentPolicy GetAgentPolicy(string key)
        {
            lock (_policyLock) { return FindPolicy(_policy, key); }
        }

        public static bool CanDeepFreeze(string key)
        {
            try { return GetAgentPolicy(key).AllowDeepFreeze; } catch { return true; }
        }

        private static int ClampTtl(int requested, string agentKey)
        {
            var p = GetPolicy();
            var ap = FindPolicy(p, agentKey);
            int ceiling = Math.Max(5, Math.Min(p.GlobalMaxLeaseSec, ap.MaxLeaseSec));
            if (requested <= 0) requested = Math.Min(120, ceiling);
            if (requested < 5) requested = 5;
            if (requested > ceiling) requested = ceiling;
            return requested;
        }

        // ---------------- permission checks ----------------

        private static bool IsLocal(string actor)
        {
            return string.IsNullOrEmpty(actor) || actor.Equals("local", StringComparison.OrdinalIgnoreCase) || actor.Equals("user", StringComparison.OrdinalIgnoreCase);
        }

        private static string NormalizeActor(string actor)
        {
            return string.IsNullOrWhiteSpace(actor) ? "local" : actor.Trim();
        }

        private static bool ActorCanControlOthers(string actor)
        {
            if (string.IsNullOrEmpty(actor)) return false;
            lock (_policyLock)
            {
                foreach (var kv in _policy.Agents)
                    if (string.Equals(kv.Key, actor, StringComparison.OrdinalIgnoreCase) && kv.Value.AllowWakeOthers) return true;
            }
            return false;
        }

        private static void CheckPermissionOrThrow(string actor, string action, string target)
        {
            var d = CheckPermission(actor, action, target);
            if (!d.allowed) throw new ApiException("FORBIDDEN", d.reason);
        }

        private static (bool allowed, string reason) CheckPermission(string actor, string action, string target)
        {
            actor = NormalizeActor(actor);
            bool local = IsLocal(actor);
            action = (action ?? "").ToLowerInvariant();
            var p = GetPolicy();
            switch (action)
            {
                case "ping":
                case "status":
                    return (true, "只读状态查询");
                case "show":
                case "notify":
                case "shutdown":
                case "policy.set":
                case "policy.reload":
                case "mode.set":
                    return local ? (true, "本机用户") : (false, "仅本机用户可执行");
                case "wake":
                case "lease":
                case "release":
                    {
                        if (string.IsNullOrEmpty(target)) return (false, "缺少目标 Agent");
                        if (!local && !actor.Equals(target, StringComparison.OrdinalIgnoreCase) && !ActorCanControlOthers(actor))
                            return (false, "调用方无权唤醒其他 Agent");
                        var tp = FindPolicy(p, target);
                        return tp.AllowWake ? (true, local ? "本机用户可唤醒" : (actor.Equals(target, StringComparison.OrdinalIgnoreCase) ? "Agent 自身请求唤醒" : "授权控制方唤醒")) : (false, "目标策略禁止唤醒");
                    }
                case "task.add":
                    {
                        if (string.IsNullOrEmpty(target)) return (false, "缺少目标 Agent");
                        if (!local && !actor.Equals(target, StringComparison.OrdinalIgnoreCase) && !ActorCanControlOthers(actor))
                            return (false, "调用方无权向其他 Agent 派发任务");
                        var tp = FindPolicy(p, target);
                        return tp.AcceptTasks ? (true, "目标允许接收任务") : (false, "目标策略禁止接收任务");
                    }
                case "task.list":
                case "task.ack":
                    {
                        if (local) return (true, "本机用户");
                        if (!string.IsNullOrEmpty(target) && actor.Equals(target, StringComparison.OrdinalIgnoreCase)) return (true, "任务所属 Agent");
                        return (false, "仅任务所属 Agent 或本机用户可访问");
                    }
                default:
                    return (false, "未知动作（默认拒绝）");
            }
        }

        // ---------------- caller identity ----------------

        // Commands that never change state or only simulate a call: no identity proof required.
        private static readonly HashSet<string> IdentityExemptCommands = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "ping", "status", "perm.check", "policy.show" };

        /// <summary>
        /// A non-local actor is a self-declared name. When VerifyAgentCaller is on (default) the calling process
        /// must sit inside the Agent it claims to be: the client PID or one of its ancestors is a member of the
        /// claimed Agent's process group. This stops any same-user script from acting as another Agent
        /// (reading its inbox, waking it as "itself"). Local/user actors stay trusted: same user owns the pod.
        /// </summary>
        private static void VerifyCallerIdentity(string actor, int callerPid)
        {
            if (IsLocal(actor)) return;
            if (!GetPolicy().VerifyAgentCaller) return;
            if (callerPid <= 0)
                throw new ApiException("FORBIDDEN", "身份校验失败：无法确认调用方进程，非 local 调用方需经本机命名管道发起");
            var groups = Engine.GetControlGroups();
            var g = groups.FirstOrDefault(x => x.Key.Equals(actor, StringComparison.OrdinalIgnoreCase))
                 ?? groups.FirstOrDefault(x => x.Label.Equals(actor, StringComparison.OrdinalIgnoreCase));
            if (g == null)
                throw new ApiException("FORBIDDEN", "身份校验失败：调用方声明的 Agent“" + actor + "”当前不在运行，不能以它的名义调用");
            var groupPids = new HashSet<int>(g.Pids ?? new int[0]);
            var all = Native.Snapshot();
            var parentOf = new Dictionary<int, int>(all.Count);
            foreach (var p in all) parentOf[p.Pid] = p.Ppid;
            if (!CallerInAgentTree(callerPid, groupPids, pid => { int pp; return parentOf.TryGetValue(pid, out pp) ? pp : 0; }))
                throw new ApiException("FORBIDDEN", "身份校验失败：调用方进程 " + callerPid + " 不属于声明的 Agent“" + g.Key + "”。请用 --actor local（本机用户），或在 policy 中设置 VerifyAgentCaller=false");
        }

        /// <summary>
        /// Pure helper (unit-testable): true when callerPid is a member of the group or a descendant of one.
        /// Walks the parent chain with a depth cap and cycle guard.
        /// </summary>
        internal static bool CallerInAgentTree(int callerPid, ICollection<int> groupPids, Func<int, int> parentOf, int maxDepth = 12)
        {
            if (callerPid <= 0 || groupPids == null || groupPids.Count == 0) return false;
            int cur = callerPid;
            for (int depth = 0; depth < maxDepth && cur > 0; depth++)
            {
                if (groupPids.Contains(cur)) return true;
                int pp = parentOf(cur);
                if (pp <= 0 || pp == cur) return false;
                cur = pp;
            }
            return false;
        }

        // ---------------- wake rate limiting ----------------

        private static bool TryReserveWake(string target, out int retryAfterMs)
        {
            retryAfterMs = 0;
            var p = GetPolicy();
            int perAgent = Math.Max(1, FindPolicy(p, target).WakePerMinute);
            int globalMax = Math.Max(1, p.GlobalWakePerMinute);
            var now = DateTime.UtcNow;
            lock (_rateLock)
            {
                Queue<DateTime> q;
                if (!_wakeHist.TryGetValue(target, out q)) { q = new Queue<DateTime>(); _wakeHist[target] = q; }
                while (q.Count > 0 && (now - q.Peek()).TotalSeconds >= 60) q.Dequeue();
                while (_globalWakeHist.Count > 0 && (now - _globalWakeHist.Peek()).TotalSeconds >= 60) _globalWakeHist.Dequeue();
                if (q.Count >= perAgent)
                {
                    retryAfterMs = (int)Math.Ceiling(60 - (now - q.Peek()).TotalSeconds) * 1000;
                    if (retryAfterMs < 1000) retryAfterMs = 1000;
                    return false;
                }
                if (_globalWakeHist.Count >= globalMax)
                {
                    retryAfterMs = (int)Math.Ceiling(60 - (now - _globalWakeHist.Peek()).TotalSeconds) * 1000;
                    if (retryAfterMs < 1000) retryAfterMs = 1000;
                    return false;
                }
                q.Enqueue(now);
                _globalWakeHist.Enqueue(now);
                return true;
            }
        }

        // ---------------- durable task inbox ----------------

        private static void LoadTasks()
        {
            lock (_taskLock)
            {
                try
                {
                    if (File.Exists(TasksPath))
                    {
                        var list = JsonSerializer.Deserialize<List<InboxTask>>(File.ReadAllText(TasksPath));
                        if (list != null) _tasks = list;
                    }
                }
                catch { _tasks = new List<InboxTask>(); }
                RecomputePendingLocked();
            }
        }

        private static void SaveTasksLocked()
        {
            try
            {
                Directory.CreateDirectory(ConfigStore.DataDir);
                string tmp = TasksPath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(_tasks, JsonOpts));
                File.Move(tmp, TasksPath, true);
            }
            catch { }
        }

        private static void RecomputePendingLocked()
        {
            var now = DateTime.UtcNow;
            var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var t in _tasks)
            {
                if (t.Acked || t.ExpiresAt <= now) continue;
                int n;
                counts.TryGetValue(t.Agent, out n);
                counts[t.Agent] = n + 1;
            }
            // Publish a fresh dictionary atomically so lock-free readers never observe a half-cleared map.
            _pendingCounts = new ConcurrentDictionary<string, int>(counts, StringComparer.OrdinalIgnoreCase);
        }

        private static int PendingCountLocked(string agent)
        {
            var now = DateTime.UtcNow;
            return _tasks.Count(t => !t.Acked && t.ExpiresAt > now && string.Equals(t.Agent, agent, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// Expired-but-unacked tasks must stop counting as pending, otherwise a single timed-out task would
        /// block auto-host and deep-freeze forever. Called from the engine tick; internally throttled.
        /// </summary>
        public static void RefreshPendingIfDue()
        {
            var now = DateTime.UtcNow;
            if ((now - _lastPendingRefreshUtc).TotalSeconds < 5) return;
            lock (_taskLock)
            {
                now = DateTime.UtcNow;
                if ((now - _lastPendingRefreshUtc).TotalSeconds < 5) return;
                _lastPendingRefreshUtc = now;
                if (PruneTasksLocked(now) > 0) SaveTasksLocked();
                RecomputePendingLocked();
            }
        }

        private static int PruneTasksLocked(DateTime now)
        {
            // Keep the inbox bounded: drop expired/acked entries after 24h.
            return _tasks.RemoveAll(t => (!t.Acked && t.ExpiresAt <= now && (now - t.ExpiresAt).TotalHours > 24) ||
                                         (t.Acked && t.AckedAt.HasValue && (now - t.AckedAt.Value).TotalHours > 24));
        }

        /// <summary>Lock-free read used by the engine tick (never blocks the engine).</summary>
        public static int PendingCount(string agent)
        {
            if (string.IsNullOrEmpty(agent)) return 0;
            int n;
            return _pendingCounts.TryGetValue(agent, out n) ? n : 0;
        }

        private static InboxTask TaskAdd(string agentKey, string payload, string source, string taskId, int ttlSec)
        {
            lock (_taskLock)
            {
                var now = DateTime.UtcNow;
                var p = GetPolicy();
                var ap = FindPolicy(p, agentKey);

                // task intake rate limit (protect sleep stability from task floods)
                Queue<DateTime> hq;
                if (!_taskHist.TryGetValue(agentKey, out hq)) { hq = new Queue<DateTime>(); _taskHist[agentKey] = hq; }
                while (hq.Count > 0 && (now - hq.Peek()).TotalSeconds >= 60) hq.Dequeue();
                if (hq.Count >= Math.Max(1, ap.TasksPerMinute))
                {
                    int retry = (int)Math.Ceiling(60 - (now - hq.Peek()).TotalSeconds) * 1000;
                    if (retry < 1000) retry = 1000;
                    var ex = new ApiException("RATE_LIMITED", "任务提交过于频繁，请稍后重试");
                    ex.RetryAfterMs = retry;
                    throw ex;
                }

                // housekeeping: drop tasks that have been expired/acked for > 24h
                PruneTasksLocked(now);

                if (!string.IsNullOrEmpty(taskId))
                {
                    if (_tasks.Any(t => t.Id == taskId)) throw new ApiException("CONFLICT", "任务 ID 已存在：" + taskId);
                }
                else
                {
                    taskId = "t-" + now.ToString("yyyyMMddHHmmss") + "-" + Guid.NewGuid().ToString("N").Substring(0, 6);
                }

                int pending = PendingCountLocked(agentKey);
                if (pending >= Math.Max(1, p.MaxPendingTasksPerAgent))
                    throw new ApiException("QUEUE_FULL", "目标待办队列已满（上限 " + p.MaxPendingTasksPerAgent + "）");

                var t = new InboxTask
                {
                    Id = taskId,
                    Agent = agentKey,
                    Payload = payload,
                    Source = string.IsNullOrEmpty(source) ? "local" : source,
                    CreatedAt = now,
                    ExpiresAt = now.AddSeconds(ttlSec),
                    Acked = false
                };
                _tasks.Add(t);
                hq.Enqueue(now);
                SaveTasksLocked();
                RecomputePendingLocked();
                return t;
            }
        }

        // ---------------- audit ----------------

        private static void WriteAudit(string actor, string cmd, string target, bool ok, string code, string detail, int callerPid)
        {
            try
            {
                Directory.CreateDirectory(ConfigStore.DataDir);
                var fi = new FileInfo(AuditPath);
                if (fi.Exists && fi.Length > 2 * 1024 * 1024) File.Move(AuditPath, AuditPath + ".1", true);
                string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " actor=" + Flat(actor, 80) + " cmd=" + Flat(cmd, 40) + " target=" + Flat(target, 80) + " pid=" + (callerPid > 0 ? callerPid.ToString() : "-") + " ok=" + (ok ? "1" : "0") + " code=" + Flat(code, 40) + (string.IsNullOrEmpty(detail) ? "" : " " + Flat(detail, 400)) + "\n";
                File.AppendAllText(AuditPath, line, new UTF8Encoding(false));
            }
            catch { }
        }

        private static string Flat(string s, int max)
        {
            if (string.IsNullOrEmpty(s)) return "";
            s = s.Replace("\r", " ").Replace("\n", " ").Replace("\t", " ");
            return s.Length <= max ? s : s.Substring(0, max) + "…";
        }

        // ---------------- request dispatch ----------------

        private static string GetStr(JsonElement root, string name, string def = "")
        {
            JsonElement v;
            if (root.TryGetProperty(name, out v))
            {
                if (v.ValueKind == JsonValueKind.String) return v.GetString() ?? def;
                if (v.ValueKind == JsonValueKind.Number) return v.GetRawText();
                if (v.ValueKind == JsonValueKind.True) return "true";
                if (v.ValueKind == JsonValueKind.False) return "false";
            }
            return def;
        }

        private static int GetInt(JsonElement root, string name, int def)
        {
            JsonElement v;
            if (root.TryGetProperty(name, out v))
            {
                if (v.ValueKind == JsonValueKind.Number) { int n; if (v.TryGetInt32(out n)) return n; }
                if (v.ValueKind == JsonValueKind.String) { int n; if (int.TryParse(v.GetString(), out n)) return n; }
            }
            return def;
        }

        private static bool GetBool(JsonElement root, string name, bool def)
        {
            JsonElement v;
            if (root.TryGetProperty(name, out v))
            {
                if (v.ValueKind == JsonValueKind.True) return true;
                if (v.ValueKind == JsonValueKind.False) return false;
                if (v.ValueKind == JsonValueKind.String) { bool b; if (bool.TryParse(v.GetString(), out b)) return b; }
            }
            return def;
        }

        private static ControlGroupInfo FindGroup(string keyOrLabel)
        {
            if (string.IsNullOrEmpty(keyOrLabel)) return null;
            var groups = Engine.GetControlGroups();
            return groups.FirstOrDefault(g => g.Key.Equals(keyOrLabel, StringComparison.OrdinalIgnoreCase))
                ?? groups.FirstOrDefault(g => g.Label.Equals(keyOrLabel, StringComparison.OrdinalIgnoreCase));
        }

        private static string ResolveAgentKey(string nameOrLabel)
        {
            if (string.IsNullOrWhiteSpace(nameOrLabel)) throw new ApiException("BAD_REQUEST", "缺少 agent 参数");
            var g = FindGroup(nameOrLabel.Trim());
            if (g == null) throw new ApiException("AGENT_NOT_FOUND", "未找到 Agent：" + nameOrLabel);
            return g.Key;
        }

        private static string OkJson(object data)
        {
            var o = new Dictionary<string, object> { ["ok"] = true, ["code"] = "OK", ["data"] = data };
            return JsonSerializer.Serialize(o, JsonOpts);
        }

        private static string ErrorJson(string code, string message, object data)
        {
            var o = new Dictionary<string, object> { ["ok"] = false, ["code"] = code, ["error"] = message };
            if (data != null) o["data"] = data;
            return JsonSerializer.Serialize(o, JsonOpts);
        }

        // ---------------- policy helpers ----------------

        private static object PolicyShowObject(string agent)
        {
            var p = GetPolicy();
            if (!string.IsNullOrWhiteSpace(agent))
            {
                return new
                {
                    agent = agent,
                    policy = FindPolicy(p, agent),
                    globalMaxLeaseSec = p.GlobalMaxLeaseSec,
                    globalWakePerMinute = p.GlobalWakePerMinute,
                    maxPendingTasksPerAgent = p.MaxPendingTasksPerAgent,
                    defaultTaskTtlHours = p.DefaultTaskTtlHours,
                    maxPayloadChars = p.MaxPayloadChars,
                    verifyAgentCaller = p.VerifyAgentCaller
                };
            }
            return new
            {
                globalMaxLeaseSec = p.GlobalMaxLeaseSec,
                globalWakePerMinute = p.GlobalWakePerMinute,
                maxPendingTasksPerAgent = p.MaxPendingTasksPerAgent,
                defaultTaskTtlHours = p.DefaultTaskTtlHours,
                maxPayloadChars = p.MaxPayloadChars,
                verifyAgentCaller = p.VerifyAgentCaller,
                agents = p.Agents
            };
        }

        private static string NormalizePolicyAgentKey(string raw)
        {
            string t = (raw ?? "").Trim();
            try { var g = FindGroup(t); if (g != null) t = g.Key; } catch { }
            return t;
        }

        private static int PolicyInt(JsonElement v, string name, int min, int max)
        {
            int n;
            if (v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out n))
                throw new ApiException("BAD_REQUEST", name + " 必须是整数");
            if (n < min || n > max)
                throw new ApiException("BAD_REQUEST", name + " 超出允许范围 " + min + "~" + max);
            return n;
        }

        private static bool PolicyBool(JsonElement v, string name)
        {
            if (v.ValueKind == JsonValueKind.True) return true;
            if (v.ValueKind == JsonValueKind.False) return false;
            throw new ApiException("BAD_REQUEST", name + " 必须是 true 或 false");
        }

        private static string NormalizeModeArg(string raw)
        {
            switch ((raw ?? "").Trim().ToLowerInvariant())
            {
                case "normal": return "Normal";
                case "eco": return "Eco";
                case "ecoqos": return "EcoQos";
                case "frozen": return "Frozen";
                default: throw new ApiException("BAD_REQUEST", "mode 只能是 Normal / Eco / EcoQos / Frozen");
            }
        }

        /// <summary>
        /// Validates the whole `set` object first (all-or-nothing) and only then applies + persists it,
        /// so a typo in one key never leaves the live policy half-updated.
        /// </summary>
        private static Dictionary<string, object> ApplyPolicySet(JsonElement root, string rawAgent)
        {
            JsonElement setEl;
            if (!root.TryGetProperty("set", out setEl) || setEl.ValueKind != JsonValueKind.Object)
                throw new ApiException("BAD_REQUEST", "缺少 set 对象");
            string agentKey = string.IsNullOrWhiteSpace(rawAgent) ? null : NormalizePolicyAgentKey(rawAgent);
            bool global = agentKey == null;

            var parsed = new List<KeyValuePair<string, object>>();
            foreach (var prop in setEl.EnumerateObject())
            {
                string k = prop.Name.ToLowerInvariant();
                if (global)
                {
                    switch (k)
                    {
                        case "globalmaxleasesec": parsed.Add(new KeyValuePair<string, object>("globalMaxLeaseSec", PolicyInt(prop.Value, prop.Name, 5, 3600))); break;
                        case "globalwakeperminute": parsed.Add(new KeyValuePair<string, object>("globalWakePerMinute", PolicyInt(prop.Value, prop.Name, 1, 600))); break;
                        case "maxpendingtasksperagent": parsed.Add(new KeyValuePair<string, object>("maxPendingTasksPerAgent", PolicyInt(prop.Value, prop.Name, 1, 10000))); break;
                        case "defaulttaskttlhours": parsed.Add(new KeyValuePair<string, object>("defaultTaskTtlHours", PolicyInt(prop.Value, prop.Name, 1, 168))); break;
                        case "maxpayloadchars": parsed.Add(new KeyValuePair<string, object>("maxPayloadChars", PolicyInt(prop.Value, prop.Name, 1, 100000))); break;
                        case "verifyagentcaller": parsed.Add(new KeyValuePair<string, object>("verifyAgentCaller", PolicyBool(prop.Value, prop.Name))); break;
                        default: throw new ApiException("BAD_REQUEST", "未知全局策略项：" + prop.Name);
                    }
                }
                else
                {
                    switch (k)
                    {
                        case "accepttasks": parsed.Add(new KeyValuePair<string, object>("acceptTasks", PolicyBool(prop.Value, prop.Name))); break;
                        case "allowwake": parsed.Add(new KeyValuePair<string, object>("allowWake", PolicyBool(prop.Value, prop.Name))); break;
                        case "allowdeepfreeze": parsed.Add(new KeyValuePair<string, object>("allowDeepFreeze", PolicyBool(prop.Value, prop.Name))); break;
                        case "allowwakeothers": parsed.Add(new KeyValuePair<string, object>("allowWakeOthers", PolicyBool(prop.Value, prop.Name))); break;
                        case "maxleasesec": parsed.Add(new KeyValuePair<string, object>("maxLeaseSec", PolicyInt(prop.Value, prop.Name, 5, 3600))); break;
                        case "wakeperminute": parsed.Add(new KeyValuePair<string, object>("wakePerMinute", PolicyInt(prop.Value, prop.Name, 1, 600))); break;
                        case "tasksperminute": parsed.Add(new KeyValuePair<string, object>("tasksPerMinute", PolicyInt(prop.Value, prop.Name, 1, 6000))); break;
                        default: throw new ApiException("BAD_REQUEST", "未知 Agent 策略项：" + prop.Name);
                    }
                }
            }
            if (parsed.Count == 0) throw new ApiException("BAD_REQUEST", "set 不能为空");

            var changes = new Dictionary<string, object>();
            lock (_policyLock)
            {
                if (_policy.Agents == null) _policy.Agents = new Dictionary<string, AgentPolicy>();
                if (global)
                {
                    foreach (var kv in parsed)
                    {
                        var v = kv.Value;
                        switch (kv.Key)
                        {
                            case "globalMaxLeaseSec": _policy.GlobalMaxLeaseSec = (int)v; break;
                            case "globalWakePerMinute": _policy.GlobalWakePerMinute = (int)v; break;
                            case "maxPendingTasksPerAgent": _policy.MaxPendingTasksPerAgent = (int)v; break;
                            case "defaultTaskTtlHours": _policy.DefaultTaskTtlHours = (int)v; break;
                            case "maxPayloadChars": _policy.MaxPayloadChars = (int)v; break;
                            case "verifyAgentCaller": _policy.VerifyAgentCaller = (bool)v; break;
                        }
                        changes[kv.Key] = v;
                    }
                }
                else
                {
                    AgentPolicy ap = null;
                    foreach (var kv in _policy.Agents)
                        if (string.Equals(kv.Key, agentKey, StringComparison.OrdinalIgnoreCase)) { ap = kv.Value; agentKey = kv.Key; break; }
                    if (ap == null)
                    {
                        ap = new AgentPolicy();
                        _policy.Agents[agentKey] = ap;
                    }
                    foreach (var kv in parsed)
                    {
                        var v = kv.Value;
                        switch (kv.Key)
                        {
                            case "acceptTasks": ap.AcceptTasks = (bool)v; break;
                            case "allowWake": ap.AllowWake = (bool)v; break;
                            case "allowDeepFreeze": ap.AllowDeepFreeze = (bool)v; break;
                            case "allowWakeOthers": ap.AllowWakeOthers = (bool)v; break;
                            case "maxLeaseSec": ap.MaxLeaseSec = (int)v; break;
                            case "wakePerMinute": ap.WakePerMinute = (int)v; break;
                            case "tasksPerMinute": ap.TasksPerMinute = (int)v; break;
                        }
                        changes[kv.Key] = v;
                    }
                }
                try { WritePolicyLocked(); }
                catch (Exception ex) { throw new ApiException("IO_ERROR", "策略已在内存生效但写盘失败：" + ex.Message); }
            }
            return changes;
        }

        internal static string Dispatch(string line, int callerPid = 0)
        {
            string cmd = "unknown", actor = "local", target = "";
            bool audit = false, ok = false;
            string code = "OK", detail = "";
            try
            {
                using (var doc = JsonDocument.Parse(line))
                {
                    var root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object) throw new ApiException("BAD_REQUEST", "请求必须是 JSON 对象");
                    cmd = GetStr(root, "cmd").ToLowerInvariant();
                    actor = NormalizeActor(GetStr(root, "actor"));
                    // Non-local actors are verified against the OS-reported caller process before any dispatch.
                    // Any such call is audited (even a rejected identity attempt must leave a trail).
                    if (!IsLocal(actor) && !IdentityExemptCommands.Contains(cmd)) { audit = true; VerifyCallerIdentity(actor, callerPid); }
                    switch (cmd)
                    {
                        case "ping":
                            return OkJson(new { pong = true, pid = Environment.ProcessId, version = Version, pipe = PipeName, dataDir = ConfigStore.DataDir });

                        case "status":
                            {
                                string want = GetStr(root, "agent");
                                var groups = Engine.GetControlGroups();
                                IEnumerable<ControlGroupInfo> sel = groups;
                                if (!string.IsNullOrWhiteSpace(want))
                                {
                                    sel = groups.Where(g => g.Key.Equals(want, StringComparison.OrdinalIgnoreCase) || g.Label.Equals(want, StringComparison.OrdinalIgnoreCase)).ToList();
                                    if (!sel.Any()) throw new ApiException("AGENT_NOT_FOUND", "未找到 Agent：" + want);
                                }
                                var list = sel.Select(g => new
                                {
                                    key = g.Key,
                                    label = g.Label,
                                    kind = g.Kind,
                                    mode = g.Mode,
                                    managed = g.Managed,
                                    procCount = g.ProcCount,
                                    cpuCores = Math.Round(g.CpuCores, 3),
                                    ramMb = Math.Round(g.RamMb, 1),
                                    protectedUi = g.IsProtectedUi,
                                    leaseRemainingSec = Math.Round(g.LeaseRemainingSec, 1),
                                    leaseActor = g.LeaseActor,
                                    pendingTasks = PendingCount(g.Key),
                                    note = g.Note
                                }).ToList();
                                var snap = Engine.Current;
                                var cfg = Engine.Config;
                                return OkJson(new
                                {
                                    time = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                                    podPid = Environment.ProcessId,
                                    version = Version,
                                    autoHostEnabled = cfg != null && cfg.AutoHostEnabled,
                                    idleMinutes = cfg != null ? cfg.IdleMinutes : 0,
                                    defaultAutoMode = cfg != null ? cfg.DefaultAutoMode : "",
                                    totalAgentProcs = snap != null ? snap.TotalAgentProcs : 0,
                                    limitedCount = snap != null ? snap.LimitedCount : 0,
                                    managedCount = snap != null ? snap.ManagedCount : 0,
                                    agents = list
                                });
                            }

                        case "wake":
                        case "lease":
                            {
                                audit = true;
                                target = ResolveAgentKey(GetStr(root, "agent"));
                                CheckPermissionOrThrow(actor, "wake", target);
                                int ttl = ClampTtl(GetInt(root, "ttlSec", 0), target);
                                var cg = FindGroup(target);
                                bool needWake = cg != null && !cg.IsProtectedUi && (cg.Mode != "Normal" || cg.LeaseRemainingSec <= 0);
                                int retry;
                                if (needWake && !TryReserveWake(target, out retry))
                                {
                                    code = "RATE_LIMITED";
                                    detail = "retryAfterMs=" + retry;
                                    var ex = new ApiException("RATE_LIMITED", "唤醒过于频繁，请 " + Math.Ceiling(retry / 1000.0) + " 秒后重试");
                                    ex.RetryAfterMs = retry;
                                    throw ex;
                                }
                                var res = Engine.RequestWake(target, ttl, actor, GetStr(root, "reason"));
                                if (res == null) throw new ApiException("AGENT_NOT_FOUND", "未找到 Agent：" + target);
                                ok = true;
                                detail = "ttl=" + ttl + " wasLimited=" + res.WasLimited;
                                return OkJson(new
                                {
                                    agent = res.Key,
                                    label = res.Label,
                                    protectedUi = res.ProtectedUi,
                                    wasLimited = res.WasLimited,
                                    modeBefore = res.ModeBefore,
                                    modeAfter = res.ModeAfter,
                                    leaseSeconds = Math.Round(res.LeaseSeconds, 1),
                                    leaseUntil = res.LeaseUntil.ToString("o")
                                });
                            }

                        case "release":
                            {
                                audit = true;
                                target = ResolveAgentKey(GetStr(root, "agent"));
                                CheckPermissionOrThrow(actor, "release", target);
                                bool released = Engine.ReleaseLease(target, actor);
                                ok = true;
                                return OkJson(new { agent = target, released = released });
                            }

                        case "mode.set":
                            {
                                audit = true;
                                target = ResolveAgentKey(GetStr(root, "agent"));
                                CheckPermissionOrThrow(actor, "mode.set", target);
                                string mode = NormalizeModeArg(GetStr(root, "mode"));
                                var res = Engine.SetModeByControl(target, mode);
                                if (res == null) throw new ApiException("AGENT_NOT_FOUND", "未找到 Agent：" + target);
                                ok = true;
                                detail = "mode=" + mode + " applied=" + res.Applied + (res.BlockedReason != null ? " blocked=" + res.BlockedReason : "");
                                return OkJson(new
                                {
                                    agent = res.Key,
                                    label = res.Label,
                                    requestedMode = mode,
                                    modeBefore = res.ModeBefore,
                                    modeAfter = res.ModeAfter,
                                    applied = res.Applied,
                                    blocked = !res.Applied,
                                    blockedReason = res.BlockedReason
                                });
                            }

                        case "task.add":
                            {
                                audit = true;
                                target = ResolveAgentKey(GetStr(root, "agent"));
                                CheckPermissionOrThrow(actor, "task.add", target);
                                string payload = GetStr(root, "payload");
                                var p = GetPolicy();
                                if (string.IsNullOrEmpty(payload)) throw new ApiException("BAD_REQUEST", "payload 不能为空");
                                if (payload.Length > Math.Max(1, p.MaxPayloadChars)) throw new ApiException("BAD_REQUEST", "payload 超过上限 " + p.MaxPayloadChars + " 字符");
                                int ttlSec = GetInt(root, "ttlSec", 0);
                                if (ttlSec <= 0) ttlSec = Math.Max(1, p.DefaultTaskTtlHours) * 3600;
                                if (ttlSec < 60) ttlSec = 60;
                                if (ttlSec > 7 * 86400) ttlSec = 7 * 86400;
                                string taskId = GetStr(root, "id");
                                var task = TaskAdd(target, payload, GetStr(root, "source"), taskId, ttlSec);

                                // Wake after the inbox write; a wake that is rate-limited never loses the task.
                                bool woke = false, wasLimited = false, wakeDenied = false;
                                string denyReason = null; int retryAfter = 0; double leaseSec = 0;
                                var tp = GetAgentPolicy(target);
                                var cg = FindGroup(target);
                                bool needWake = cg != null && !cg.IsProtectedUi && (cg.Mode != "Normal" || cg.LeaseRemainingSec <= 0);
                                if (!tp.AllowWake) denyReason = "POLICY_NO_WAKE";
                                else if (needWake && !TryReserveWake(target, out retryAfter)) denyReason = "RATE_LIMITED";
                                else
                                {
                                    int lease = Math.Min(Math.Max(Engine.Config.TaskWakeLeaseSec, 5), ClampTtl(0, target));
                                    var wres = Engine.RequestWake(target, lease, actor, "任务入队:" + task.Id);
                                    if (wres != null) { woke = true; wasLimited = wres.WasLimited; leaseSec = wres.LeaseSeconds; }
                                }
                                if (!string.IsNullOrEmpty(denyReason)) wakeDenied = true;
                                ok = true;
                                detail = "task=" + task.Id + " wakeDenied=" + (denyReason ?? "none");
                                return OkJson(new
                                {
                                    taskId = task.Id,
                                    agent = target,
                                    queued = true,
                                    expiresAt = task.ExpiresAt.ToString("o"),
                                    woke = woke,
                                    wasLimited = wasLimited,
                                    wakeDenied = wakeDenied,
                                    wakeDenyReason = denyReason,
                                    retryAfterMs = retryAfter,
                                    leaseSeconds = Math.Round(leaseSec, 1),
                                    pending = PendingCount(target)
                                });
                            }

                        case "task.list":
                            {
                                target = ResolveAgentKey(GetStr(root, "agent"));
                                CheckPermissionOrThrow(actor, "task.list", target);
                                bool all = GetBool(root, "all", false);
                                int limit = GetInt(root, "limit", 50);
                                if (limit <= 0 || limit > 200) limit = 50;
                                List<InboxTask> res;
                                lock (_taskLock)
                                {
                                    var now = DateTime.UtcNow;
                                    IEnumerable<InboxTask> q = _tasks.Where(t => string.Equals(t.Agent, target, StringComparison.OrdinalIgnoreCase));
                                    if (!all) q = q.Where(t => !t.Acked && t.ExpiresAt > now);
                                    res = q.OrderBy(t => t.CreatedAt).Take(limit).ToList();
                                }
                                return OkJson(new
                                {
                                    agent = target,
                                    count = res.Count,
                                    tasks = res.Select(t => new
                                    {
                                        id = t.Id,
                                        payload = t.Payload,
                                        source = t.Source,
                                        createdAt = t.CreatedAt.ToString("o"),
                                        expiresAt = t.ExpiresAt.ToString("o"),
                                        acked = t.Acked
                                    }).ToList()
                                });
                            }

                        case "task.ack":
                            {
                                audit = true;
                                target = ResolveAgentKey(GetStr(root, "agent"));
                                CheckPermissionOrThrow(actor, "task.ack", target);
                                string id = GetStr(root, "id");
                                if (string.IsNullOrWhiteSpace(id)) throw new ApiException("BAD_REQUEST", "缺少任务 id");
                                lock (_taskLock)
                                {
                                    var t = _tasks.FirstOrDefault(x => x.Id == id && string.Equals(x.Agent, target, StringComparison.OrdinalIgnoreCase));
                                    if (t == null) throw new ApiException("NOT_FOUND", "未找到任务：" + id);
                                    if (!t.Acked)
                                    {
                                        t.Acked = true;
                                        t.AckedAt = DateTime.UtcNow;
                                        SaveTasksLocked();
                                        RecomputePendingLocked();
                                    }
                                }
                                ok = true;
                                detail = "task=" + id;
                                return OkJson(new { agent = target, id = id, acked = true, pending = PendingCount(target) });
                            }

                        case "perm.check":
                            {
                                audit = true;
                                string act = GetStr(root, "action").ToLowerInvariant();
                                if (string.IsNullOrEmpty(act)) throw new ApiException("BAD_REQUEST", "缺少 action");
                                string tgt = GetStr(root, "target");
                                string tkey = tgt;
                                bool allowed; string reason;
                                if (!string.IsNullOrEmpty(tgt))
                                {
                                    var g = FindGroup(tgt);
                                    if (g != null) tkey = g.Key;
                                    bool needsTarget = act == "wake" || act == "lease" || act == "release" || act == "task.add" || act == "task.list" || act == "task.ack";
                                    if (needsTarget && g == null) { allowed = false; reason = "目标 Agent 不存在：" + tgt; target = tgt; ok = true; return OkJson(new { allowed = allowed, reason = reason, actor = actor, action = act, target = target }); }
                                }
                                target = tkey ?? "";
                                var d = CheckPermission(actor, act, tkey ?? "");
                                allowed = d.allowed; reason = d.reason;
                                ok = true;
                                detail = "action=" + act + " allowed=" + allowed;
                                return OkJson(new { allowed = allowed, reason = reason, actor = actor, action = act, target = target });
                            }

                        case "policy.show":
                            return OkJson(PolicyShowObject(GetStr(root, "agent")));

                        case "policy.set":
                            {
                                audit = true;
                                string rawAgent = GetStr(root, "agent");
                                target = string.IsNullOrWhiteSpace(rawAgent) ? "" : NormalizePolicyAgentKey(rawAgent);
                                CheckPermissionOrThrow(actor, "policy.set", target);
                                var changes = ApplyPolicySet(root, rawAgent);
                                bool global = string.IsNullOrWhiteSpace(rawAgent);
                                ok = true;
                                detail = "scope=" + (global ? "global" : "agent:" + target) + " " + string.Join(" ", changes.Select(kv => kv.Key + "=" + kv.Value));
                                return OkJson(new
                                {
                                    scope = global ? "global" : "agent",
                                    agent = global ? null : target,
                                    changed = changes,
                                    policy = PolicyShowObject(global ? "" : target)
                                });
                            }

                        case "policy.reload":
                            {
                                audit = true;
                                CheckPermissionOrThrow(actor, "policy.reload", "");
                                ReloadPolicyFromDisk();
                                ok = true;
                                return OkJson(new { reloaded = true, policy = PolicyShowObject("") });
                            }

                        case "notify":
                            {
                                audit = true;
                                if (!IsLocal(actor)) throw new ApiException("FORBIDDEN", "仅本机用户可发送通知");
                                string title = GetStr(root, "title");
                                string message = GetStr(root, "message");
                                if (string.IsNullOrWhiteSpace(message)) throw new ApiException("BAD_REQUEST", "缺少 message");
                                if (string.IsNullOrWhiteSpace(title)) title = "Agent 休眠舱";
                                var cb = _onNotify;
                                if (cb == null) throw new ApiException("UNAVAILABLE", "通知通道未就绪");
                                try { cb(title, message); } catch { }
                                ok = true;
                                return OkJson(new { notified = true, title = title });
                            }

                        case "show":
                            {
                                audit = true;
                                if (!IsLocal(actor)) throw new ApiException("FORBIDDEN", "仅本机用户可打开面板");
                                var cb = _onShow;
                                if (cb == null) throw new ApiException("UNAVAILABLE", "窗口尚未就绪");
                                cb();
                                ok = true;
                                return OkJson(new { shown = true });
                            }

                        case "shutdown":
                            {
                                audit = true;
                                if (!IsLocal(actor)) throw new ApiException("FORBIDDEN", "仅本机用户可退出休眠舱");
                                var cb = _onShutdown;
                                if (cb != null)
                                {
                                    new Thread(() => { Thread.Sleep(300); try { cb(); } catch { } }) { IsBackground = true }.Start();
                                }
                                ok = true;
                                return OkJson(new { shuttingDown = true });
                            }

                        default:
                            throw new ApiException("UNKNOWN_COMMAND", "未知命令：" + cmd);
                    }
                }
            }
            catch (ApiException ex)
            {
                code = ex.Code;
                ok = false;
                detail = ex.Message;
                object data = ex.RetryAfterMs > 0 ? (object)new { retryAfterMs = ex.RetryAfterMs } : null;
                return ErrorJson(ex.Code, ex.Message, data);
            }
            catch (JsonException)
            {
                code = "BAD_REQUEST";
                return ErrorJson("BAD_REQUEST", "请求不是合法 JSON", null);
            }
            catch (Exception ex)
            {
                code = "INTERNAL";
                detail = ex.Message;
                return ErrorJson("INTERNAL", "内部控制面错误：" + ex.Message, null);
            }
            finally
            {
                if (audit) WriteAudit(actor, cmd, target, ok, code, detail, callerPid);
            }
        }

        // ---------------- CLI client ----------------

        private static string SendRequest(object req, int timeoutMs)
        {
            using (var client = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.CurrentUserOnly))
            {
                client.Connect(timeoutMs);
                string json = JsonSerializer.Serialize(req, JsonOpts);
                using (var writer = new StreamWriter(client, new UTF8Encoding(false), 4096, true) { AutoFlush = true })
                using (var reader = new StreamReader(client, new UTF8Encoding(false), false, 4096, true))
                {
                    writer.WriteLine(json);
                    var task = reader.ReadLineAsync();
                    if (!task.Wait(10000)) throw new TimeoutException("控制面响应超时");
                    return task.Result;
                }
            }
        }

        private static string Opt(Dictionary<string, string> o, string k)
        {
            string v;
            return o.TryGetValue(k, out v) ? v : null;
        }

        public static int RunCli(string[] args)
        {
            CliConsole.Ensure();
            bool asJson = args.Any(a => a == "--json");
            if (args.Length == 0 || args[0] == "help" || args[0] == "--help" || args[0] == "-h")
            {
                Console.WriteLine(HelpText);
                return 0;
            }

            string cmd = args[0].ToLowerInvariant();
            var opts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var pos = new List<string>();
            for (int i = 1; i < args.Length; i++)
            {
                string a = args[i];
                if (a == "--json") continue;
                if (a.StartsWith("--"))
                {
                    string key = a.Substring(2);
                    string val = "true";
                    if (i + 1 < args.Length && !args[i + 1].StartsWith("--")) val = args[++i];
                    opts[key] = val;
                }
                else pos.Add(a);
            }

            var req = new Dictionary<string, object>();
            string envActor = (Environment.GetEnvironmentVariable("AGENTSLEEPPOD_ACTOR") ?? "").Trim();
            req["actor"] = Opt(opts, "actor") ?? (envActor.Length > 0 ? envActor : "local");

            int ttlSec;
            if (opts.TryGetValue("ttl", out var ttlStr))
            {
                if (!int.TryParse(ttlStr, out ttlSec)) { FailCli("--ttl 必须是整数（秒）", asJson); return 1; }
                req["ttlSec"] = ttlSec;
            }

            switch (cmd)
            {
                case "ping":
                    req["cmd"] = "ping";
                    break;
                case "status":
                    req["cmd"] = "status";
                    {
                        string ag = Opt(opts, "agent") ?? (pos.Count > 0 ? pos[0] : null);
                        if (!string.IsNullOrEmpty(ag)) req["agent"] = ag;
                    }
                    break;
                case "wake":
                case "lease":
                    req["cmd"] = "wake";
                    {
                        string ag = Opt(opts, "agent") ?? (pos.Count > 0 ? pos[0] : null);
                        if (string.IsNullOrEmpty(ag)) { FailCli("用法：ctl wake <agent> [--ttl 秒] [--reason 原因]", asJson); return 1; }
                        req["agent"] = ag;
                        req["reason"] = Opt(opts, "reason") ?? "cli";
                    }
                    break;
                case "release":
                    req["cmd"] = "release";
                    {
                        string ag = Opt(opts, "agent") ?? (pos.Count > 0 ? pos[0] : null);
                        if (string.IsNullOrEmpty(ag)) { FailCli("用法：ctl release <agent>", asJson); return 1; }
                        req["agent"] = ag;
                    }
                    break;
                case "task":
                    {
                        if (pos.Count == 0) { FailCli("用法：ctl task <add|list|ack> ...", asJson); return 1; }
                        string sub = pos[0].ToLowerInvariant();
                        if (sub == "add")
                        {
                            req["cmd"] = "task.add";
                            string ag = Opt(opts, "agent") ?? (pos.Count > 1 ? pos[1] : null);
                            string payload = Opt(opts, "payload");
                            if (string.IsNullOrEmpty(ag) || string.IsNullOrEmpty(payload)) { FailCli("用法：ctl task add <agent> --payload \"任务内容\" [--ttl 秒] [--id ID] [--source 来源]", asJson); return 1; }
                            req["agent"] = ag;
                            req["payload"] = payload;
                            if (opts.ContainsKey("id")) req["id"] = Opt(opts, "id");
                            if (opts.ContainsKey("source")) req["source"] = Opt(opts, "source");
                        }
                        else if (sub == "list")
                        {
                            req["cmd"] = "task.list";
                            string ag = Opt(opts, "agent") ?? (pos.Count > 1 ? pos[1] : null);
                            if (string.IsNullOrEmpty(ag)) { FailCli("用法：ctl task list <agent> [--all] [--limit N]", asJson); return 1; }
                            req["agent"] = ag;
                            if (opts.ContainsKey("all")) req["all"] = true;
                            int lim;
                            if (opts.TryGetValue("limit", out var limStr) && int.TryParse(limStr, out lim)) req["limit"] = lim;
                        }
                        else if (sub == "ack")
                        {
                            req["cmd"] = "task.ack";
                            string ag = Opt(opts, "agent") ?? (pos.Count > 1 ? pos[1] : null);
                            string id = Opt(opts, "id") ?? (pos.Count > 2 ? pos[2] : null);
                            if (string.IsNullOrEmpty(ag) || string.IsNullOrEmpty(id)) { FailCli("用法：ctl task ack <agent> <任务ID>", asJson); return 1; }
                            req["agent"] = ag;
                            req["id"] = id;
                        }
                        else { FailCli("未知 task 子命令：" + sub, asJson); return 1; }
                    }
                    break;
                case "perm":
                    {
                        string sub = pos.Count > 0 ? pos[0].ToLowerInvariant() : "";
                        if (sub != "check") { FailCli("用法：ctl perm check --actor 调用方 --action 动作 --target 目标", asJson); return 1; }
                        req["cmd"] = "perm.check";
                        string act = Opt(opts, "action");
                        if (string.IsNullOrEmpty(act)) { FailCli("缺少 --action", asJson); return 1; }
                        req["action"] = act;
                        if (opts.ContainsKey("target")) req["target"] = Opt(opts, "target");
                    }
                    break;
                case "policy":
                    {
                        string sub = pos.Count > 0 ? pos[0].ToLowerInvariant() : "";
                        if (sub == "show")
                        {
                            req["cmd"] = "policy.show";
                            if (opts.ContainsKey("agent")) req["agent"] = Opt(opts, "agent");
                        }
                        else if (sub == "reload")
                        {
                            req["cmd"] = "policy.reload";
                        }
                        else if (sub == "set")
                        {
                            req["cmd"] = "policy.set";
                            string ag = Opt(opts, "agent");
                            if (!string.IsNullOrEmpty(ag)) req["agent"] = ag;
                            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                            {
                                ["global-max-lease"] = "globalMaxLeaseSec",
                                ["global-wake-per-minute"] = "globalWakePerMinute",
                                ["max-pending"] = "maxPendingTasksPerAgent",
                                ["default-ttl-hours"] = "defaultTaskTtlHours",
                                ["max-payload-chars"] = "maxPayloadChars",
                                ["verify-agent-caller"] = "verifyAgentCaller",
                                ["accept-tasks"] = "acceptTasks",
                                ["allow-wake"] = "allowWake",
                                ["allow-deep-freeze"] = "allowDeepFreeze",
                                ["allow-wake-others"] = "allowWakeOthers",
                                ["max-lease"] = "maxLeaseSec",
                                ["wake-per-minute"] = "wakePerMinute",
                                ["tasks-per-minute"] = "tasksPerMinute"
                            };
                            var set = new Dictionary<string, object>();
                            foreach (var kv in opts)
                            {
                                if (string.Equals(kv.Key, "actor", StringComparison.OrdinalIgnoreCase)) continue;
                                if (string.Equals(kv.Key, "agent", StringComparison.OrdinalIgnoreCase)) continue;
                                string field;
                                if (!map.TryGetValue(kv.Key, out field)) { FailCli("未知策略项：--" + kv.Key + "（运行 ctl help 查看可用项）", asJson); return 1; }
                                bool bv; int iv;
                                if (bool.TryParse(kv.Value, out bv)) set[field] = bv;
                                else if (int.TryParse(kv.Value, out iv)) set[field] = iv;
                                else { FailCli("策略项 --" + kv.Key + " 的值必须是整数或 true/false", asJson); return 1; }
                            }
                            if (set.Count == 0) { FailCli("用法：ctl policy set [--agent 名称] --项 值 ...（可用项见 ctl help）", asJson); return 1; }
                            req["set"] = set;
                        }
                        else { FailCli("用法：ctl policy show [--agent 名称] | ctl policy reload | ctl policy set [--agent 名称] --项 值 ...", asJson); return 1; }
                    }
                    break;
                case "mode":
                    {
                        string sub = pos.Count > 0 ? pos[0].ToLowerInvariant() : "";
                        if (sub != "set") { FailCli("用法：ctl mode set <agent> <Normal|Eco|EcoQos|Frozen>", asJson); return 1; }
                        string ag = Opt(opts, "agent") ?? (pos.Count > 1 ? pos[1] : null);
                        string md = Opt(opts, "mode") ?? (pos.Count > 2 ? pos[2] : null);
                        if (string.IsNullOrEmpty(ag) || string.IsNullOrEmpty(md)) { FailCli("用法：ctl mode set <agent> <Normal|Eco|EcoQos|Frozen>", asJson); return 1; }
                        req["cmd"] = "mode.set";
                        req["agent"] = ag;
                        req["mode"] = md;
                    }
                    break;
                case "notify":
                    {
                        req["cmd"] = "notify";
                        req["title"] = Opt(opts, "title") ?? "Agent 休眠舱";
                        if (!opts.ContainsKey("message")) { FailCli("用法：ctl notify --message \"内容\" [--title 标题]", asJson); return 1; }
                        req["message"] = Opt(opts, "message");
                    }
                    break;
                case "show":
                    req["cmd"] = "show";
                    break;
                case "shutdown":
                    req["cmd"] = "shutdown";
                    break;
                default:
                    FailCli("未知命令：" + cmd + "（运行 ctl help 查看用法）", asJson);
                    return 1;
            }

            string resp;
            try { resp = SendRequest(req, 1500); }
            catch (Exception)
            {
                if (asJson) Console.WriteLine("{\"ok\":false,\"code\":\"POD_NOT_RUNNING\",\"error\":\"休眠舱未运行或控制面未就绪\"}");
                else Console.Error.WriteLine("错误[POD_NOT_RUNNING] 休眠舱未运行或控制面未就绪（请先启动 AgentSleepPod）");
                return 2;
            }

            if (string.IsNullOrEmpty(resp))
            {
                if (asJson) Console.WriteLine("{\"ok\":false,\"code\":\"EMPTY_RESPONSE\",\"error\":\"控制面无响应\"}");
                else Console.Error.WriteLine("错误[EMPTY_RESPONSE] 休眠舱控制面无响应");
                return 2;
            }

            if (asJson) { Console.WriteLine(resp); return ResponseOk(resp) ? 0 : 1; }
            return PrintHuman(cmd, pos, resp);
        }

        private static bool ResponseOk(string resp)
        {
            try { using (var doc = JsonDocument.Parse(resp)) { JsonElement v; return doc.RootElement.TryGetProperty("ok", out v) && v.ValueKind == JsonValueKind.True; } }
            catch { return false; }
        }

        private static void FailCli(string msg, bool asJson)
        {
            if (asJson) Console.WriteLine(JsonSerializer.Serialize(new Dictionary<string, object> { ["ok"] = false, ["code"] = "CLI_USAGE", ["error"] = msg }, JsonOpts));
            else Console.Error.WriteLine("错误[CLI_USAGE] " + msg);
        }

        private static string JStr(JsonElement e, string name, string def = "")
        {
            JsonElement v;
            if (e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out v))
            {
                if (v.ValueKind == JsonValueKind.String) return v.GetString() ?? def;
                if (v.ValueKind == JsonValueKind.Number) return v.GetRawText();
                if (v.ValueKind == JsonValueKind.True) return "true";
                if (v.ValueKind == JsonValueKind.False) return "false";
            }
            return def;
        }

        private static string Shorten(string s, int max)
        {
            if (string.IsNullOrEmpty(s)) return "";
            s = s.Replace("\r", " ").Replace("\n", " ");
            return s.Length <= max ? s : s.Substring(0, max) + "…";
        }

        private static int PrintHuman(string cmd, List<string> pos, string resp)
        {
            try
            {
                using (var doc = JsonDocument.Parse(resp))
                {
                    var root = doc.RootElement;
                    bool ok = root.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True;
                    if (!ok)
                    {
                        string code = JStr(root, "code", "ERROR");
                        string err = JStr(root, "error", "未知错误");
                        string extra = "";
                        JsonElement d;
                        if (root.TryGetProperty("data", out d) && d.ValueKind == JsonValueKind.Object)
                        {
                            string r = JStr(d, "retryAfterMs");
                            if (!string.IsNullOrEmpty(r)) extra = "（" + Math.Ceiling(double.Parse(r) / 1000.0) + " 秒后可重试）";
                        }
                        Console.Error.WriteLine("错误[" + code + "] " + err + extra);
                        return 1;
                    }
                    JsonElement data = root.GetProperty("data");
                    switch (cmd)
                    {
                        case "ping":
                            Console.WriteLine("pong · pid=" + JStr(data, "pid") + " · 版本 " + JStr(data, "version") + " · 管道 " + JStr(data, "pipe"));
                            break;
                        case "status":
                            {
                                Console.WriteLine("Agent 休眠舱 v" + JStr(data, "version") + " 运行中 · pid=" + JStr(data, "podPid") + " · 自动托管" + (JStr(data, "autoHostEnabled") == "true" ? "开启" : "关闭") + " · 限制 " + JStr(data, "limitedCount") + " 项 · 纳管 " + JStr(data, "managedCount") + " 项");
                                JsonElement agents;
                                if (data.TryGetProperty("agents", out agents) && agents.ValueKind == JsonValueKind.Array)
                                {
                                    foreach (var a in agents.EnumerateArray())
                                    {
                                        double lease = 0; double.TryParse(JStr(a, "leaseRemainingSec", "0"), out lease);
                                        Console.WriteLine("  " + JStr(a, "key").PadRight(10) + " " + JStr(a, "label") + "  [" + JStr(a, "mode") + "]  租约 " + (lease > 0 ? lease.ToString("0") + "s(" + JStr(a, "leaseActor") + ")" : "-") + "  待办 " + JStr(a, "pendingTasks", "0") + "  " + JStr(a, "procCount") + "进程/" + JStr(a, "ramMb") + "MB");
                                    }
                                }
                            }
                            break;
                        case "wake":
                        case "lease":
                            {
                                bool prot = JStr(data, "protectedUi") == "true";
                                bool wasLimited = JStr(data, "wasLimited") == "true";
                                if (prot) Console.WriteLine("已跳过：" + JStr(data, "label") + "（" + JStr(data, "agent") + "）为受保护主界面组，无需唤醒");
                                else Console.WriteLine((wasLimited ? "已唤醒 " : "已续租 ") + JStr(data, "label") + "（" + JStr(data, "agent") + "）：" + JStr(data, "modeBefore") + " → " + JStr(data, "modeAfter") + "，租约 " + JStr(data, "leaseSeconds") + "s");
                            }
                            break;
                        case "release":
                            Console.WriteLine("已释放 " + JStr(data, "agent") + " 的唤醒租约");
                            break;
                        case "task":
                            {
                                string sub = pos.Count > 0 ? pos[0].ToLowerInvariant() : "";
                                if (sub == "add")
                                {
                                    string line = "已入队 " + JStr(data, "taskId") + " → " + JStr(data, "agent") + "（待办 " + JStr(data, "pending", "0") + "）";
                                    if (JStr(data, "wasLimited") == "true") line += "，已自动唤醒（租约 " + JStr(data, "leaseSeconds") + "s）";
                                    else if (JStr(data, "woke") == "true") line += "，已授予唤醒租约 " + JStr(data, "leaseSeconds") + "s";
                                    if (JStr(data, "wakeDenied") == "true") line += "，但未触发唤醒：" + JStr(data, "wakeDenyReason");
                                    Console.WriteLine(line);
                                }
                                else if (sub == "list")
                                {
                                    JsonElement tasks;
                                    if (!data.TryGetProperty("tasks", out tasks) || tasks.ValueKind != JsonValueKind.Array || tasks.GetArrayLength() == 0) { Console.WriteLine("无待办任务"); break; }
                                    foreach (var t in tasks.EnumerateArray())
                                        Console.WriteLine("  " + JStr(t, "id") + "  " + JStr(t, "createdAt") + "  " + Shorten(JStr(t, "payload"), 200) + (JStr(t, "acked") == "true" ? "  [acked]" : ""));
                                }
                                else if (sub == "ack")
                                    Console.WriteLine("已确认任务 " + JStr(data, "id") + "（" + JStr(data, "agent") + "，剩余待办 " + JStr(data, "pending", "0") + "）");
                            }
                            break;
                        case "perm":
                            Console.WriteLine((JStr(data, "allowed") == "true" ? "允许" : "拒绝") + "：" + JStr(data, "reason") + "（" + JStr(data, "actor") + " → " + JStr(data, "action") + " " + JStr(data, "target") + "）");
                            break;
                        case "policy":
                            {
                                string sub = pos.Count > 0 ? pos[0].ToLowerInvariant() : "";
                                if (sub == "set")
                                {
                                    JsonElement changed;
                                    var parts = new List<string>();
                                    if (data.TryGetProperty("changed", out changed) && changed.ValueKind == JsonValueKind.Object)
                                        foreach (var prop in changed.EnumerateObject())
                                            parts.Add(prop.Name + "=" + (prop.Value.ValueKind == JsonValueKind.String ? prop.Value.GetString() : prop.Value.GetRawText()));
                                    string scope = JStr(data, "scope") == "agent" ? "Agent " + JStr(data, "agent") : "全局";
                                    Console.WriteLine("已更新策略（" + scope + "）：" + string.Join(" ", parts));
                                }
                                else if (sub == "reload") Console.WriteLine("已从 policy.json 重新加载策略");
                                else Console.WriteLine(resp);
                            }
                            break;
                        case "mode":
                            {
                                bool applied = JStr(data, "applied") == "true";
                                string line = JStr(data, "label") + "（" + JStr(data, "agent") + "）：" + JStr(data, "modeBefore") + " → " + JStr(data, "modeAfter");
                                if (!applied && !string.IsNullOrEmpty(JStr(data, "blockedReason")))
                                    line += "（请求 " + JStr(data, "requestedMode") + " 被拦截：" + JStr(data, "blockedReason") + "）";
                                Console.WriteLine(line);
                            }
                            break;
                        case "notify":
                            Console.WriteLine("通知已发送");
                            break;
                        case "show":
                            Console.WriteLine("已请求显示休眠舱面板");
                            break;
                        case "shutdown":
                            Console.WriteLine("休眠舱正在退出并恢复全部限制");
                            break;
                        default:
                            Console.WriteLine(resp);
                            break;
                    }
                    return 0;
                }
            }
            catch
            {
                Console.WriteLine(resp);
                return 0;
            }
        }

        private const string HelpText = @"Agent 休眠舱控制面（ctl）
用法：AgentSleepPod.exe ctl <命令> [选项] [--json]
  ping                                        探测控制面存活
  status [agent]                              查看整体/指定 Agent 状态（模式、租约、待办）
  wake <agent> [--ttl 秒] [--reason 原因]     唤醒/续租（限流保护，默认租约 120s，上限见策略）
  release <agent>                             释放唤醒租约（空闲计时重新开始）
  task add <agent> --payload ""内容"" [--ttl 秒] [--id ID] [--source 来源]
                                              投递任务到持久化收件箱，并按策略唤醒目标
  task list <agent> [--all] [--limit N]       列出待办任务（只读，不唤醒）
  task ack <agent> <任务ID>                   确认任务已处理
  perm check --actor 调用方 --action 动作 --target 目标
                                              权限/策略预检（不做任何副作用）
  mode set <agent> Normal|Eco|EcoQos|Frozen     手动切换模式（受保护主界面/冻结护栏会拦截并说明原因）
  policy show [--agent 名称]                  查看生效策略
  policy reload                               重新读取 policy.json（无需重启）
  policy set [--agent 名称] --项 值 ...       在线修改并持久化策略（仅本机用户）
      全局项：--global-max-lease N --global-wake-per-minute N --max-pending N --default-ttl-hours N
              --max-payload-chars N --verify-agent-caller true|false
      Agent 项：--accept-tasks --allow-wake --allow-deep-freeze --allow-wake-others（true|false）
                --max-lease N --wake-per-minute N --tasks-per-minute N
  notify --message ""内容"" [--title 标题]    托盘通知（基础交互）
  show                                        打开休眠舱面板
  shutdown                                    退出休眠舱并恢复全部限制
通用选项：--actor local|user|<agentKey>（默认取环境变量 AGENTSLEEPPOD_ACTOR，未设置则为 local）；--json 输出原始 JSON 供程序解析
身份校验：非 local 调用方必须来自所声明 Agent 的进程树（VerifyAgentCaller，默认开启）；本机用户（local）受信任";

        private static class CliConsole
        {
            [DllImport("kernel32.dll")] private static extern bool AttachConsole(int dwProcessId);
            [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
            private static extern IntPtr CreateFile(string name, uint access, uint share, IntPtr sec, uint disp, uint flags, IntPtr templ);

            public static void Ensure()
            {
                try
                {
                    if (Console.IsOutputRedirected)
                    {
                        // GUI-subsystem exe has no console: Console.OutputEncoding cannot be changed,
                        // so wrap the redirected stdout/stderr handles with UTF-8 writers explicitly.
                        try
                        {
                            Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true });
                        }
                        catch { }
                        if (Console.IsErrorRedirected)
                        {
                            try { Console.SetError(new StreamWriter(Console.OpenStandardError(), new UTF8Encoding(false)) { AutoFlush = true }); } catch { }
                        }
                        return;
                    }
                    if (!AttachConsole(-1)) return;
                    IntPtr h = CreateFile("CONOUT$", 0x40000000, 2, IntPtr.Zero, 3, 0, IntPtr.Zero);
                    if (h != IntPtr.Zero && h != new IntPtr(-1))
                    {
                        var fs = new FileStream(new Microsoft.Win32.SafeHandles.SafeFileHandle(h, true), FileAccess.Write);
                        var sw = new StreamWriter(fs, Encoding.Default) { AutoFlush = true };
                        Console.SetOut(sw);
                        Console.SetError(sw);
                    }
                }
                catch { }
            }
        }
    }
}
