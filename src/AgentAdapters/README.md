# AgentAdapters (A02)

独立于 A01 的 .NET 9 本地 stdio 适配器库与受控诊断入口，实现 **Codex App Server** 与 **Antigravity ACP (`agy acp`)** 两种本地子进程适配器。零外部 NuGet 依赖（仅使用 .NET 9 BCL）。

## 目录结构

```text
src/AgentAdapters/
├── AgentAdapters.sln
├── README.md
├── AgentAdapters/                      # .NET 9 类库
│   ├── Abstractions/
│   │   ├── IAgentAdapter.cs            # 统一适配器接口
│   │   └── IServerRequestHandler.cs    # 服务器主动请求显式响应与默认策略
│   ├── Models/
│   │   ├── AdapterModels.cs            # Provider、Capabilities、SessionLocator、SessionStateSnapshot、TurnSubmissionResult
│   │   ├── AdapterEvents.cs            # 统一结构化事件流（保留原始会话/回合/条目 ID）
│   │   ├── AdapterOptions.cs           # 显式可执行文件、工作区、超时、stderr 缓存与请求策略配置
│   │   └── AdapterDiagnostics.cs       # ProbeResult、AvailabilityStatus、NativeSessionEvidence、进程快照与异常类型
│   ├── Transport/
│   │   ├── ExecutableResolver.cs       # 显式路径/PATH 解析与结构化 ArgumentList 启动（兼容 Windows .cmd/.bat）
│   │   ├── JsonRpcMessage.cs           # JSON-RPC 2.0 行协议编解码与容错解析
│   │   ├── StderrDiagnosticsBuffer.cs  # 有界线程安全 stderr 环形缓冲
│   │   └── StdioJsonRpcClient.cs       # stdio 子进程管理、请求/通知/服务器主动请求路由、退出与超时处理
│   ├── Codex/
│   │   ├── CodexAppServerOptions.cs
│   │   ├── CodexProtocolMapper.cs
│   │   └── CodexAppServerAdapter.cs    # Codex App Server stdio 适配器
│   ├── Antigravity/
│   │   ├── AntigravityAcpOptions.cs
│   │   ├── AntigravityProtocolMapper.cs
│   │   └── AntigravityAcpAdapter.cs    # Antigravity `agy acp` stdio 适配器
│   └── Registry/
│       └── AgentAdapterFactory.cs      # 统一工厂与多适配器探测报告
└── AgentAdapters.Diagnostics/          # .NET 9 受控诊断 CLI
    ├── Program.cs                      # probe / run / self-test 入口
    └── MockStdioHarness.cs             # 本地 stdio 协议自检桩（--mock-codex / --mock-acp）
```

## 构建与验收命令

在仓库根目录或 `src/AgentAdapters` 目录下使用 .NET 9 SDK 构建：

```bash
dotnet build src/AgentAdapters/AgentAdapters.sln
```

### 1. 离线协议自检（无需真实 CLI 或登录态）

通过真实子进程 stdio 管道验证两种适配器的握手、流式输出、服务器主动请求响应、历史与活跃回合区分、中断/取消、stderr 诊断、子进程异常退出及缺失二进制的可诊断状态：

```bash
dotnet run --project src/AgentAdapters/AgentAdapters.Diagnostics -- self-test --workspace .
```

### 2. 探测本机工具可用性与能力矩阵

仅探测显式指定（或 PATH 上）的可执行文件与握手能力，**不读取任何已有用户会话**：

```bash
dotnet run --project src/AgentAdapters/AgentAdapters.Diagnostics -- probe --workspace . --json
```

可显式指定工具路径：

```bash
dotnet run --project src/AgentAdapters/AgentAdapters.Diagnostics -- probe \
  --workspace . \
  --codex-exe /path/to/codex \
  --agy-exe /path/to/agy \
  --json
```

当没有任何可用适配器时，进程返回退出码 `2` 并输出包含 `Availability`、`RemediationHint` 与 `RecentStderrLines` 的结构化诊断结果。

