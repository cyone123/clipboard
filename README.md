# Clip

Windows 11 原生剪贴板历史工具。C# / WinUI 3 / SQLite，本地优先。

## 开发

安装 .NET SDK 8.0.427（x64）及 Windows 10/11 SDK。在 Windows 上运行：

```powershell
dotnet build apps/windows/Clipboard.App -p:Platform=x64
dotnet run --project apps/windows/Clipboard.App -p:Platform=x64
```

用户目录安装的 SDK 可通过 `$env:LOCALAPPDATA\Microsoft\dotnet\dotnet.exe` 调用。

## 规划

- [需求与架构](docs/clipboard-app-prd-architecture-v1.md)
- [P1 开发计划](docs/windows-p1-development-plan.md)
- [开发记录](docs/windows-p1-progress.md)
- [WinUI 3 内存优化记录（待实施）](docs/windows-memory-optimization.md)
- [当前版本内存测量基线](docs/windows-memory-baseline-2026-11-02.md)
- [使用与验收说明](docs/windows-mvp-user-guide.md)

本地 MVP 不包含队列、跨端同步或 Android。

## 测试包

运行 `scripts/Publish-Windows.ps1`，输出自包含目录 `artifacts/Clip-Windows-x64/`。保留整个目录并启动 `Clipboard.App.exe`。默认 `Ctrl+Alt+V` 唤出浮窗，托盘右键退出。

轻量自检：`dotnet run --project tests/Clipboard.SelfTest`。发布程序支持 `--smoke-test`，使用临时数据检查启动资源，不读取或修改实际剪贴板。
