# AGENTS.md

## 开发范围

Clip 是本地优先的 Windows 11、iOS 和 Android 剪贴板历史工具。平台代码在 `apps/`，共享协议在 `protocol/`，阶段计划和验证记录在 `docs/`。

- Windows 默认修改 `apps/windows-rust-poc/`。目录和二进制保留原型命名，Rust 版承担后续功能开发。
- **旧 WinUI 3 客户端（`apps/windows/`）已弃用，仅做维护。** 新功能无需向旧版移植。部分互操作测试仍使用 .NET 隔离服务。
- iOS 在 `apps/ios/`，Android 在 `apps/android/`。涉及跨端行为时，按各端支持的协议版本核对实现。

以下命令均从仓库根目录运行。

## Windows · Rust / GPUI Kit / Win32 / SQLite

需要 rustup、Visual Studio C++ x64 工具和 Windows SDK。`build.cmd` 初始化 MSVC x64 环境并按 `Cargo.lock` 构建。

```powershell
rustup toolchain install 1.100.1 --profile minimal
.\apps\windows-rust-poc\build.cmd
.\apps\windows-rust-poc\target\debug\clip-poc.exe
.\apps\windows-rust-poc\build.cmd verify
```

- `src/main.rs` 协调应用生命周期和后台任务。`native.rs`、`clipboard.rs` 处理托盘、热键和系统剪贴板。`panel.rs`、`panel/`、`appearance.rs`、`placement.rs` 负责界面、外观与窗口位置。
- `store.rs`、`content.sql`、`retention.rs` 负责持久化与清理。自动清理保留收藏和队列快照，不向其他设备传播删除。测试使用隔离数据，避免操作用户的 `%LOCALAPPDATA%\ClipRustPoc\history.sqlite3`。
- `lan/` 实现配对、同步和文件传输，`dav/` 实现 WebDAV。隐藏或释放面板时保持托盘监听和已启用的同步。
- `build.cmd verify` 执行构建、Rust 测试和窗口自检。日志在 `apps/windows-rust-poc/target/smoke.log`。涉及显隐和重建时，另见 [Windows 连续显隐回归](apps/windows-rust-poc/README.md#连续显隐回归)。

## iOS · SwiftUI / ClipCore / SQLite

- `apps/ios/Clip/` 包含 SwiftUI 页面、系统剪贴板和网络接入。仅在用户操作时导入或复制，不监听剪贴板，不实现粘贴队列。自动同步仅在前台运行。
- `apps/ios/Sources/ClipCore/` 是 Swift Package 核心代码，负责历史、事件合并、配对、WebDAV 和文件传输。测试见 `apps/ios/Tests/`。
- Windows 安装 Swift、MSVC x64 和 Windows SDK 后运行 `.\scripts\Test-iOS.ps1` 验证核心逻辑。该测试不覆盖 Apple SDK 编译或真机交互。

macOS 使用 Xcode 27 验证 Swift 包和模拟器构建。签名、IPA 和真机核对步骤见 [iOS README](apps/ios/README.md)。

```sh
swift test --package-path apps/ios
xcodebuild -project apps/ios/Clip.xcodeproj -scheme Clip -configuration Debug \
  -destination 'generic/platform=iOS Simulator' CODE_SIGNING_ALLOWED=NO build
```

## Android · Kotlin / Compose Material 3 / Room

命名空间为 `com.clipboard.clip`。`data/`、`domain/` 管理历史与队列，`platform/` 负责捕获和可选的 Shizuku 增强，`lan/`、`sync/` 负责互通，`ui/` 为 Compose 界面。

运行 `.\scripts\Build-Android.ps1 -Verify` 构建 APK、执行单测和 lint。Gradle 依赖变更时加 `-RefreshLocks`。Room 升级需新增迁移并更新 `apps/android/app/schemas/`。

## 同步协议与互操作验证

- LAN 与 WebDAV 互斥。修改前查阅 [LAN v1](protocol/README.md)、[WebDAV v1](protocol/webdav-v1.md) 或 [WebDAV v2](protocol/webdav-v2.md)。文件传输走 LAN，参照 [单文件 v1](protocol/file-transfer-v1.md) 和 [批量传输 v2](protocol/file-transfer-v2.md)。
- 共享 Schema 在 `protocol/schema/`，测试向量在 `protocol/fixtures/`。内容按 SHA-256 寻址，删除墓碑阻止已删除的生命周期被重放恢复，收藏按 `(logicalCounter, originDeviceId)` 决定先后。队列、设置和来源应用不同步。
- WebDAV 先持久化冻结批次，发布 Head 后再提交本地进度。事件接收和正文可用性分别跟踪。Rust 和 iOS 新配置默认 v2，保留 v1 兼容路径。Android 当前使用 v1。迁移到独立的 v2 目录，保留旧库。
- 修改 LAN 或文件传输后运行 `.\apps\windows-rust-poc\test-android.ps1`。修改 WebDAV 后运行 `.\apps\windows-rust-poc\test-webdav.ps1`，需要 .NET SDK 和 Android 工具链。涉及 iOS 时同时运行 ClipCore 测试。
- 验证记录区分本地单测、隔离互操作、平台构建和真机验收。发现、防火墙、后台行为和系统剪贴板交互需在对应环境核对。
