# Clip

Windows 11 / Android 原生剪贴板历史工具，本地优先。Windows 使用 C# / WinUI 3 / SQLite，Android 使用 Kotlin / Compose Material 3 / Room。

已实现 Windows 历史、收藏和顺序粘贴队列。默认 `Ctrl+Alt+Q` 开始/结束收集，`Ctrl+Alt+J` 粘贴下一项，`Ctrl+Alt+K` 回退一项；快捷键均可在设置中修改。

设置中可选择自动收集，按相邻复制间隔分组（默认 30 秒），超时新建前保留一份可恢复的上一队列。默认仍为手动模式，详见[自动队列说明与验证](docs/windows-automatic-queue.md)。

## 开发

安装 .NET SDK 8.0.427（x64）及 Windows 10/11 SDK。在 Windows 上运行：

```powershell
dotnet build apps/windows/Clipboard.App -p:Platform=x64
dotnet run --project apps/windows/Clipboard.App -p:Platform=x64
```

用户目录安装的 SDK 可通过 `$env:LOCALAPPDATA\Microsoft\dotnet\dotnet.exe` 调用。

## 规划

- [P4 LAN 实施计划](docs/lan-p4-development-plan.md)
- [P4 LAN 开发记录](docs/lan-p4-progress.md)
- [P4 LAN 真机验收](docs/lan-p4-acceptance.md)
- [P4 LAN 使用反馈修订](docs/lan-p4-refinements.md)
- [P5 WebDAV 实施计划](docs/webdav-p5-development-plan.md)
- [P5 WebDAV 开发记录](docs/webdav-p5-progress.md)
- [P5 WebDAV 真机验收](docs/webdav-p5-acceptance.md)
- [LAN 配对与使用](docs/lan-user-guide.md)
- [WebDAV 配置与使用](docs/webdav-user-guide.md)

- [需求与架构](docs/clipboard-app-prd-architecture-v1.md)
- [P3 Android 本地 MVP 分阶段开发计划](docs/android-p3-development-plan.md)
- [Android 开发与验证记录](docs/android-p3-progress.md)
- [Android 构建与使用](docs/android-mvp-user-guide.md)
- [Shizuku 增强实施与验证](docs/android-shizuku-progress.md)
- [Shizuku 真机验收表](docs/android-shizuku-acceptance.md)
- [P1 开发计划](docs/windows-p1-development-plan.md)
- [P2 队列开发与验证记录](docs/windows-p2-progress.md)
- [自动队列收集与恢复](docs/windows-automatic-queue.md)
- [开发记录](docs/windows-p1-progress.md)
- [WinUI 3 内存优化记录（待实施）](docs/windows-memory-optimization.md)
- [当前版本内存测量基线](docs/windows-memory-baseline-2026-11-02.md)
- [使用与验收说明](docs/windows-mvp-user-guide.md)

P4 LAN 与 P5 WebDAV 双端同步已实现，真实网络/服务、后台与视觉仍待用户验收。设置中选择关闭/LAN/WebDAV，默认手动WebDAV、可选5分钟自动（Android仅前台）；WebDAV不更新剪贴板，无E2EE或云端自动清理。Android本地MVP及可选Shizuku增强已实现，真机兼容验收由用户执行。构建、阶段证据与包校验见相应记录。

## 测试包

运行 `scripts/Publish-Windows.ps1`，输出自包含目录 `artifacts/Clip-Windows-x64/`。保留整个目录并启动 `Clipboard.App.exe`。默认 `Ctrl+Alt+V` 唤出浮窗，托盘右键退出。

后续构建固定覆盖此目录，不再创建按功能命名的新输出目录。发布前若此目录的程序正在运行，先从托盘退出后再构建。

轻量自检：`dotnet run --project tests/Clipboard.SelfTest`。发布程序支持 `--smoke-test`，使用临时数据检查启动资源，不读取或修改实际剪贴板。

设置页复用回归：`artifacts/Clip-Windows-x64/Clipboard.App.exe --smoke-test --settings-memory-test`。使用临时数据和关闭状态的 LAN，显示测试窗口并反复进入、退出设置 100 次，检查始终复用同一个页面与 LAN 控件、隐藏时停止定时器，以及最终销毁缓存后对象可回收；结果写入包目录的 `settings-memory-result.json` 和 `smoke-result.json`。强制 GC 仅用于此隔离诊断，正常运行不执行。

设置页泄漏原因与修复前后数据见[排查记录](docs/windows-settings-memory-fix-2026-11-06.md)。追加 `--settings-memory-natural` 可在循环期间不主动 GC，仅在末尾验证对象可回收。

设置页首次打开后复用的行为及验证见[设置页复用记录](docs/windows-settings-page-reuse-2026-11-06.md)。

原生剪贴板回归：`dotnet run --project tests/Clipboard.SelfTest -- --native-clipboard-test`。使用独立进程和非交互窗口站的隔离剪贴板，检查自身写回抑制及队列不会循环追加，不触碰用户桌面的剪贴板。
