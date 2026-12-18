# Agent Remote Control

**English** · [简体中文](README.zh-CN.md)

Agent Remote Control (ARC) lets you use an Android phone to browse Codex and Antigravity conversations from your own computers, follow task progress, and start or resume work in authorized workspaces. The PC client runs in the background and syncs with the phone through a self-hosted ARC server.

## Components

| Component | What it does | Stack |
| --- | --- | --- |
| Android | Create an account, pair computers, search conversations, and view command results and media | Kotlin, Jetpack Compose, OkHttp, Media3 |
| PC | Detect local tools, read desktop conversations, manage workspace access, and run commands from the phone | .NET 9 and Avalonia, with a desktop app and CLI |
| Server | Manage accounts and devices, relay commands, and sync device presence and session snapshots | ASP.NET Core, SQLite |

```mermaid
flowchart LR
    A["Android phone"] <-->|HTTPS| S["Self-hosted ARC server"]
    P["Windows / Linux PC client"] <-->|HTTPS| S
    P <--> C["Local Codex"]
    P <--> G["Local Antigravity"]
```

## Requirements

| Use case | Requirements |
| --- | --- |
| Build the server or PC client | .NET 9 SDK with access to NuGet |
| Run the PC client | Windows 11 or Ubuntu 24.04 x64 with a desktop environment. Install and sign in to each tool you want to use. |
| Build Android | JDK 17 and Android SDK Platform 35. The repository includes the Gradle 8.9 Wrapper. |
| Run Android | Android 8.0 (API 26) or later |
| Host the server | A Linux host, a domain, and HTTPS. For an Nginx TLS configuration, see the [deployment guide](deploy/README.md). |

## Quick start

Start the server from the repository root. It listens on `127.0.0.1:5080` by default.

```sh
dotnet run --project src/Server/Server.csproj
```

In another terminal, check the server and start the PC client.

```sh
curl http://127.0.0.1:5080/healthz
dotnet run --project src/PcClient/PcClient.Desktop/PcClient.Desktop.csproj
```

1. **Set the server URL.** For local development, use `http://127.0.0.1:5080` on the PC and `http://10.0.2.2:5080` in a debug build running on an Android emulator on that PC. For a physical phone, use the HTTPS URL of your ARC server. Android release builds require HTTPS.
2. **Create an account and pair your computers.** On Android, open My Computers (「我的电脑」) and select Add Computer (「添加电脑」) to create a one-time invite code. Enter the server URL and code on the PC, then select Pair and Sync (「配对并同步」). Repeat for each computer. Each PC stores its own device ID and belongs to the account that paired it.
3. **Allow remote tasks.** On the PC, use Quick Authorize (「一键授权」) under Remote Task Permissions (「远程任务权限」) for detected Codex workspaces. To authorize a specific folder for either tool, open Advanced (「高级」) → Workspace and Security Permissions (「工作区与安全授权」). Enable full-device access (「整机授权」) if tasks need access outside those workspaces. Closing the window can leave the PC client syncing in the background.
4. **Browse conversations and send tasks.** Select a computer on your phone. Open Conversations (「对话」) to search by title or filter by Codex or Antigravity. Open a conversation to read its history, view images or videos, or send a follow-up. Use New Task (「新建任务」) to start separate work. Open Tasks (「任务」) to see command results and unsent drafts.

## Voice commands and desktop results

Open a conversation or start a new task. Tap the microphone, dictate the instruction, then check the editable text before sending. In an existing conversation, the send button continues the selected session. Confirm the computer and project before sending. If you use a single authorized Antigravity folder, its path must match the desktop project. A project with multiple roots may require a separate workspace selection.

- **Phone recognition (本机语音)** uses the Android speech service. If the device has no compatible recognizer, select **PC recognition (电脑高精度)**. Allow microphone access, tap the microphone again to stop recording, and wait for the transcript. Cancel recording to discard the clip. Cancel transcription to stop waiting for the result.
- **PC recognition** relays the audio through your ARC server to the selected online computer. The server holds pending audio in memory. Use a local recognition command under Advanced on the PC or set `ARC_SPEECH_CMD`. For example, `whisper-cli -m "/path/to/ggml-small.bin" -l {language} -f {input} --no-timestamps` needs a local model and FFmpeg for conversion. If no CLI is detected, ARC can use Python with `faster-whisper` and a compatible model already in the Hugging Face cache. The Android client currently requests Chinese transcription.
- **Desktop output** can include formatted text, code, tables, commands, exit codes, and file changes when available. Tap an attachment to zoom in or play a video. The viewer also has save and share controls. Keep the PC online while ARC reads files. FFmpeg enables video posters. The default per-file limit is 256 MiB and the server quota applies across attachments.

## Build

### PC and server

```sh
dotnet build src/Server/Server.csproj
dotnet build src/PcClient/PcClient.sln
```

Build a self-contained Windows PC client. For Ubuntu x64, use the `linux-x64` runtime identifier and a separate output directory.

```sh
dotnet publish src/PcClient/PcClient.Desktop/PcClient.Desktop.csproj -c Release -r win-x64 --self-contained true -o publish/pc-windows
```

Build a self-contained Linux x64 server.

```sh
dotnet publish src/Server/Server.csproj -c Release -r linux-x64 --self-contained true -o publish/server-linux
```

### Android

Run the following from `android/`. The first build downloads Gradle and project dependencies.

```powershell
.\gradlew.bat :app:assembleDebug :app:testDebugUnitTest
```

On macOS or Linux, run `./gradlew :app:assembleDebug :app:testDebugUnitTest`. The debug APK is at `android/app/build/outputs/apk/debug/app-debug.apk`. Updating an installed app requires the same package name and signing key. Keep your signing key in your own release environment.

### Server URL and configuration

Configure the server through environment variables such as `Server__DatabasePath`. The default database is `data/agent-remote-control.db` relative to the server's working directory. [Example environment file](deploy/env/server.env.example)

Set `ARC_DEFAULT_SERVER_URL` before starting the PC client or before building Android to prefill your server URL. In PowerShell, run `$env:ARC_DEFAULT_SERVER_URL = "https://arc.example.com"` with your own domain. To migrate a saved URL to this address, also set `ARC_LEGACY_SERVER_URL` to the old URL. Paired clients normally use their saved address.

## Data and runtime behavior

- **Accounts and devices.** Each account can access its own devices and revoke a device's credentials by removing it. The server stores salted password hashes. The phone and PC use separate device credentials.
- **History and attachments.** The online PC reads conversation history and attachments on demand. Android previews PNG, JPEG, GIF, and WebP images and plays MP4 and WebM videos, subject to file-size limits and device codec support. Archived desktop conversations are hidden.
- **Task status and commands.** Updates depend on the PC client running and on the status available from the local tool. Resuming a desktop conversation depends on the tool version, its original workspace, and granted permissions. The Android app syncs updates while in the foreground.
- **Deployment and data.** ARC uses a dedicated systemd service, database directory, and virtual host. Keep runtime configuration, credentials, databases, logs, signing keys, and deployment records on your own computer or server.

## Verification

Build the server and PC client from the repository root before running these checks. They use temporary services, databases, and test data.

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

Run `:app:testDebugUnitTest` for Android unit tests. For end-to-end testing on a Windows Android emulator, see the [emulator verification script](tests/verify_android_cloud.py).

## Project directories

- [Android app](android/README.md)
- [PC desktop app and CLI](src/PcClient/README.md)
- [Tool adapters](src/AgentAdapters/README.md)
- [Server](src/Server/README.md)
- [Deployment and operations](deploy/README.md)
