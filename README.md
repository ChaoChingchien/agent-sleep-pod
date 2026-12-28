# Agent 休眠舱 v2（可唤醒版）

> 单文件 .NET 8 WPF · Windows 10/11 x64 · MIT License · 发布页 [Releases](../../releases)

给本机常驻 AI Agent（WorkBuddy / Kimi / Muse 等）做**动态配额托管**的小工具：空闲时把整棵进程树收进节能档（EcoQoS / Eco / Frozen），需要时能立刻叫醒。v2 重点解决 v1 的硬伤——**休眠期间叫不醒、也问不到话**：把控制面从被休眠的进程树里拆出来常驻，于是状态查询、唤醒、任务接收、权限校验在休眠态始终可用。

**控制面常驻、执行面休眠**：休眠舱自身进程永远不被限流/挂起，通过本地命名管道（仅当前用户可连）提供 `状态查询 / 唤醒租约 / 任务收件箱 / 权限校验 / 基础交互` 五类能力；Agent 本体仍按策略休眠，只在真正需要算力时被租约唤醒。

## 架构

```
  Agent / 脚本 / 调度器
        │  AgentSleepPod.exe ctl …  (CLI, --json)
        ▼
  ┌──────────────────────────────────────────────┐
  │  AgentSleepPod.exe（常驻，永不限流）           │
  │  控制面：命名管道 AgentSleepPod_Control_v1     │
  │   · 策略/限流/权限     · 任务收件箱 tasks.json │
  │   · 唤醒租约           · 审计 audit.log        │
  │  Tick（1.5s）：发现/画像/托管/唤醒判定          │
  │  看门狗 --watchdog <pid> → journal.json 回放    │
  └───────────────┬──────────────────────────────┘
                  │ 恢复 / 限速 / 挂起（按组）
     ┌────────────┼─────────────┐
     ▼            ▼             ▼
  Kimi 家族    Muse 家族    WorkBuddy MCP 批次（禁冻结）
  Normal/EcoQoS/Eco/Frozen（进程树整体）
```

## 安装

1. 从 [Releases](../../releases) 下载 `AgentSleepPod.exe`（单文件，依赖 .NET 8 Desktop Runtime）。
2. 放到 `%LOCALAPPDATA%\Programs\AgentSleepPod\`，把 `icon.ico` 放同目录（可选）。
3. 双击运行；首次启动写 HKCU Run 自启项并自动托管闲置 Agent。数据目录 `%APPDATA%\AgentSleepPod\`。

> 本机自启走 HKCU Run 项；隔离测试或不想自启时设 `AGENTSLEEPPOD_NO_AUTOSTART=1`。

## 控制面 CLI

`AgentSleepPod.exe ctl <命令>`（cmd/PowerShell 直接调用；脚本建议加 `--json`，输出 UTF-8）：

```powershell
$pod = "$env:LOCALAPPDATA\Programs\AgentSleepPod\AgentSleepPod.exe"
& $pod ctl status --json                       # 整体状态
& $pod ctl status Kimi --json                  # 单个 Agent（模式/租约/待办）
& $pod ctl wake Kimi --ttl 60 --reason "批处理" --json
& $pod ctl wake Kimi --actor Kimi --json       # Agent 自唤醒
& $pod ctl release Kimi --json
& $pod ctl task add Kimi --payload "生成晨会摘要" --source boss --json
& $pod ctl task list Kimi --json
& $pod ctl task ack Kimi <taskId> --json
& $pod ctl perm check --actor Muse --action wake --target Kimi --json
& $pod ctl policy show --agent Kimi --json
& $pod ctl notify --message "任务已入队" --json
& $pod ctl show --json
& $pod ctl shutdown --json
```

退出码：`0` 成功；`1` 业务错误（`FORBIDDEN / RATE_LIMITED / AGENT_NOT_FOUND / CONFLICT ...`）；`2` 休眠舱未运行。
`--json` 返回 `{ok, code, error?, data}`。
`--actor` 缺省时取环境变量 `AGENTSLEEPPOD_ACTOR`，未设置则为 `local`。

## 核心状态与语义

- **Mode**：`Normal` / `EcoQos`（温和效率：EcoQoS + 空闲优先级 + 工作集上限）/ `Eco`（Job CPU 3% 软配额）/ `Frozen`（挂起）。
- **Lease 唤醒租约**：`wake` 或 `task add` 成功后写入，期间 Tick 强制保持 `Normal`、禁止自动托管；到期自动清除并从到期时刻重新计算空闲倒计时；`release` 可提前释放。
- **任务收件箱**：持久化到 `%APPDATA%\AgentSleepPod\tasks.json`；`task add` 先落盘再尝试唤醒，即使唤醒被限流/策略禁止，任务也不会丢（`wakeDenied` 标记）。任务过期或确认后不再计入待办（Tick 每 5 秒刷新生效计数）。
- **限流护栏**：默认每 Agent 唤醒 4 次/分钟、全局 30 次/分钟、租约上限 300s、待办上限 200 条、任务 30 条/分钟；防止"唤醒风暴"拖垮休眠收益。
- **深度冻结护栏**：批次（WorkBuddy MCP 常驻服务）禁止整体冻结；租约期 / 有待办 / 策略禁止时不冻结（自动降级为 EcoQos 并记录日志）。
- **唤醒信号**：控制面租约（同步恢复后才返回）；前台激活；CPU>0.15 核或 I/O>512KB/s；未休眠家族出现新进程（快捷方式/第二实例）；策略 `AllowDeepFreeze`。
- **崩溃兜底**：冻结前先同步落盘 `journal.json`；看门狗进程在休眠舱异常退出时读取恢复清单，`NtResumeProcess` + 还原 EcoQoS / 优先级 / 工作集上下限，并写 `watchdog.log`。正常退出会清空清单，看门狗空跑退出。

## 策略文件 `%APPDATA%\AgentSleepPod\policy.json`

默认自动生成。可按 Agent 名称（Key，如 `Kimi`）覆盖：

```json
{
  "GlobalMaxLeaseSec": 300,
  "GlobalWakePerMinute": 30,
  "MaxPendingTasksPerAgent": 200,
  "DefaultTaskTtlHours": 24,
  "MaxPayloadChars": 16000,
  "Agents": {
    "Kimi": { "AcceptTasks": true, "AllowWake": true, "AllowDeepFreeze": false,
              "AllowWakeOthers": false, "MaxLeaseSec": 120, "WakePerMinute": 4, "TasksPerMinute": 30 }
  }
}
```

- `AllowWakeOthers=true`：允许该 Agent 作为调用方唤醒/派发任务给其他 Agent（默认拒绝）。
- `AllowDeepFreeze=false`：不允许对其实施 Frozen（自动降级 EcoQos）。
- 策略文件仅在休眠舱启动时加载；修改后重启休眠舱生效。

## 数据文件（`%APPDATA%\AgentSleepPod\`）

| 文件 | 用途 |
| --- | --- |
| `config.json` | UI 设置（新增 `TaskWakeLeaseSec`：入队唤醒租约秒数） |
| `policy.json` | 权限 / 租约 / 限流 / 配额策略 |
| `tasks.json` | 持久化任务收件箱 |
| `journal.json` | 崩溃恢复清单（正常退出会清空） |
| `audit.log` | 状态变更 / 权限决策审计，>2MB 轮转为 `audit.log.1` |
| `watchdog.log` | 看门狗恢复记录 |

## 环境变量

| 变量 | 作用 |
| --- | --- |
| `AGENTSLEEPPOD_DATA` | 覆盖数据目录（隔离测试/便携配置） |
| `AGENTSLEEPPOD_INSTANCE` | 实例后缀：隔离互斥量 / 管道名 / 看门狗 |
| `AGENTSLEEPPOD_NO_AUTOSTART` | `=1` 时跳过写 HKCU Run 自启项 |
| `AGENTSLEEPPOD_ACTOR` | CLI 未传 `--actor` 时的默认调用方标识 |

## 构建与测试

```powershell
dotnet publish -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:DebugType=none -o publish

