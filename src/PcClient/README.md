# PcClient (A03-P / B03)

Windows 与 Linux 共享的 .NET 9 PC 客户端与跨平台 Avalonia 11 工作台，复用 A01 的 `src/DeviceCore` 与 A02 的 `src/AgentAdapters`，对接 Server 接口实现一次性配对、自动识别本地 Codex / Antigravity、自动建立隔离默认工作区及后台自动同步。

## 目录结构

```text
src/PcClient/
├── PcClient.sln
├── README.md
├── PcClient.Core/                          # 共享核心后台库（CLI 与桌面工作台共用）
│   ├── Discovery/
│   │   └── ToolDiscoveryService.cs         # Codex / Antigravity 自动识别（原生桌面与 CLI 分开探测 + A02 协议握手）
│   ├── Models/
│   │   ├── ServerApiModels.cs              # HTTP DTO（camelCase）
│   │   ├── PcClientState.cs                # 带 schemaVersion=1 的本地状态与指令账本
│   │   ├── RuntimeStatusModels.cs          # 运行时快照、连接状态、最后同步时间、日志
│   │   └── ToolDiscoveryModels.cs          # 工具识别结果（可接入 / 检测到桌面版，CLI 未就绪 / CLI 未就绪 / 未检测到）
│   ├── Storage/
│   │   ├── CredentialProtector.cs          # 独立凭据存储（Windows DPAPI / Linux 0600 文件）
│   │   └── PcStateStore.cs                 # 原子写盘与重启恢复（未决指令 -> pending_confirmation）
│   ├── Networking/
│   │   └── ServerApiClient.cs              # /healthz, /v1/pair/pcs, /v1/pc/snapshot, /v1/pc/commands, /ack, /result
│   ├── Execution/
│   │   ├── AdapterSessionHost.cs           # 复用 A02 Codex / Antigravity 适配器（新会话与同会话续聊）
│   │   └── CommandExecutionEngine.cs       # 先持久化领取 -> ack -> 校验授权与映射 -> 执行 -> 上报 result
│   └── Runtime/
│       └── PcClientRuntime.cs              # 统一后台运行时（自动识别、隔离默认工作区去重、配对与 2s 轮询）
├── PcClient.Cli/                           # 无界面 CLI / 后台运行与验收入口
└── PcClient.Desktop/                       # 跨平台 Avalonia 11 极简工作台 + 高级配置（Windows & Linux）
```

## 构建要求与命令

- 需要 **.NET 9 SDK**（Windows 11 x64 / Ubuntu 24.04 LTS x64）。
- 首次构建需从 NuGet 还原 `System.Security.Cryptography.ProtectedData` (9.0.0) 及 `Avalonia` (11.2.3) 相关包。

在仓库根目录执行：

```bash
# 构建全部项目（Core + CLI + Desktop，同时自动编译引用的 DeviceCore 与 AgentAdapters）
dotnet build src/PcClient/PcClient.sln

# 仅构建 CLI（适合无桌面 Linux 环境或快速联调）
dotnet build src/PcClient/PcClient.Cli/PcClient.Cli.csproj

# 仅构建 Avalonia 桌面工作台
dotnet build src/PcClient/PcClient.Desktop/PcClient.Desktop.csproj
```

## 运行入口

### 1. Avalonia 桌面工作台 (`PcClient.Desktop`)

```bash
# 正常启动（若已配对则自动启动 2 秒后台同步轮询）
dotnet run --project src/PcClient/PcClient.Desktop/PcClient.Desktop.csproj

# 指定独立状态目录（便于同机模拟两台 PC）
dotnet run --project src/PcClient/PcClient.Desktop/PcClient.Desktop.csproj -- --state-dir ./tmp/pc-a

# 界面诊断模式，关闭窗口即退出，可在「高级」中手动开启轮询
dotnet run --project src/PcClient/PcClient.Desktop/PcClient.Desktop.csproj -- --state-dir ./tmp/pc-a --no-background
```