### 3. 受控测试会话运行

默认只创建全新的测试会话，将传入文本作为提示词，工具运行权限交给工具本身：

```bash
# Codex App Server 测试会话
dotnet run --project src/AgentAdapters/AgentAdapters.Diagnostics -- run \
  --provider codex \
  --exe codex \
  --workspace . \
  --prompt "Reply with a short diagnostic acknowledgement only." \
  --follow-up "Confirm this is turn 2 in the same thread." \
  --json

# Antigravity ACP 测试会话
dotnet run --project src/AgentAdapters/AgentAdapters.Diagnostics -- run \
  --provider antigravity \
  --exe agy \
  --workspace . \
  --prompt "Reply with a short diagnostic acknowledgement only." \
  --json
```

支持的可选参数：
- `--resume-session-id <id>`：显式恢复指定测试会话 ID（不会枚举已有用户会话）
- `--interrupt-after-ms <ms>`：测试中断/取消活跃回合
- `--server-request-policy decline|accept`：默认 `decline`，确保诊断不会静默批准危险操作
- `--timeout-sec <n>`：回合与请求超时秒数

## 协议与边界说明

### Codex App Server (`codex app-server`)
- **握手**：`initialize` + `initialized` 通知。
- **会话与历史/活跃回合区分**：`thread/start` 创建线程；断线或重启后通过 `thread/resume` / `thread/read` 返回 `SessionStateSnapshot`，明确将已完成/已停止回合归入 `HistoryTurns`，将 `inProgress` 状态回合归入 `ActiveTurn`（含 `ReconciledAfterReconnect` 与 `IsAttachedToLiveStream` 标记）。
- **回合执行与控制**：`turn/start`、`turn/steer`（当显式请求且存在活跃回合时）、`turn/interrupt`，流式接收 `item/agentMessage/delta`、`item/reasoning/*`、`item/started|completed`、`turn/started|completed` 与 `error`。
- **服务器主动请求**：显式处理 `item/commandExecution/requestApproval`、`item/fileChange/requestApproval`、`item/tool/requestUserInput` 等请求，避免子进程阻塞。

### Antigravity ACP (`agy acp`)
- **握手与能力协商**：`initialize`（`protocolVersion: 1`，并将 `clientCapabilities.fs` 与 `clientCapabilities.terminal` 显式设为 `false`，把运行权限留给工具本身）。解析服务端返回的 `agentCapabilities.loadSession` 与 `sessionCapabilities.resume/list`。
- **会话与消息**：`session/new`、`session/prompt`、`session/cancel` 与 `session/update`（映射 `agent_message_chunk`、`agent_thought_chunk`、`user_message_chunk`、`tool_call`、`tool_call_update` 等）。
- **续接能力门控**：仅在服务端协商支持 `loadSession` 或 `sessionCapabilities.resume` 时执行 `session/load` / `session/resume`，并将 `session/load` 期间回放的历史消息标记为 `IsHistoricalReplay = true`，与实时活跃回合区分。
- **原生桌面会话证据单列**：`NativeSessionEvidence` 明确区分托管 stdio 会话与原生桌面/IDE 会话；`agy acp` 仅覆盖受控 CLI stdio 会话，原生桌面会话的发现、实时状态与控制需在 Windows/Linux 实机能力矩阵中单独记录证据。

## 限制与未验收项
1. 本实现未在当前回合执行 `dotnet build` 或真实 `codex` / `agy` 实机调用，需由 Codex 独立构建并运行 `self-test`、`probe` 与实机验收。
2. 真实 Codex 桌面版与 Antigravity 桌面版的原生会话发现、历史读取、实时订阅与写入控制未做假设性实现，均在 `NativeSessionEvidence` 中保持 `Unverified` / `Unsupported`，待跨平台实测后补充证据矩阵。
3. 本模块不读取已有用户会话目录，不修改全局工具配置，不涉及网络服务、SSH 或生产部署。
