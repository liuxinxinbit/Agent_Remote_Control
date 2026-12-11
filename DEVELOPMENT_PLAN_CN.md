# 开发分工与验收

Antigravity 编写实现和开发方测试。Codex 定义任务边界和接口，运行独立验收，逐项记录完成、未验收及返工状态。产品需求见 [三端产品设计](PRODUCT_DESIGN_CN.md)。

## 开发顺序

| 任务 | Antigravity 交付 | Codex 验收 |
| --- | --- | --- |
| A01 · 设备与 Server | 跨平台设备身份库、本地 Server、一次性配对、设备列表、定向指令和持久回执 | 两个独立数据目录生成两个 ID，同目录重启保留 ID。配对后可见两台设备，仅目标设备收到指令，重试和服务重启保持同一回执。 |
| A02 · 工具接入 | Codex App Server 与 Antigravity ACP 的结构化事件适配器，及原生会话接入能力探测 | 建立 Windows 和 Linux 的实测能力矩阵。区分托管、原生历史、原生实时状态及原生控制。 |
| A03 · PC 工作台 | Avalonia 应用、后台连接、会话视图、工作区授权、Windows 和 Linux 安装入口 | 从正常启动入口两机联通，验证自启动、选定工作区、离线补传及设备撤销。 |
| A04 · Android | Compose APK、设备管理、会话列表、待处理及发令 | 真机配对、切换电脑、查看进度和回执，验证网络切换及同名设备隔离。 |
| A05 · 联调与发布准备 | 独立 Nginx 与 systemd 配置、配置示例、备份恢复、签名打包说明 | 两机一手机实测，资源及回滚验证。数据与服务与 OccSim-Flash 隔离。 |

## 当前任务 A01

工作区是 `Agent_Remote_Control`。交付实际实现，保留现有两份设计文档。本阶段先实现可独立检查的后端和设备身份，真实 Agent 接入和界面由后续任务交付。

- 在 `src/DeviceCore` 提供 .NET 库。输入用户状态目录，首次使用生成 UUID v4 并原子持久化，进程重启后读回该值。同一目录的并发启动必须返回同一合法 ID。身份文件损坏时返回诊断，由调用者决定迁移或重新配对。
- 在 `src/Server` 提供 ASP.NET Core 项目，使用 .NET 9 满足本机开发环境，持久层采用 SQLite。默认仅监听本机回环地址，数据库路径由配置指定。本阶段没有生产服务器操作。
- 一次性、限时的配对流程。服务启动时可接受用于本地验收的随机手机认领码作为配置输入，第一次成功认领后持久标记已认领。已绑定的管理手机签发短时 PC 邀请。PC 需提交自行生成的 `pcId` 和邀请，获得独立的高熵 Bearer 凭据。服务端只保存凭据摘要，凭据与 ID 分离。
- 手机能够查询电脑列表并发起普通追问。以手机生成的 `commandId` 做幂等键。重复提交内容一致时返回原记录，载荷不一致返回冲突。仅目标 PC 能读取该记录和上报回执。来源设备由凭据得出，拒绝跨设备读取或确认。
- 在 README 写明配置、准确的端点和请求字段、构建方式、已实现范围及限制。为下游留下可复现的本地验证路径。开发阶段可以为指令投递使用 HTTP 拉取，实时 WSS 和实际执行属于后续联调。

### A01 接口约定

首批调用方使用以下 HTTP 路径，字段采用 JSON 小驼峰。健康检查只公开服务存活状态。

| 请求 | 身份与数据 |
| --- | --- |
| `GET /healthz` | 本地健康检查。 |
| `POST /v1/pair/claim` | 提交 `claimCode`，领取手机凭据。 |
| `POST /v1/pair/invites` | 手机凭据，返回短时的 `inviteCode`。 |
| `POST /v1/pair/pcs` | 提交 `inviteCode`、`pcId`、`displayName`，领取 PC 凭据。 |
| `GET /v1/pcs` | 手机凭据，列出已配对电脑。 |
| `POST /v1/commands` | 手机凭据，提交 `commandId`、`pcId`、`sessionId`、`text`。 |
| `GET /v1/commands/{commandId}` | 手机凭据，查询指令及回执。 |
| `GET /v1/pc/commands` | PC 凭据，列出该设备的待确认指令。 |
| `POST /v1/pc/commands/{commandId}/ack` | PC 凭据，保存确认回执。重复确认返回同一状态。 |

