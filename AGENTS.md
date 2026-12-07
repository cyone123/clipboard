# AGENTS.md

## 项目概览

Clip:Windows 11 / Android 双端剪贴板历史工具,本地优先。Windows 使用 C# / WinUI 3 / SQLite,Android 使用 Kotlin / Compose Material 3 / Room。双端通过 LAN(自研协议,HTTPS + TLS pin)与 WebDAV 同步;两者互斥,设置中选择关闭/LAN/WebDAV 之一。

- 协议 v1 已冻结,规范见 `protocol/README.md`(LAN)与 `protocol/webdav-v1.md`(WebDAV),共享 Schema 在 `protocol/schema/`,双向量在 `protocol/fixtures/`。修改同步相关行为必须对照这两份规范。
- 阶段性开发计划与验证记录在 `docs/`。

## 常用命令

### Windows (.NET 8, SDK 8.0.427, global.json 固定)

```powershell
# 构建 / 运行(必须带平台)
dotnet build apps/windows/Clipboard.App -p:Platform=x64
dotnet run --project apps/windows/Clipboard.App -p:Platform=x64

# 发布测试包 → artifacts/Clip-Windows-x64/(固定覆盖该目录,构建前先从托盘退出运行中的程序)
scripts/Publish-Windows.ps1
```

本仓库自带 .NET SDK 于 `.tools/dotnet/dotnet.exe`,脚本优先使用它;用户目录安装的 SDK 也可通过 `$env:LOCALAPPDATA\Microsoft\dotnet\dotnet.exe` 调用。

### Android (Gradle,脚本自动设置 JAVA_HOME/ANDROID_HOME/GRADLE_USER_HOME)

```powershell
# 构建 + 单测 + lint,APK 输出到 artifacts/Clip-Android/
scripts/Build-Android.ps1 [-Verify] [-RefreshLocks]
```

### 测试

```powershell
# Windows 单元/自检测试(轻量,首选)
dotnet run --project tests/Clipboard.SelfTest
dotnet run --project tests/Clipboard.SelfTest -- --native-clipboard-test   # 原生剪贴板回归(隔离进程)

# LAN 协议测试
dotnet run --project tests/Clipboard.Lan.Tests

# .NET ↔ Android 跨语言互操作(脚本自动起隔离服务端,再跑 Android Robolectric 测试)
scripts/Test-Lan-Interop.ps1 [-AllTests]     # 默认只跑 LanInteropTest
scripts/Test-WebDav.ps1 [-AllTests]          # WebDAV 版,双向验证日志流与负载
```

测试不是 xUnit/NUnit:两个测试项目都是自写 `Program.cs` 检查器(`Check`/`Reject` 辅助),`Clipboard.Lan.Tests` 还可作 `--interop-server` / `--dav-server` 长驻进程供跨语言测试使用。Android 测试用 Robolectric,单测运行于 `:app:testDebugUnitTest`,可用 `--tests 'com.clipboard.clip.XxxTest'` 跑单个类。

### 发布程序自检开关

`artifacts/Clip-Windows-x64/Clipboard.App.exe --smoke-test`(临时数据,不碰真实剪贴板)、`--settings-memory-test`(设置页复用 100 次回归)、`--settings-memory-natural`。强制 GC 仅限这些隔离诊断流程。

## 架构

### Windows(apps/windows,RootNamespace `Clip`)

- `Clipboard.App` 依赖 `Clipboard.Lan`(同步协议实现)。MainWindow 按 partial class 拆分(`Queue` / `Selection` / `Filters` / `InteractionChecks` / `MemoryChecks`)。
- 分层:`Domain/`(HistoryItem、PasteQueue、AppSettings)→ `Application/`(HistoryService、CaptureQueue、LanManager、WebDavManager、BoundedLruCache)→ `Storage/`(HistoryRepository 及其 Lan/WebDav partial、ImageStore、PasteQueueRepository,SQLite via Microsoft.Data.Sqlite)→ `Platform/`(ClipboardAccess、DibCodec、PasteInput、Native,Win32 互操作)→ `UI/`(SettingsPage、同步设置控件、缩略图呈现)。
- 关键机制:复制捕获经 CaptureQueue 入队;粘贴队列 `Ctrl+Alt+Q` 开始/结束、`Ctrl+Alt+J` 下一项、`Ctrl+Alt+K` 回退,快捷键可在设置中修改;自动收集按相邻复制间隔分组(默认 30 秒),见 `docs/windows-automatic-queue.md`。
- 内存敏感:BoundedLruCache 管缩略图,图片解码有上限(见 `docs/windows-memory-optimization.md` 与内存基线文档);改动涉及位图/缓存时注意既有测量基线,可用 `scripts/Measure-Memory.ps1` + `Summarize-Memory.py`。

### Android(apps/android,namespace `com.clipboard.clip`)

- `data/`(Room:ClipDatabase、LocalHistoryRepository、PrivateBlobStore)→ `domain/`(History、PasteQueue)→ `lan/` 与 `sync/`(与 .NET `Clipboard.Lan` 对应的双端实现)→ `platform/`(剪贴板捕获、Shizuku 增强、ImageProvider)→ `ui/`(Compose)。
- Shizuku 增强为可选能力(增强捕获服务、生命周期管理),基础 MVP 不依赖它。

### 同步协议核心(双端镜像实现)

- 事件模型:`change.v1.json` 定义事件;内容按 SHA-256 寻址;生命周期(lifecycle)是按 contentId 的 observed-remove 集合,墓碑支配后续重放;收藏是 LWW 寄存器,序为 (logicalCounter, originDeviceId)。队列、设置、来源应用不同步。
- WebDAV:每上传设备独立日志流,批次最多 64 条 / 256 KiB,每 256 批分桶;先持久冻结 → 上传临时文件 → 回读验证 → MOVE 发布 → 更新 head → 提交本地进度。正文可用性与事件接收相互独立。
- 两侧实现必须保持对称:改 `Clipboard.Lan/*.cs`(Windows)通常需同步改 Android 的 `lan/` 或 `sync/` 包,并跑 `scripts/Test-Lan-Interop.ps1` 或 `scripts/Test-WebDav.ps1` 验证跨语言一致性。

## 约定

- NuGet 与 Gradle 锁文件均已提交;Gradle 依赖变更需 `--write-locks` 刷新(经 `Build-Android.ps1 -RefreshLocks`)。
- Room schema 导出至 `apps/android/app/schemas`,数据库升级需新增迁移并更新 schema。