桌面工作台提供：
- **关窗后后台运行**：Windows 收进系统托盘，点击图标或从右键菜单选择「打开」恢复。Linux 最小化到任务栏。再次运行同一状态目录的桌面客户端会恢复现有窗口。在「高级 → 退出程序」完全退出，Windows 也可以从托盘菜单退出。
- **登录 Windows 后自动启动**。先完成配对，将指向 `PcClient.Desktop.exe` 的快捷方式放入当前用户的 `shell:startup` 文件夹，在目标路径的结束引号后加上 ` --tray`。桌面快捷方式保持无参数，以便随时打开工作台。重复执行带 `--tray` 的快捷方式不会唤起已有窗口。未配对时仍会显示配对界面。`--no-background` 优先于 `--tray`。要取消登录启动，移除启动文件夹中的快捷方式。
- **极简默认首页**：仅保留设备名、**ID 短码与复制**、**连接状态与最后同步时间**、**暂停远程指令开关**、**Server 地址与一次性配对**（配对成功后自动启动后台轮询同步），以及 **Codex / Antigravity 自动识别结果**（原生桌面与 CLI 分别标识，按工具单列「可接入」「检测到桌面版，CLI 未就绪」「CLI 未就绪」「未检测到」）。
- **正常启动自动识别与隔离默认工作区**：启动时按「已配置可用工具 → 已知官方安装目录（含 Windows 用户安装、Windows Codex 商店包应用资源、Linux 用户安装目录）→ 系统 PATH」顺序探测，并复用 A02 适配器协议握手；不读取已有会话、不触发登录、不自动安装。若尚无自定义工作区，自动在状态目录内创建 `managed-workspace` 隔离目录，并为每个可用工具分配独立且幂等去重的工作区 ID（`ws-default-codex` / `ws-default-antigravity`）。
- **「高级」配置与排障视图**：收进完整 PC ID、设备展示名、`/healthz` 检查、清除本地凭据、后台轮询控制、工具路径覆盖、自定义目录与本地安全授权、托管会话与重启待确认指令处理、完整协议探测诊断与安全日志。

Windows 后台验收使用独立设备目录和测试账号。脚本关闭真实桌面窗口，经云端投递 Codex 指令，验证结果同步后恢复原进程与窗口，并验证显式退出。 [Windows 后台验收脚本](../../tests/verify_pc_background_windows.py)

Ubuntu 24.04 的 `.deb` 在 WSL 的隔离 X11 会话中验证了关窗最小化、再次启动恢复原窗口，以及窗口收起后云端持续收到设备快照。

在 PC 首页「远程任务权限」开启「整机授权」后，可直接续发未归档的 Codex 会话和本机 Antigravity 接口可以恢复的桌面会话。通过手机发起的新任务和后续指令可以使用当前电脑账号的文件权限。原目录有效时续发沿用原目录，原目录缺失时使用该 PC 客户端的默认工作目录。实际执行由本机账号权限与工具的管理设置约束。

Antigravity 桌面版和 CLI 的会话索引可能都有同一条记录。PC 客户端按本地原会话的数据归属启动 ACP，所以仅保存在桌面目录的会话也可以继续使用原 ID。Android 0.2.6 支持在这些会话里点「继续任务」。

按工作区授权时，首页预选本机最近使用的 Codex 项目目录。核对目录并点「一键授权」即可让手机在该目录发送指令。可从下拉列表切换项目，在「高级 → 工作区与安全授权」手动添加目录或撤销授权。

Codex 桌面打开原会话时，PC 把续发交给 Codex 的本地队列。空闲会话可立即开始，正在运行的会话会按序续发。指令和回复显示在原 Codex 对话中，手机会同步完成回执和结果媒体。续发沿用原会话的执行权限。旧版 Codex 在没有队列接口时沿用等待回执。

让任务在回复中附上已授权工作区内的图片或视频链接，例如 `[预览](artifacts/result.png)`、`[演示](artifacts/result.mp4)`。文件回传后，可在手机上点消息中的附件，或打开「图片和视频」查看。支持 PNG、JPG、GIF、WebP、MP4 和 WebM，单文件上传上限为 256 MiB。

