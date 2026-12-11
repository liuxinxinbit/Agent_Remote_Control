# Agent Remote Control Server (`src/Server`)

ASP.NET Core (.NET 9) 和 SQLite 服务端，提供账号注册、设备配对、状态同步、指令和历史队列。新设备由已登录手机签发邀请码配对。

## 环境与构建

- 依赖：.NET SDK 9.0
- 构建：

```powershell
dotnet build src/Server/Server.csproj
```

- 本地启动示例（默认仅监听 `http://127.0.0.1:5080`，适用于 HTTPS 部署前的本机与实验网联通）：

```powershell
dotnet run --project src/Server/Server.csproj -- `
  --urls=http://127.0.0.1:5080 `
  --Server:DatabasePath=./tmp/arc-server.db
```

若需要局域网或真机 HTTP 内测，可通过 `--urls=http://0.0.0.0:5080` 或环境变量 `ASPNETCORE_URLS` 指定监听地址（仅限本地/实验网络内测）。

## 配置项

默认配置位于 `src/Server/appsettings.json`，支持环境变量 `Server__<Key>` 或命令行 `--Server:<Key>=...` 覆盖：

| 配置键 | 默认值 | 说明 |
| --- | --- | --- |
| `Server:ListenUrl` | `http://127.0.0.1:5080` | 未指定 `--urls` / `ASPNETCORE_URLS` 时的默认监听地址。 |
| `Server:DatabasePath` | `data/agent-remote-control.db` | SQLite 数据库路径（自动建目录，启用 WAL 与外键约束）。 |
| `Server:ClaimCode` | `""` | 首次启动可选的一次性手机认领码（仅存 SHA-256 摘要，认领后持久失效）。 |
| `Server:ClaimCodeTtlMinutes` | `30` | 手机认领码有效期（分钟）。 |
| `Server:InviteTtlMinutes` | `10` | PC 配对邀请码默认有效期（分钟，范围 1–60）。 |
| `Server:MaxSnapshotBodyBytes` | `262144` | `PUT /v1/pc/snapshot` 允许的最大请求体字节数（超出返回 `413`）。 |
| `Server:MaxSnapshotWorkspaces` | `100` | 单次快照允许的最大工作区数量（超出返回 `413`）。 |
| `Server:MaxSnapshotSessions` | `500` | 单次快照允许的最大会话数量（超出返回 `413`）。 |
| `Server:MaxSnapshotLastTextLength` | `4096` | 单条会话 `lastText` 允许的最大字符长度（超出返回 `413`）。 |

## HTTP 接口入口

所有 JSON 字段使用小驼峰（camelCase）。需要认证的接口使用 `Authorization: Bearer <token>`。错误响应统一为 `{ "error": "...", "message": "..." }`。

### A01 兼容路由

| 方法与路径 | 调用者 | 说明 |
| --- | --- | --- |
| `GET /healthz` | 公开 | 服务存活检查，返回 `200 { "status": "ok" }`。 |
| `POST /v1/pair/claim` | 公开 | 提交 `claimCode`（可选 `deviceName`）领取手机 `token`。已认领 `409`，过期 `410`，无效 `401`。 |
| `POST /v1/pair/invites` | 手机 | 签发短时 PC 邀请 `inviteCode`（`201`）。 |
| `POST /v1/pair/pcs` | 公开 | 提交 `inviteCode`、`pcId`、`displayName` 领取 PC `token`（`201`）。 |
| `GET /v1/pcs` | 手机 | 列出已配对电脑列表（`200`）。 |
| `POST /v1/commands` | 手机 | 提交定向指令（见下方 A03-S 扩展）。 |
| `GET /v1/commands/{commandId}` | 手机 | 查询指令当前状态与回执（`200` / `404`）。 |
| `GET /v1/pc/commands` | PC | 拉取当前 PC 的 `received` 待确认指令（`200`）。 |
| `POST /v1/pc/commands/{commandId}/defer` | PC | 回报电脑已收到并在等待原会话。指令保留在队列，重复调用保留首次回执时间，跨设备或不存在返回 `404`。 |
| `POST /v1/pc/commands/{commandId}/ack` | PC | 确认指令进入 `acknowledged`（重复确认幂等，已终态不降级，跨设备或不存在返回 `404`）。 |

### A03-S 扩展路由与字段

| 方法与路径 | 调用者 | 请求与响应约定 |
| --- | --- | --- |
| `PUT /v1/pc/snapshot` | PC | 请求体 `{ workspaces, sessions }`。`workspaces[]` 为 `{ workspaceId, displayName, provider }`；`sessions[]` 为 `{ sessionId, workspaceId, provider, title, status, lastText, updatedAtUtc }`。`provider` 仅允许 `codex` 或 `antigravity`。来源 PC 由 Bearer 凭据确定；若请求体显式携带与凭据不符的 `pcId` 返回 `403`。超限返回 `413`，非法输入返回 `400`，失败时不覆盖已保存的最近一次有效快照。成功返回 `200` `{ pcId, lastSeenAtUtc, workspaces, sessions }`。 |
| `GET /v1/pcs/{pcId}/snapshot` | 手机 | 返回目标 PC 的 `{ pcId, lastSeenAtUtc, workspaces, sessions }`。尚未上报快照时返回 `lastSeenAtUtc: null` 与空数组 `[]`。PC 不存在返回 `404`，非法 UUID 返回 `400`。 |
| `POST /v1/commands` | 手机 | 在 A01 字段 `{ commandId, pcId, sessionId, text }` 基础上增加可选字段 `action`（`start` / `continue`）、`provider`（`codex` / `antigravity`）、`workspaceId`。同 `commandId` 且全部载荷一致返回 `200`（保留原状态与回执），任一字段不一致返回 `409`。 |
| `POST /v1/pc/commands/{commandId}/result` | PC | 请求体 `{ status, message? }`，`status` 仅允许 `completed` 或 `failed`。仅目标 PC 可提交（跨设备或不存在返回 `404`）。必须先 `/ack` 进入 `acknowledged` 后再提交结果，处于 `received` 时返回 `409`（`command_not_acknowledged`）并保持非终态；相同终态重复提交幂等返回 `200`；不同终态冲突返回 `409`（`command_already_finalized`）。 |

## 增量数据库迁移与重启兼容

- **全新安装**：启动时自动创建 `claim_codes`、`devices`、`pc_invites`、`commands`（支持 `received` / `acknowledged` / `completed` / `failed` 及新增列）、`pc_snapshots` 表，并写入 `PRAGMA user_version = 2`。
- **已有 A01 数据库**：启动时检测 `commands` 表列定义与 `status` 的 `CHECK` 约束；在事务内安全重建 `commands` 表并保留所有历史 A01 指令记录，新增 `pc_snapshots` 表并升级 `user_version`。
- **服务重启**：设备凭据摘要、已配对 PC、最近一次有效快照、指令及确认/终态回执均持久化于 SQLite，重启后全部保留。

## 限制

- 当前阶段仅提供 HTTP 轮询接口，不包含 WebSocket（WSS）实时推送、心跳租约或原始聊天事件流续传。
- 未包含 HTTPS/TLS 终止、Nginx 反向代理与 systemd 部署配置（属 A05）。
- 未包含设备撤销、换机重新认领、数据保留期自动清理接口。
- 快照仅保存每台 PC 最近一次上报的工作区与会话摘要，不保存完整历史消息正文。