认领和配对响应的凭据字段为 `token`。服务器接收指令后的状态为 `received`，PC 确认后的状态为 `acknowledged`。跨设备确认返回 `404`，以免泄露其他设备的指令是否存在。设备身份库提供 `DeviceIdentity.LoadOrCreate(string stateDirectory)` 作为验收入口，返回系统 UUID 类型。

## A01 独立验收用例

| 项目 | 通过条件 |
| --- | --- |
| 安装身份 | 两个状态目录产生不同的非空 UUID。相同目录启动两次及并发启动时使用同一 UUID。 |
| 配对 | 无认证请求被拒绝。认领码仅能使用一次。一次 PC 邀请仅能绑定一台生成了自己 ID 的设备。 |
| 投递 | 手机给 PC A 发送追问。A 可见指令并确认。B 看不到指令，伪造 A 的目标或回执号会被拒绝。 |
| 持久化 | 同一指令重试保持原 ID 和状态。使用相同 ID 提交不同内容返回冲突。服务重启后保留设备、指令和回执。 |

## 当前任务 A02

独立于 A01，实施目录为 `src/AgentAdapters`，在该目录内提供自己的 README。用可独立构建的 .NET 9 库和一个受控诊断入口实现两种本地 stdio 适配器。两个适配器均使用明确选定的工具可执行文件和工作区，以结构化参数启动子进程。

- Codex 从官方 App Server 的协议握手开始，实现创建会话、提交回合、接收流式输出与终态，以及受支持的继续或停止操作。抗断线和重启时明确区分会话历史与活跃回合。
- Antigravity 对接官方 `agy acp`，根据协商能力实现新建、文本消息、会话更新和受支持的继续或取消。原生桌面会话接入需要单列证据。诊断程序仅使用专门创建的测试会话。
- 暴露统一的能力、会话定位和事件接口，保留原始工具的会话及回合标识。传入文本作为提示词，工具运行权限交给工具本身。无可用适配器时返回可诊断状态。
- 保留标准错误流诊断并为子进程退出、超时、取消及服务器主动请求设计明确响应。所有配置只用于当前测试或工作区。Codex 和 Antigravity 官方协议实测、Windows 和 Linux 的验证结果由 Codex 独立记录。

阶段结束条件是实现文件已落盘，Codex 从正常项目入口独立构建并验证相应行为。工具原生会话、跨平台安装、APK 和生产部署在对应任务完成后各自验收。

## 三端内测联通任务

A03-S、A03-P 和 A04 可按下面的接口分开实现。A01 的路由与原有请求保持可用，本阶段以本地和实验网络中的内测联通为目标。实时 WSS 与原生会话的扩展仍需单独验收。

| HTTP 路径 | 调用者 | 约定 |
| --- | --- | --- |
| `PUT /v1/pc/snapshot` | PC | 上报 `{workspaces, sessions}`。工作区为 `{workspaceId, displayName, provider}`。会话为 `{sessionId, workspaceId, provider, title, status, lastText, updatedAtUtc}`。Server 从凭据获取来源 PC，保存最近一次有效快照。 |
| `GET /v1/pcs/{pcId}/snapshot` | 手机 | 返回 `{pcId, lastSeenAtUtc, workspaces, sessions}`。还没有快照时返回空数组。 |
| `POST /v1/commands` | 手机 | 沿用 A01 字段，增加可选 `action`、`provider`、`workspaceId`。内测区分 `start` 和 `continue`。新会话由手机生成待使用的产品 `sessionId`，目标 PC 执行前核对本地工作区授权及工具。 |
| `POST /v1/pc/commands/{commandId}/result` | PC | `{status, message}`。值为 `completed` 或 `failed`。先确认再提交结果，相同终态重复提交幂等，仅目标 PC 可提交。 |

工具枚举值统一用 `codex` 和 `antigravity`。内测手机与 PC 初始使用 HTTP 轮询，建议 2 秒间隔。出站 Server 地址与凭据只用于该部署。UI 必须显示最后同步时间。上述快照只展示当前对话摘要，原始聊天历史、持久事件续传与 WSS 单独交付。

### A03-S · 扩展 Server 同步接口

只修改 `src/Server`，实现上述接口、设备作用域校验和 SQLite 持久化。新增字段采用向后兼容的迁移，新装和已有 A01 数据库均可启动。跨设备写入、停留在非终态、过量快照、指令重复提交及服务重启要可独立验收。由 Codex 维护跨端契约和执行构建。