# 1) 控制面 E2E：自起隔离实例，40 项检查，跑完自动关闭
python tests\run_tests.py

# 2) 看门狗恢复自测：同进程模拟 journal 恢复（优先级 16384→32）
cd tests\watchdog_selftest
$env:AGENTSLEEPPOD_DATA = "$PWD\.testdata"; dotnet run -c Release
```

> E2E 依赖桌面会话里真实运行着 Kimi / WorkBuddy 等 Agent 进程（发现逻辑读进程列表），在无这些进程的机器上第 02、30 项会失败；CI 只做构建与 `ctl help` 冒烟。

## 安全模型与已知限制

- 控制面管道使用 `PipeOptions.CurrentUserOnly`，仅当前 Windows 用户可连接；写操作全部写 `audit.log`（字段已做换行/长度清洗）。
- **`--actor` 由调用方自报，不是强身份认证**：同用户下的任何进程都能声称自己是 `local` 或别的 Agent。权限矩阵的定位是"防误操作 + 防 Agent 互相乱叫醒/派任务"，不是对抗同用户恶意进程。不要让不可信代码以你的用户身份运行。
- `shutdown / show / notify / policy.set / mode.set` 仅 `local`/`user` 可执行；其中 `policy.set`、`mode.set` 目前只在权限表里保留，没有对应的 CLI 命令（改策略请编辑 `policy.json` 后重启）。
- 仅 Windows x64，依赖 `NtSuspendProcess` / `EcoQoS` / Job Object 等 NT 原生能力；需要 .NET 8 Desktop Runtime。
- 真实桌面下的 Frozen→`ctl wake` 恢复与 WorkBuddy 家族可见性需在本机桌面会话里验收。
- 策略文件修改后需重启休眠舱生效。

## 目录结构

```
AgentSleepPod.csproj     .NET 8 WPF 工程（win-x64，单文件发布）
Program.cs               入口：GUI / ctl CLI / --watchdog
ControlPlane.cs          控制面：管道服务、权限、限流、收件箱、CLI、审计
Engine.cs                进程发现/分组/托管 Tick、租约、唤醒、journal
Native.cs                Win32/NT 互操作（挂起、EcoQoS、Job、I/O、工作集）
Watchdog.cs              异常退出恢复
Models.cs                配置/策略/任务/快照模型
MainWindow.cs            托盘与主界面
tests/                   隔离实例 E2E 与看门狗自测
```

## License

[MIT](LICENSE)