### 2. 无界面 CLI (`PcClient.Cli`)

```bash
# 查看设备 ID、状态目录与配置
dotnet run --project src/PcClient/PcClient.Cli/PcClient.Cli.csproj -- status --state-dir ./tmp/pc-a

# 配对电脑
dotnet run --project src/PcClient/PcClient.Cli/PcClient.Cli.csproj -- pair \
  --state-dir ./tmp/pc-a \
  --server http://127.0.0.1:5080 \
  --invite <INVITE_CODE> \
  --name "Windows-Workstation"

# 配置工具路径（可选，默认 codex / agy）
dotnet run --project src/PcClient/PcClient.Cli/PcClient.Cli.csproj -- config \
  --state-dir ./tmp/pc-a \
  --codex-exe codex \
  --agy-exe agy \
  --poll-sec 2

# 授权绝对目录工作区
dotnet run --project src/PcClient/PcClient.Cli/PcClient.Cli.csproj -- workspace add \
  --state-dir ./tmp/pc-a \
  --path /abs/path/to/workspace \
  --provider codex \
  --name "Demo-Repo"

# 自动识别本地 Codex / Antigravity 并按需建立隔离默认工作区（支持去重与 --json）
dotnet run --project src/PcClient/PcClient.Cli/PcClient.Cli.csproj -- discover --state-dir ./tmp/pc-a --json

# 仅探测本地适配器（不自动修改工作区）
dotnet run --project src/PcClient/PcClient.Cli/PcClient.Cli.csproj -- probe --state-dir ./tmp/pc-a

# 执行单次快照上报与指令拉取（适合自动化验收）
dotnet run --project src/PcClient/PcClient.Cli/PcClient.Cli.csproj -- sync-once --state-dir ./tmp/pc-a

# 持续运行后台轮询（Ctrl+C 优雅退出）
dotnet run --project src/PcClient/PcClient.Cli/PcClient.Cli.csproj -- run --state-dir ./tmp/pc-a

# 手动确认重启后处于 pending_confirmation 的指令
dotnet run --project src/PcClient/PcClient.Cli/PcClient.Cli.csproj -- resolve \
  --state-dir ./tmp/pc-a \
  --command-id <COMMAND_ID> \
  --status completed
```

## 本地状态与安全边界

状态目录默认由 `DeviceIdentity.GetDefaultStateDirectory()` 决定（Windows: `%LOCALAPPDATA%\AgentRemoteControl`，Linux: `${XDG_STATE_HOME:-$HOME/.local/state}/agent-remote-control`），可通过 `--state-dir` 覆盖：

- `device-identity.json`：由 A01 `DeviceCore` 管理，保存永久 UUID v4。
- `device-credential.json`：与设备 ID 分离存储。Windows 使用 DPAPI (`ProtectedData`, CurrentUser)；Linux/Unix 使用 `0600` 权限用户文件。
- `pc-state.json`：带 `schemaVersion: 1`，采用临时文件 + `Flush(flushToDisk: true)` + 原子替换写盘，保存服务地址、工作区授权、产品会话与原生会话映射以及指令执行账本。
- 重启恢复：启动时自动扫描账本中处于 `claimed` / `acknowledged` / `executing` 的指令，标记为 `pending_confirmation` 并暂停自动重发，等待用户确认后再上报终态；已完成但尚未成功上报的指令（`completedPendingReport` / `failedPendingReport`）会在恢复连接后自动幂等补报。

## 同步与运行

- 后台分别处理会话快照、在线心跳、指令及历史请求。电脑空闲时发送轻量心跳，快照变化或需要修复时上报完整内容。
- Codex 和 Antigravity 的原生会话状态及续发能力取决于本机工具版本。保留工作区授权，然后在手机端进入对应对话。
- 完整启动与自建地址配置见 [项目 README](../../README.md)。Windows 和 Linux 桌面自包含包可用 `dotnet publish` 从源码构建。