### A03-P · Windows 与 Linux PC 客户端

只在 `src/PcClient` 实现。复用 A01 的 DeviceCore 和 A02 的 AgentAdapters。用 .NET 9 与跨平台 Avalonia 工作台，提供配对、PC ID、工作区授权、会话状态和连接显示。网络与执行逻辑放进可由 CLI 或桌面工作台共用的后台类。自启动和安装包可在联通后完善。

初次按 ID 配对，保存服务地址、设备凭据和授权配置。先实现用户手动配置的明确绝对目录和工具路径。定期上报快照，拉取本机指令。收到指令后先持久化领取信息再执行，检查 `provider`、`workspaceId` 和产品会话映射。重启遇到结果不明确的指令，显示待确认。使用带版本的本地状态。测试 UI 可关闭背景进程。优先实现真工具的新会话和同一会话续聊。

### A04 · Android 内测端

只在 `android` 下创建 Gradle 项目及 README。使用 Kotlin 与 Jetpack Compose。交付首次认领、电脑列表、添加电脑邀请、单机快照、启动或继续任务、回执、空态和错误态。表单提交前展示 PC 别名、ID 短码、工作区和工具。后台调用使用协程，离线或请求失败保留草稿，恢复后主动刷新，前台轮询。

手机凭据通过 Android Keystore 保护，正式流量走 HTTPS。仅 debug 变体可用于本地 HTTP 测试。界面数据使用真实 Server 请求。提供 Gradle Wrapper 的可靠获取方式、JDK 与 SDK 要求及构建入口。Codex 独立构建与真机验收。

## 首轮内测验收记录

| 项目 | 结果及证据 |
| --- | --- |
| Antigravity 分派 | Antigravity CLI 1.5.27 接收了独立任务，实际写入 Server、设备身份、工具适配器、PC 工作台和 Android 项目。Codex 独立构建并将设备身份与 PC 客户端遇到的编译失败回派，修复后通过。 |
| 设备身份 | Windows 验证了 UUID v4、不同数据目录的独立 ID、12 个进程并发首次启动得到同一 ID、重启持久化及损坏文件诊断。自包含 Linux CLI 在 Ubuntu WSL 验证了独立 ID 与重启持久化。 |
| Server | Windows 与 Ubuntu WSL 均通过 [接口验收脚本](tests/verify_server.py)，覆盖一次性认领和邀请、两台同名电脑的隔离、快照、并发幂等、指令投递、回执及重启持久化。 |
| 真实工具联通 | 在独立 Windows 测试目录中，两个 PC 工作进程使用不同 ID 接上 Server。手机 API 测试客户端向两端分别发指令，真实 Codex 和 Antigravity 各完成新建、续聊和结果回传。 |
| PC 图形端 | Windows 工作台构建、启动和首屏验证通过。Ubuntu WSLg 从 DEB 解包启动，通过中文首屏检查。安装包声明 `fonts-noto-cjk` 依赖，实测使用该字体包。 |
| Android | Debug APK 生成并通过签名验证。7 项 Android 单元测试通过。本机没有连接 Android 设备。实际安装、触控交互、蜂窝网络和移动端三端联调尚待真机验收。 |

当前版本为内测闭环，两秒轮询同步会话摘要和指令回执。全量原生会话发现、完整对话历史、WSS 实时事件、后台推送及 OccSim-Flash 线上部署属于后续交付范围。

### 内测包与启动入口

| 包 | 入口 |
| --- | --- |
| [Windows x64 ZIP](artifacts/agent-remote-control-windows-x64-preview.zip) | 解压后启动 `agent-remote-control/PcClient.Desktop.exe`，包内附 .NET 运行时。 |
| [Ubuntu 24.04 x64 DEB](artifacts/agent-remote-control_0.1.0~preview1_amd64.deb) | 用 `apt install ./agent-remote-control_0.1.0~preview1_amd64.deb` 安装后，从桌面应用菜单打开。依赖中包含中文字体。 |
| [Linux x64 Server](artifacts/agent-remote-control-server-linux-x64-preview.tar.gz) | 解压后运行 `agent-remote-control-server/Server`。首次认领和 OccSim 同机接入配置见 [部署说明](deploy/README.md)。 |
| [Android 内测 APK](artifacts/agent-remote-control-0.1.0-debug.apk) | 支持 Android 8.0 及以上，使用调试签名。正式安装包应使用项目专用签名。 |

[内测包 SHA-256 校验值](artifacts/SHA256SUMS.txt)
