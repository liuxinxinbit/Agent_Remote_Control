# Agent Remote Control

[English](README.md) · **简体中文**

Agent Remote Control（ARC）让你用 Android 手机查看自己电脑上的 Codex、Antigravity 对话，跟踪任务状态，并发起或继续已授权的任务。电脑上的客户端后台运行，手机和电脑通过自建 ARC Server 同步。

## 三端组成

| 组件 | 用途 | 技术栈 |
| --- | --- | --- |
| Android | 注册登录、设备配对、搜索对话、查看任务回执和媒体 | Kotlin、Jetpack Compose、OkHttp、Media3 |
| PC | 发现本机工具、读取桌面对话、管理工作区授权、接收和执行指令 | .NET 9、Avalonia，提供桌面应用和 CLI |
| Server | 管理账号与设备、转发指令、同步在线状态及快照 | ASP.NET Core、SQLite |

```mermaid
flowchart LR
    A["Android 手机"] <-->|HTTPS| S["自建 ARC Server"]
    P["Windows / Linux PC 客户端"] <-->|HTTPS| S
    P <--> C["本机 Codex"]
    P <--> G["本机 Antigravity"]
```

## 环境要求

| 场景 | 要求 |
| --- | --- |
| 构建 Server 或 PC | .NET SDK 9，能访问 NuGet |
| PC 端运行 | Windows 11 或具备桌面环境的 Ubuntu 24.04 x64。本机安装并登录要操作的工具 |
| 构建 Android | JDK 17、Android SDK Platform 35。仓库内附 Gradle 8.9 Wrapper |
| Android 运行 | Android 8.0（API 26）及以上 |
| 自建线上 Server | Linux 主机、域名和 HTTPS。可用 Nginx 终止 TLS，配置见 [部署与运维](deploy/README.md) |

## 快速开始

在仓库根目录启动 Server。默认仅监听本机的 `127.0.0.1:5080`。

```sh
dotnet run --project src/Server/Server.csproj
```

服务启动后，另开终端检查连接并启动 PC 客户端。

```sh
curl http://127.0.0.1:5080/healthz
dotnet run --project src/PcClient/PcClient.Desktop/PcClient.Desktop.csproj
```

1. **设置服务器地址。** 本机联调时 PC 使用 `http://127.0.0.1:5080`，同机 Android 模拟器的调试版使用 `http://10.0.2.2:5080`。真实手机和线上环境使用自建的 HTTPS 地址。正式 Android 版本要求 HTTPS。
2. **注册并配对电脑。** 在 Android 的「我的电脑」选择「添加电脑」生成一次性邀请码。在 PC 客户端填入服务器地址和邀请码，点击「配对并同步」。添加多台电脑时重复此步骤。每台客户端创建并保存独立设备 ID，设备归当前账号管理。
3. **授权任务执行。** 在 PC 的「远程任务权限」中，点击「一键授权」可允许访问检测到的 Codex 工作区。要给 Codex 或 Antigravity 授权指定目录，打开「高级」→「工作区与安全授权」。需要访问整台电脑时，可开启「整机授权」。关闭窗口后可让 PC 客户端继续在后台同步。
4. **查看对话和执行任务。** 手机端选中电脑后，在「对话」按标题搜索，或按 Codex、Antigravity 筛选。打开对话可翻历史、查看图片和视频或继续任务。点击「新建任务」可开始独立任务。「任务」页集中显示回执和未发送草稿。

## 语音下发和桌面结果

打开已有对话或新建任务，点麦克风说出指令。识别出的文字会进入输入框，你可以先修改，再核对电脑和项目，最后点发送。在已有对话中发送会继续该对话。Antigravity 单独授权的目录需与桌面项目路径一致，多根目录项目可能需要单独选择工作区。

- **本机语音**调用 Android 的系统语音识别服务。如果手机没有可用的识别服务，可以切换到**电脑高精度**。允许麦克风权限，再次点麦克风结束录音，等待文字回填。「取消录音」会丢弃这次录音，「取消转写」会停止等待本次结果。
- **电脑高精度**由 ARC 服务中转录音，选中的在线电脑负责识别。服务端在内存中暂存待处理的音频。可以在 PC 端「高级」设置本地识别命令，或配置环境变量 `ARC_SPEECH_CMD`。例如 `whisper-cli -m "/path/to/ggml-small.bin" -l {language} -f {input} --no-timestamps` 需要本地模型和用于音频转换的 FFmpeg。没有检测到命令行工具时，ARC 会尝试使用本机 Python、`faster-whisper` 和已缓存的 Hugging Face 兼容模型。当前 Android 端按中文请求电脑转写。
- **桌面结果**根据原记录展示正文、代码、表格、执行命令、退出码和文件变更。点附件可放大图片或播放视频，查看器提供保存和分享。读取文件时请保持 PC 在线。安装 FFmpeg 后可生成视频封面。单文件默认上限为 256 MiB，附件总量仍受服务端配额限制。

