# Clip

Clip 是一款本地优先的剪贴板历史工具，支持 Windows 11、Android 和 iPhone。可以离线搜索、预览和收藏文本与图片，也可以按需开启跨设备同步。

| 平台 | 使用方式 | 开发入口 |
| --- | --- | --- |
| Windows 11 x64 | 自动记录复制内容，按 `Ctrl+Alt+B` 唤出面板，点击记录粘贴，也可加入顺序粘贴队列 | [Rust / GPUI Kit](apps/windows-rust-poc/README.md) |
| iOS 18 及以上 | 点系统粘贴按钮导入，点记录旁的复制按钮写回剪贴板。不监听系统剪贴板 | [SwiftUI / ClipCore](apps/ios/README.md) |
| Android | 支持本地历史和可选的 Shizuku 增强捕获 | [Kotlin / Compose](apps/android/) |

**Windows 新功能统一在 Rust 版开发。** 旧版 WinUI 3 已弃用，仅做维护。Rust 版使用独立的本地数据库和设备身份，切换前请从托盘退出旧版，使用 LAN 时需重新配对。

## 快速开始

### Windows

安装 rustup、Visual Studio C++ x64 构建工具和 Windows SDK。在仓库根目录打开 PowerShell，首次构建时安装指定的 Rust 工具链。

```powershell
rustup toolchain install 1.100.1 --profile minimal
.\apps\windows-rust-poc\build.cmd
.\apps\windows-rust-poc\target\debug\clip-poc.exe
```

启动后从托盘或用快捷键打开面板。历史和偏好设置保存在 `%LOCALAPPDATA%\ClipRustPoc\history.sqlite3`。目录和程序名沿用原型时期的命名。更多操作见 [Windows 使用说明](apps/windows-rust-poc/README.md)。

### iPhone

用 Xcode 27 打开 [Clip.xcodeproj](apps/ios/Clip.xcodeproj/)，选择 Clip 和 iPhone 模拟器运行。真机安装需配置自己的签名团队，也可按[测试包下载说明](apps/ios/README.md#下载真机测试包)获取未签名 IPA 后自行重签。详见 [iOS 安装与使用说明](apps/ios/README.md)。

### Android

在仓库根目录运行 `.\scripts\Build-Android.ps1`，从 `artifacts/Clip-Android/` 获取调试 APK。基础功能无需 Shizuku。

## 跨设备同步与文件传输

同步默认关闭。启用前请检查历史中的敏感内容。LAN 和 WebDAV 二选一，两者都会合并已有和新增的文本、图片、收藏与删除记录。队列、来源应用和设置留在本机。

- **LAN** 在电脑上开启「允许新设备配对」，从另一台设备发现电脑或输入其 HTTPS 地址，核对两端六位码后确认。配对后可单独发送文件或文件夹，由接收方选择保存目录。
- **WebDAV** 各端需使用相同的协议版本和远端目录。Rust 和 iOS 新配置默认使用 v2（`clipboard/v2/`）。Android 当前使用 v1，需要与 Android 同步时请保留 v1 仓库。WebDAV 只更新历史，不写入系统剪贴板，也不提供端到端加密。

开发命令、互操作测试和协议索引见 [AGENTS.md](AGENTS.md)。
