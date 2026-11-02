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

本地 MVP 不包含队列、跨端同步或 Android。
