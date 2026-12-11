# Agent Remote Control Server 部署与运维

## 部署入口

使用自己的域名、TLS 证书、Nginx 虚拟站点、systemd 单元和 SQLite 数据目录。完成部署后，在手机和 PC 上填写同一个 HTTPS 地址。

应用默认监听宿主机回环地址 `127.0.0.1:5080`。将模板中的 `arc.example.com` 和证书路径替换为本次部署的值。 [服务安装脚本](install-server.sh) · [Nginx HTTPS 模板](nginx/agent-remote-control.conf.example)

---

## 1. 交付文件与入口清单

| 文件 | 用途 | 目标宿主机参考路径 |
| --- | --- | --- |
| `deploy/README.md` | 本文档：目录隔离、配置、在线备份、验证、回滚与 OccSim 站点验收说明 | 运维参考文档 |
| `deploy/env/server.env.example` | 监听地址、数据库与配对配置模板 | `/etc/agent-remote-control/server.env` |
| `deploy/systemd/agent-remote-control.service.example` | 独立 `systemd` 服务单元模板（低权限账号与沙箱加固） | `/etc/systemd/system/agent-remote-control.service` |
| `deploy/nginx/agent-remote-control.conf.example` | 独立 Nginx HTTPS 虚拟站点与 TLS 终止范例 | `/etc/nginx/sites-available/agent-remote-control.conf`（或 `/etc/nginx/conf.d/`） |

---

## 2. 隔离架构与目录规划（`lib`/`var` 独立账号示例）

为确保与同机已有的 **OccSim / OccSim-Flash** 服务完全隔离，本模板采用独立系统账号、独立目录、独立端口与独立 Nginx 虚拟站点：

| 维度 | 默认示例值 | 隔离说明 |
| --- | --- | --- |
| 系统账号 / 组 | `arc-server` / `arc-server` | 无登录 Shell（`/usr/sbin/nologin`），不与 OccSim 共用账号 |
| 程序发布目录 | `/usr/local/lib/agent-remote-control/releases/<release-id>` | 按版本存放发布产物（默认自包含可执行文件 `Server`；框架依赖发布时含 `Server.dll`），运行时只读 |
| 当前版本软链 | `/usr/local/lib/agent-remote-control/current` | 指向当前生效版本目录，支持秒级原子回滚 |
| 运行时数据目录 | `/var/lib/agent-remote-control/data/` | 存放 SQLite 数据库 `agent-remote-control.db` 及其 `-wal` / `-shm` 文件 |
| 配置文件目录 | `/etc/agent-remote-control/` | 存放 `server.env`（权限 `root:arc-server`，`0640`） |
| 在线备份目录 | `/var/backups/agent-remote-control/` | 存放 SQLite 在线备份与校验记录（权限 `arc-server:arc-server`，`0750`） |
| 后端监听地址 | `http://127.0.0.1:5080` | 仅监听本机回环；TLS 由独立 Nginx 虚拟站点终止 |
| 示例域名 | `arc.example.com` | 占位域名，独立于 OccSim 虚拟站点（如 `occsim.example.com`） |

---

## 3. 构建与发布前准备（供发布任务参考）

### 3.1 本地构建与发布产物

服务端项目为 `src/Server/Server.csproj`（.NET 9），默认交付为 **Linux 自包含发布（self-contained）**，输出可执行文件 `Server`，对应 `systemd` 模板中的默认 `ExecStart=/usr/local/lib/agent-remote-control/current/Server`：

```bash
dotnet publish src/Server/Server.csproj \
  -c Release \
  -r linux-x64 \
  --self-contained true \
  -o ./publish/arc-server-<release-id>
```

> **框架依赖发布（framework-dependent）运行方式说明**：若目标主机已安装 ASP.NET Core 9.0 Runtime 且希望采用框架依赖发布（输出程序集 `Server.dll`），可使用 `dotnet publish src/Server/Server.csproj -c Release -o ./publish/arc-server-<release-id>` 构建，并同步将 `systemd` 单元中的 `ExecStart` 调整为 `/usr/bin/dotnet /usr/local/lib/agent-remote-control/current/Server.dll`（确认宿主机 `/usr/bin/dotnet` 路径一致）。

### 3.2 创建独立账号与目录（宿主机执行步骤示例）

```bash
# 1. 创建无登录权限的独立系统账号
sudo useradd --system --user-group --home-dir /var/lib/agent-remote-control \
  --shell /usr/sbin/nologin arc-server

# 2. 创建 lib / var / etc / backups 目录并设定最小权限
sudo install -d -o root -g root -m 0755 /usr/local/lib/agent-remote-control/releases
sudo install -d -o arc-server -g arc-server -m 0750 /var/lib/agent-remote-control
sudo install -d -o arc-server -g arc-server -m 0750 /var/lib/agent-remote-control/data
sudo install -d -o root -g arc-server -m 0750 /etc/agent-remote-control
sudo install -d -o arc-server -g arc-server -m 0750 /var/backups/agent-remote-control
```