## 构建

### PC 和 Server

```sh
dotnet build src/Server/Server.csproj
dotnet build src/PcClient/PcClient.sln
```

构建 Windows 自包含 PC 客户端。Ubuntu x64 可将运行时标识换成 `linux-x64`。

```sh
dotnet publish src/PcClient/PcClient.Desktop/PcClient.Desktop.csproj -c Release -r win-x64 --self-contained true -o publish/pc-windows
```

构建 Linux x64 自包含 Server。

```sh
dotnet publish src/Server/Server.csproj -c Release -r linux-x64 --self-contained true -o publish/server-linux
```

### Android

在 `android/` 目录运行以下命令。首次构建需要下载 Gradle 和依赖。

```powershell
.\gradlew.bat :app:assembleDebug :app:testDebugUnitTest
```

macOS 或 Linux 使用 `./gradlew :app:assembleDebug :app:testDebugUnitTest`。调试 APK 位于 `android/app/build/outputs/apk/debug/app-debug.apk`。覆盖安装要求包名和签名一致，请按自己的分发流程管理签名密钥。

### 自建地址与配置

服务器配置通过 `Server__DatabasePath` 等环境变量注入，模板见 [环境变量示例](deploy/env/server.env.example)。默认数据库为服务工作目录下的 `data/agent-remote-control.db`。

PC 可在启动前设置 `ARC_DEFAULT_SERVER_URL`，Android 可在构建前设置同名环境变量预填地址。例如在 PowerShell 中使用 `$env:ARC_DEFAULT_SERVER_URL = "https://arc.example.com"`，并把示例域名改成自己的域名。需要把旧地址迁移到该地址时，可同时设置 `ARC_LEGACY_SERVER_URL`。已有配对使用本地保存的地址。

## 数据和运行边界

- **账号和设备**按账号隔离。手机可移除名下设备并撤销其凭据。密码由 Server 加盐哈希保存，手机和 PC 使用各自的设备凭据。
- **历史和附件**由在线 PC 按需读取。支持在手机预览 PNG、JPEG、GIF、WebP 并播放 MP4、WebM，受文件大小和设备解码支持影响。已归档的桌面对话从列表隐藏。
- **状态和指令**依赖 PC 端后台运行及本机工具提供的状态。原生对话能否续发取决于工具的版本、原工作区和授权。手机在 App 前台同步后续状态。
- **部署目录与数据**通过独立 systemd 单元、数据库目录和虚拟站点管理。将运行配置、账号凭据、数据库、日志、安装包签名密钥和真实验收材料留在本机或自己的服务器上。

## 验证

在仓库根目录先完成 PC 和 Server 构建。以下测试使用临时服务、数据库和测试数据。

```sh
python tests/verify_accounts.py src/Server/bin/Debug/net9.0/Server.dll
python tests/verify_transport.py src/Server/bin/Debug/net9.0/Server.dll
python tests/verify_conversation_history.py src/Server/bin/Debug/net9.0/Server.dll
python tests/verify_result_media.py src/Server/bin/Debug/net9.0/Server.dll
python tests/verify_voice_rich_media.py src/Server/bin/Debug/net9.0/Server.dll
python tests/verify_pc_heartbeat.py src/PcClient/PcClient.Cli/bin/Debug/net9.0/PcClient.Cli.dll
python tests/verify_antigravity_run_state.py
python tests/verify_codex_conversation_activity.py src/Server/bin/Debug/net9.0/Server.dll src/PcClient/PcClient.Cli/bin/Debug/net9.0/PcClient.Cli.dll
```

Android 单测使用 `:app:testDebugUnitTest`。Windows 上的模拟器联调入口见 [安卓云端测试脚本](tests/verify_android_cloud.py)。

## 目录导航

- [Android 应用](android/README.md)
- [PC 工作台与 CLI](src/PcClient/README.md)
- [工具适配器](src/AgentAdapters/README.md)
- [Server 源码](src/Server/Program.cs)
- [自建部署和运维](deploy/README.md)
