# Android 客户端

Kotlin、Jetpack Compose 和 Material 3。负责账号登录、电脑配对、查询会话和任务回执、预览图片以及播放结果视频。

## 构建与联调

准备 JDK 17 和 Android SDK Platform 35。在本目录执行以下命令。

```powershell
.\gradlew.bat :app:assembleDebug :app:testDebugUnitTest
```

macOS 或 Linux 使用 `./gradlew :app:assembleDebug :app:testDebugUnitTest`。APK 输出在 `app/build/outputs/apk/debug/app-debug.apk`。同机模拟器可用 `http://10.0.2.2:5080` 访问 Windows 主机上的本地 Server。线上使用自己部署的 HTTPS Server。可以在构建前通过 `ARC_DEFAULT_SERVER_URL` 预填地址。

`debug` 使用独立包名并允许本机 HTTP。覆盖安装需要与已安装版本使用相同的包名和签名，正式变体只允许 HTTPS。

## 交互和同步

- 登录后从「我的电脑」添加或选择设备。进入设备可筛选对话、读历史和继续任务，在「任务」页查看草稿及回执。
- 首页请求当前账号的设备概览。详情页按需同步当前电脑。聚合接口支持 ETag，临时失联期间保留已加载的画面，恢复后继续同步。
- 回执独立刷新，指令使用 `commandId` 保证重试时的幂等性。历史由在线 PC 提供，媒体列表在打开附件页时载入。
- 手机凭据由 Android Keystore 保护。正式部署和账号边界见 [项目 README](../README.md)。

## 源码入口

| 内容 | 源码 |
| --- | --- |
| 应用入口和生命周期 | [MainActivity.kt](app/src/main/java/com/agentremotecontrol/app/MainActivity.kt) |
| 同步、历史与回执 | [MainViewModel.kt](app/src/main/java/com/agentremotecontrol/app/ui/MainViewModel.kt) |
| 设备列表与详情 | [PcListScreen.kt](app/src/main/java/com/agentremotecontrol/app/ui/PcListScreen.kt) · [PcDetailScreen.kt](app/src/main/java/com/agentremotecontrol/app/ui/PcDetailScreen.kt) |
| 对话和附件 | [SessionConversationScreen.kt](app/src/main/java/com/agentremotecontrol/app/ui/SessionConversationScreen.kt) · [SessionMediaDialog.kt](app/src/main/java/com/agentremotecontrol/app/ui/SessionMediaDialog.kt) |
| API 与单元测试 | [ApiClient.kt](app/src/main/java/com/agentremotecontrol/app/data/ApiClient.kt) · [测试目录](app/src/test/java/com/agentremotecontrol/app) |