### 3.3 部署程序、环境文件与 systemd 单元

```bash
# 1. 上传发布产物至版本目录并切换 current 软链
sudo cp -r ./publish/arc-server-<release-id> \
  /usr/local/lib/agent-remote-control/releases/<release-id>
sudo chown -R root:root /usr/local/lib/agent-remote-control/releases/<release-id>
sudo ln -sfn /usr/local/lib/agent-remote-control/releases/<release-id> \
  /usr/local/lib/agent-remote-control/current

# 2. 复制并编辑环境变量文件（确保端口不与现有服务冲突）
sudo cp deploy/env/server.env.example /etc/agent-remote-control/server.env
sudo chown root:arc-server /etc/agent-remote-control/server.env
sudo chmod 0640 /etc/agent-remote-control/server.env

# 3. 安装并加载 systemd 单元
sudo cp deploy/systemd/agent-remote-control.service.example \
  /etc/systemd/system/agent-remote-control.service
sudo systemctl daemon-reload
sudo systemctl enable --now agent-remote-control.service
```

---

## 4. 关键安全与运维规范

### 4.1 账号与设备配对

在 Android 注册或登录，在「我的电脑」发出一次性邀请码。PC 填写 Server 地址和邀请码后自动同步。每张邀请码和其配对设备都归签发账号，Server 根据凭据校验归属。

从单用户版本升级前备份 SQLite，保留原所有者手机的本地凭据。原手机升级后登录账号，应用可以用原凭据完成一次性设备归属迁移。先在数据库副本上演练迁移，再操作实际数据库。 [账号接口与验收](../ACCOUNT_AUTOMATION_PLAN_CN.md)

### 4.2 TLS 终止与 Nginx 独立虚拟站点

1. **后端零公网暴露**：Kestrel 仅绑定 `http://127.0.0.1:5080`，不得修改为 `0.0.0.0`。
2. **TLS 终止**：在 Nginx 中启用 `TLSv1.2` / `TLSv1.3`、HSTS 与基础安全响应头；证书路径替换为目标域名的真实证书（如 Let's Encrypt / ACME 签发）。
3. **站点隔离与生效检查**：
   ```bash
   sudo cp deploy/nginx/agent-remote-control.conf.example \
     /etc/nginx/sites-available/agent-remote-control.conf
   # 编辑替换 arc.example.com 与证书路径
   sudo ln -sfn /etc/nginx/sites-available/agent-remote-control.conf \
     /etc/nginx/sites-enabled/agent-remote-control.conf
   sudo nginx -t
   sudo systemctl reload nginx
   ```
4. **轮询模式说明**：Nginx 模板仅配置 HTTP/1.1 反向代理 `/v1/`，未开启 `Upgrade` / `WebSocket` 透传；如需升级至 WSS，须在后续阶段经独立评审后变更配置。

### 4.3 健康检查仅供维护

- 服务端提供 `GET /healthz`（返回 `200 {"status":"ok"}`），仅用于本机运维探活与发布校验。
- **推荐方式**：在宿主机直接访问回环端口：
  ```bash
  curl -fsS http://127.0.0.1:5080/healthz
  ```
- **公网隔离**：Nginx 模板中的 `location = /healthz` 默认配置为 `allow 127.0.0.1; allow ::1; deny all;`，确保公网无法直接探测内部健康检查端点。

### 4.4 SQLite WAL 在线备份与恢复

服务端 SQLite 默认启用 **WAL（Write-Ahead Logging）** 模式，**严禁在服务运行期间直接 `cp` 数据库文件**（可能导致主库与 `-wal` 不一致而损坏）。

#### 在线安全备份（无需停服）

使用 `sqlite3` 内置 `.backup` API 执行一致性在线热备，并校验完整性：

```bash
BACKUP_TS=$(date -u +%Y%m%dT%H%M%SZ)
BACKUP_FILE="/var/backups/agent-remote-control/arc-${BACKUP_TS}.db"

sudo -u arc-server sqlite3 /var/lib/agent-remote-control/data/agent-remote-control.db \
  ".timeout 5000" \
  ".backup '${BACKUP_FILE}'"

# 校验备份文件完整性（期望输出 ok）
sudo -u arc-server sqlite3 "${BACKUP_FILE}" "PRAGMA integrity_check;"

# 限制备份文件权限，并按需清理超过 14 天的历史备份
sudo chmod 0640 "${BACKUP_FILE}"
sudo find /var/backups/agent-remote-control -name "arc-*.db" -mtime +14 -delete
```

#### 离线恢复步骤

