# 账号隔离与自动识别开发任务

手机首次注册或登录后进入「我的电脑」。一个用户可配对多台电脑，也可从不同手机登录自己的账号。一个 PC ID 同时只属于一个账号。PC 连续同步只需要一次邀请码配对，之后自动恢复连接并识别支持的本地工具。

## 账号与设备接口

| 接口 | 请求与结果 |
| --- | --- |
| `POST /v1/auth/register` | `{username,password,deviceName?}`。成功返回 `201` 和 `{userId,username,deviceId,token}`。 |
| `POST /v1/auth/login` | 同字段，成功返回 `200` 和相同结构。每次登录签发独立手机会话。 |
| `GET /v1/auth/me` | 手机 Bearer 认证，返回 `{userId,username,deviceId}`。 |
| `POST /v1/auth/logout` | 手机 Bearer 认证，撤销当前手机会话，返回 `204`。同一账号的电脑及其他手机继续可用。 |
| `POST /v1/auth/adopt-legacy` | 已登录账号提交 `{legacyToken}`，验证旧版所有者手机凭据后，一次性绑定旧部署尚无归属的设备及数据，返回 `204`。失效旧手机凭据，旧 PC 凭据继续可用。首次注册的账号没有自动继承权限。 |
| `PATCH /v1/pcs/{pcId}` | 手机提交 `{displayName}`，只能为名下电脑改名，返回更新后的 PC 摘要。 |
| `DELETE /v1/pcs/{pcId}` | 手机撤销名下电脑的凭据，使其从列表消失，并结束尚未完成的投递，返回 `204`。 |

现有 PC 配对和通讯接口保持请求字段兼容。Server 将邀请码绑定发行者账号，客户端提交的归属信息不参与授权。旧的全局认领入口在此版本退役，现有账号功能通过独立路径处理迁移。手机通过账号控制名下全部设备。对于另一账号的电脑、快照和指令，下发、读、改名、撤销和回执均返回与资源不存在等价的结果。PC 凭据只接受属于该凭据的 PC ID。手机和 PC 角色不能相互冒用。

用户名使用 3 至 32 字符的 ASCII 可见标识，大小写不敏感，密码接受 8 至 128 字符且保留原始输入。密码经随机盐和标准 PBKDF2-HMAC-SHA256 派生后存储，工作因子至少 600,000 次。会话凭据沿用随机 Token 与摘要存储，登录使用统一错误提示和限速。

## B01 · Server 账号和归属

只写 `src/Server`。用 SQLite 版本迁移增加用户、手机会话和设备归属。所有目标校验在存储查询中使用真实账号 ID，指令幂等按账号隔离，同账号多手机可查询同一回执。撤销后拒绝旧凭据。解绑后同一账号可通过新邀请码重新绑定同一 PC ID，跨账号自动转移禁止。旧版数据保留，迁移只能以旧所有者凭据为证明在事务中完成。

## B02 · Android 简化

只写 `android`。沿用 Keystore 存储 Token，提供一屏注册和登录，成功直接进入电脑首页。首页只保留「添加电脑」、电脑状态卡及账号退出入口。电脑详情展示当前会话和主要操作。改名和移除放入设备菜单。旧账号升级时检测到旧手机凭据，在注册或登录后通过已授权的迁移接口恢复原归属。退出或切换用户时停止旧轮询并清理账号相关快照、草稿、回执与密钥，避免跨账号显示历史。网络失败保留当前账号状态并给出可重试提示。

## B03 · PC 自动识别与简化

只写 `src/PcClient`。正常启动时自动识别工具并更新工作台状态，然后继续现有自动同步。识别顺序包含已配置可用工具、已知官方安装目录及系统 PATH，支持 Windows 用户安装、Windows Codex 商店包的应用资源、Linux 用户安装目录。Antigravity 桌面应用和 `agy` CLI 分开探测。尽量复用 A02 原有协议探测，按工具单列「可接入」「检测到桌面版，CLI 未就绪」「未检测到」。探测不读取已有会话、不触发登录、不自动安装。失败时保留可解释的状态。

普通 PC 界面只保留 ID 短码和复制、Server 地址、一次性配对、连接状态，以及 Codex / Antigravity 的识别结果。默认后台自动轮询，已有工作区和本地配置继续使用。没有工作区时，可在客户端状态目录内创建一个专用受控目录供可用的托管工具使用。同一目录的两个工具使用不同工作区 ID。自定义目录和手工排障收进「高级」，保留暂停远程指令。离线和缺少 CLI 等状态如实展示。已有原生会话接管仍受可用接口限制。

## 独立验收

1. 注册 A 与 B。相同用户名不同大小写拒绝重复，错误密码不能登录。A 的两个手机会话互相独立。
2. 在 A、B 下分别配对两台同名电脑。验证列表、快照、改名、撤销、指令下发、回执查询及 PC 上报均只允许相应归属。相同指令 ID 可在两账号独立使用。
3. 验证 A 退出登录后旧手机 Token 失效，A 的电脑与另一手机可继续使用。撤销设备后旧 PC Token 失效，重复配对同一 PC ID 不会转移至另一账号。
4. 检查旧版数据升级。无旧凭据的新账号看不到旧设备，合法旧所有者可迁移，已有 PC 可继续上报。
5. 在 Windows 与 Ubuntu 验证正常启动自动探测、默认工作区去重和识别结果。额外验证只有桌面版、只有 CLI、两者均缺失的分支。
6. 构建 Windows、Linux 与 Android 内测包。Android 使用真实 Server 路由和单元测试，设备和账号实测独立记录。

## 0.2.0 内测包

[Android APK](artifacts/accounts-preview/agent-remote-control-0.2.0-debug.apk) · [Windows x64 ZIP](artifacts/accounts-preview/agent-remote-control-0.2.0-windows-x64.zip) · [Ubuntu 24.04 x64 DEB](artifacts/accounts-preview/agent-remote-control_0.2.0~preview1_amd64.deb) · [Linux x64 Server](artifacts/accounts-preview/agent-remote-control-0.2.0-server-linux-x64.tar.gz) · [SHA-256](artifacts/accounts-preview/SHA256SUMS.txt)

### 实测结果

| 范围 | 验收结果 |
| --- | --- |
| Server | Windows 和 Ubuntu WSL 通过双账号配对、越权拒绝、账号内幂等、退出登录、撤销设备和重启持久化。Windows 使用旧 Server 生成测试数据库，验证凭旧手机 Token 一次性恢复设备归属、原 PC 凭据和指令历史。 [验收脚本](tests/verify_accounts.py) |
| Windows | 正式商店包路径自动发现 Codex。实机仅装 Antigravity 桌面版时显示 CLI 未就绪，向测试进程提供官方 `agy` 后自动识别并完成协议握手。重复探测没有创建重复工作区。已检查简化首屏。 |
| Ubuntu | 编译并生成 DEB。Ubuntu WSL 的 Linux CLI 自动识别 Codex，并区分缺少 Antigravity 的状态。重复探测未新增工作区。 |
| Android | 构建并校验调试签名，16 项单元测试通过，包括账号接口和输入校验。实际手机安装和蜂窝网络联通待真机验收。 |
| 两账号实机任务 | 在 Windows 注册两个测试账号，各配对一台同名 PC 实例。客户端自动识别工具、建立测试工作区、同步状态。分别通过真实 Codex 与 Antigravity 执行测试任务。两个账号均只收到名下设备的会话结果和指令回执。 |

本批交付为本地内测包。OccSim-Flash 上线按 [部署手册](deploy/README.md) 单独验收。
