# Agent 休眠舱 v2（可唤醒版）

> 单文件 .NET 8 WPF · Windows 10/11 x64 · 安装路径 `%LOCALAPPDATA%\Programs\AgentSleepPod\AgentSleepPod.exe` · MIT License

给本机常驻 AI Agent（WorkBuddy / Kimi / Muse 等）做**动态配额托管**的小工具：空闲时把整棵进程树收进生态档，需要时能立刻被叫醒。v2 重点解决 v1 的一个硬伤——**休眠期间叫不醒、也问不到话**：把"控制面"从被休眠的 Agent 进程里拆出来常驻，于是状态查询、唤醒、任务接收、权限校验在休眠态始终可用。

## 一句话

**控制面常驻、执行面休眠**：休眠舱自身进程永远不限流/不挂起，通过本地命名管道向 Agent/脚本提供
`状态查询 / 唤醒租约 / 任务收件箱 / 权限校验 / 基础交互` 五类核心能力；Agent 本体仍按策略进入
EcoQoS / Eco / Frozen，只在真正需要算力时被租约唤醒。

## 控制面 CLI

`AgentSleepPod.exe ctl <命令>`（在 cmd/PowerShell 里可直接调用；脚本建议加 `--json`，UTF-8 输出）：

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

## 核心状态与语义

- **Mode**：`Normal` / `EcoQos`（温和效率，EcoQoS+空闲优先级+工作集上限）/ `Eco`（Job CPU 3% 软配额）/ `Frozen`（挂起）。
- **Lease 唤醒租约**：`wake` 或 `task add` 成功后写入，期间 Tick 强制保持 `Normal`、禁止自动托管；到期自动清除并从到期时刻重新计算空闲倒计时；`release` 可提前释放。
- **任务收件箱**：持久化到 `%APPDATA%\AgentSleepPod\tasks.json`；`task add` 先落盘再尝试唤醒，即使唤醒被限流/策略禁止，任务也不会丢（`wakeDenied` 标记）。
- **限流护栏**：默认每 Agent 唤醒 4 次/分钟、全局 30 次/分钟、租约上限 300s、待办上限 200 条、任务 30 条/分钟；防"唤醒风暴"拖垮休眠收益。
- **深度冻结护栏**：批次（WorkBuddy MCP 常驻服务）禁止整体冻结；租约期/有待办/策略禁止时不冻结（自动降级为 EcoQos 并记录日志）。
- **唤醒信号**：控制面租约（同步恢复后再返回）；前台激活；CPU>0.15 核或 I/O>512KB/s；未休眠家族出现新进程（快捷方式/第二实例）；策略 `AllowDeepFreeze`。
- **崩溃兜底**：冻结前先同步落盘 `journal.json`；后台看门狗进程 `--watchdog <podPid>` 在休眠舱异常退出时读取恢复清单，`NtResumeProcess` + 还原 EcoQoS/优先级/工作集上下限，并写 `watchdog.log`。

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
| `config.json` | UI 设置（与原版一致，新增 `TaskWakeLeaseSec`） |
| `policy.json` | 权限 / 租约 / 限流 / 配额策略 |
| `tasks.json` | 持久化任务收件箱 |
| `journal.json` | 崩溃恢复清单（正常退出会清空） |
| `audit.log` | 状态变更/权限决策审计，>2MB 轮转为 `audit.log.1` |
| `watchdog.log` | 看门狗恢复记录 |

## 环境变量（隔离测试用，正常运行无需设置）

| 变量 | 作用 |
| --- | --- |
| `AGENTSLEEPPOD_DATA` | 覆盖数据目录 |
| `AGENTSLEEPPOD_INSTANCE` | 实例后缀：隔离互斥量 / 管道名 / 看门狗 |
| `AGENTSLEEPPOD_NO_AUTOSTART` | `=1` 时跳过写 HKCU Run 自启项 |

## 构建

```powershell
dotnet publish -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:DebugType=none -o publish
```

## 验收

开发时用隔离实例（`AGENTSLEEPPOD_DATA` / `AGENTSLEEPPOD_INSTANCE=test`）跑了控制面 40 项 E2E（状态、唤醒/租约上限/释放、权限允许与拒绝、任务入队/幂等冲突/列出/确认、第 5 次唤醒 `RATE_LIMITED`、限流期任务仍入队、受保护 UI 组、`notify`/`show`、审计持久化、优雅退出），以及看门狗同进程恢复自测（优先级 `16384→32`、journal 清理、日志记录）。脚本未随仓库分发。

## 已知限制

- 仅 Windows x64，依赖 `NtSuspendProcess` / `EcoQoS` / Job Object 等 NT 原生能力。
- 真实桌面下的 Frozen→`ctl wake` 恢复与 WorkBuddy 家族可见性需在本机桌面会话里人工验收。
- 策略文件修改后需重启休眠舱生效。
- 本机自启走 HKCU Run 项；隔离测试时设 `AGENTSLEEPPOD_NO_AUTOSTART=1` 可跳过。

## License

[MIT](LICENSE)