```bash
# 1. 停止服务，确保无写入句柄
sudo systemctl stop agent-remote-control.service

# 2. 留存故障现场副本（以防二次排查）
sudo -u arc-server mv /var/lib/agent-remote-control/data/agent-remote-control.db \
  /var/lib/agent-remote-control/data/agent-remote-control.db.broken.$(date -u +%Y%m%dT%H%M%SZ)
sudo -u arc-server rm -f \
  /var/lib/agent-remote-control/data/agent-remote-control.db-wal \
  /var/lib/agent-remote-control/data/agent-remote-control.db-shm

# 3. 恢复目标备份并校验权限
sudo -u arc-server cp /var/backups/agent-remote-control/<target-backup>.db \
  /var/lib/agent-remote-control/data/agent-remote-control.db
sudo chmod 0640 /var/lib/agent-remote-control/data/agent-remote-control.db

# 4. 启动服务并核验健康检查与历史设备/指令状态
sudo systemctl start agent-remote-control.service
curl -fsS http://127.0.0.1:5080/healthz
```

---

## 5. 发布后验证清单

发布任务执行完成后，逐项核验以下内容：

1. **进程与端口隔离**
   - `systemctl status agent-remote-control.service` 为 `active (running)`，运行账号为 `arc-server`。
   - `ss -tlnp | grep 5080` 仅显示 `127.0.0.1:5080`，未绑定 `0.0.0.0` 或 `[::]`。
   - `journalctl -u agent-remote-control.service -n 50 --no-pager` 无异常堆栈，数据库路径指向 `/var/lib/agent-remote-control/data/agent-remote-control.db`。
2. **健康检查与访问控制**
   - 宿主机 `curl -fsS http://127.0.0.1:5080/healthz` 返回 `200 {"status":"ok"}`。
   - 公网访问 `https://<your-domain>/healthz` 返回 `403`。
   - 公网访问 `https://<your-domain>/` 返回 `404`。
   - HTTP 访问 `http://<your-domain>/v1/pcs` 返回 `301` 跳转至 HTTPS。
3. **TLS 与 API 冒烟验证（HTTP 轮询）**
   - 证书链有效且协议为 TLS 1.2 / 1.3。
   - 未携带 Bearer Token 请求 `GET https://<your-domain>/v1/pcs` 返回 `401`。
   - 使用两个测试账号分别配对电脑，验证列表、快照、指令投递、设备撤销和回执的归属隔离。
   - PC 配对、`PUT /v1/pc/snapshot`、`GET /v1/pcs/{pcId}/snapshot`、`POST /v1/commands`、`/ack` 与 `/result` 经 HTTPS 正常完成，服务重启后状态完整保留。
4. **备份可用性验证**
   - 执行一次 4.4 节在线备份命令，`PRAGMA integrity_check;` 返回 `ok`。

---

## 6. 现有 OccSim 站点验收清单（零干扰核验）

在部署**前**（记录基线）、部署**后**及**回滚后**，均须独立验收同机现有的 OccSim / OccSim-Flash 站点，确认未产生任何副作用：

- [ ] **Nginx 配置无冲突**：`sudo nginx -t` 通过，且无 `conflicting server name` 警告；OccSim 站点配置文件的校验和与修改时间未发生变化。
- [ ] **OccSim 服务与端口正常**：OccSim 对应 `systemd` 服务保持 `active (running)`，未发生意外重启；其监听端口与 `5080` 无冲突。
- [ ] **OccSim 业务入口可用**：访问现有 OccSim 站点的 HTTPS 首页与核心接口，HTTP 状态码、TLS 证书与响应内容与部署前基线一致。
- [ ] **目录与资源隔离**：OccSim 数据目录、日志目录权限与内容未被触碰；宿主机内存、CPU 与磁盘空间余量在安全阈值内（`agent-remote-control.service` 已配置 `MemoryMax` 与 `CPUQuota`）。

---

## 7. 独立回滚预案

回滚过程完全独立于 OccSim，按场景分为**版本回退**与**完整下线移除**两种级别：

### 7.1 应用版本回退（保留当前数据或配合备份恢复）

```bash
# 1. 停止当前服务
sudo systemctl stop agent-remote-control.service

# 2. 原子切换 current 软链至上一稳定版本
sudo ln -sfn /usr/local/lib/agent-remote-control/releases/<previous-release-id> \
  /usr/local/lib/agent-remote-control/current

# 3. 若新版本涉及数据库变更且需回退数据，按 4.4 节离线恢复部署前备份

# 4. 重启并核验
sudo systemctl start agent-remote-control.service
curl -fsS http://127.0.0.1:5080/healthz
```

### 7.2 独立停用与完整下线（零影响 OccSim）

```bash
# 1. 仅停用并禁用 Agent Remote Control 服务
sudo systemctl disable --now agent-remote-control.service

# 2. 仅移除 Agent Remote Control 的 Nginx 启用软链，校验后重载 Nginx
sudo rm -f /etc/nginx/sites-enabled/agent-remote-control.conf
sudo nginx -t
sudo systemctl reload nginx

# 3. 确认 5080 端口已释放，且数据/备份目录保留以供审计或后续恢复
#    （除非明确授权销毁数据，否则保留 /var/lib/agent-remote-control 与 /var/backups/agent-remote-control）
```

> 任一回滚动作完成后，均须再次执行第 6 节的 **OccSim 站点验收清单**，确认现有业务完全正常。
