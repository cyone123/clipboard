# Windows 内存排查（2026-11-05）

后续已根据“重复打开设置”定位并复现实际泄漏，见[设置页内存泄漏修复及对照测试](windows-settings-memory-fix-2026-11-06.md)。以下为前一轮检查记录，其短时待机采样没有覆盖设置页反复导航。

## 结论

确认图片预览存在原生资源未显式关闭的问题，已修复。现有采样不能证明用户观察到的 40 MB → 150 MB 全部来自此处，也不能排除其他原生资源问题。

当前运行进程的托管堆很小，短时待机没有持续增长，因此没有证据把这次占用归因为历史记录或 C# 大数组持续累积。WinUI、图像、运行时、数据库等原生占用仍需通过多轮操作及原生堆分析进一步区分。

## 已修复

- `MainWindow.xaml.cs / RowPreview_Click`：原来关闭预览只清空 `Image.Source` 与对话框内容，没有调用 `SoftwareBitmapSource.Dispose()`。即使输入 `SoftwareBitmap` 已释放，图像源仍有独立的资源生命周期。现在将图像源保留到 `finally`，先解除控件引用，再显式释放，包含设置图像与显示对话框失败的路径。
- `ImageStore.cs / ToStreamAsync`：原来流创建后写入失败时没有释放流；现在异常路径释放后重新抛出。正常路径仍由调用方的 `using` 释放。

微软文档说明，`SoftwareBitmapSource` 实现 `IDisposable`，显式释放可以立即释放关联系统资源，避免等待 GC：[SoftwareBitmapSource](https://learn.microsoft.com/en-us/windows/windows-app-sdk/api/winrt/microsoft.ui.xaml.media.imaging.softwarebitmapsource?view=windows-app-sdk-1.8)。这里属于确定性释放缺口；不能直接称为永久不可回收的泄漏。

## 当前运行进程采样

对象：PID 18828，`artifacts/Clip-Windows-0.4.1-x64/Clipboard.App.exe`，启动时间北京时间 23:43:17。采样对象是修复前已运行的程序，不是修复后的测试包。

北京时间 23:51:40–23:52:14，进程外读取 17 个样本；同时用 dotnet-counters 8.0.547301 收集约 30 秒的 System.Runtime 计数。未操作用户剪贴板、强制 GC、裁剪工作集或重启用户实例。没有通过 UI 确认窗口是否隐藏，样本原始阶段标记为 `unlabeled`。

| 指标 | 观察值 |
| --- | --- |
| 总工作集（包括共享页） | 234.00 → 233.95 MiB |
| 专用工作集 | 84.31 → 84.28 MiB |
| 专用提交 | 111.55 → 111.51 MiB |
| 托管堆（运行时计数，换算 MiB） | 3.45–3.63 MiB |
| GC 提交 | 8.53 MiB |
| 已加载程序集 | 105，采样期间不变 |
| 句柄（首尾） | 1424 → 1415 |

大部分专用提交不属于 GC 已提交内存，但差值不能直接等同于泄漏量。工作集、专用工作集、专用提交是不同指标，不能相互替代或跨口径比较。诊断工具附加也会产生一定开销。

原始记录位于 Git 忽略的 `artifacts/memory-investigation/idle-live/`（含程序哈希、Git 状态、外部采样 CSV）及 `artifacts/memory-investigation/idle-runtime.csv`。此前另有 15 秒预采样 `artifacts/memory-investigation-live.csv`。

## 已核对的其他路径

- 历史列表只加载摘要，最多驻留 300 行；隐藏 15 秒后清空行与缩略图缓存。
- 缩略图缓存最多 24 项、计费预算 6 MiB，离屏解除图像引用。预算不代表整个 WinUI 图形资源的占用。
- 捕获队列限制条数与原始负载字节，处理完后清空 payload 引用。
- 设置页退出会解除 LAN 事件订阅、停止定时器并清空内容。

以上是代码审查结果，不代表所有 WinUI 原生对象都已通过堆快照验证可回收。

## 验证与边界

- Release / x64 构建通过，0 警告、0 错误。
- Clipboard.SelfTest 全部通过，包括图片预览解码、缓存预算、捕获队列与队列快照检查。
- 发布到独立目录 `artifacts/Clip-MemoryCheck-x64`，`--smoke-test` 通过；使用临时数据，未替换运行中的用户程序。
- `git diff --check` 通过。
- 未执行真实预览反复开关的修复前后对照，也未进行小时级观察或原生堆分配追踪；不报告未经测量的内存收益。若无图片预览操作仍持续上涨，当前修复不能作为完整解释。

后续复测应固定同一数据、DPI 和背景效果，分别执行面板开关、设置页开关、图片预览、图片捕获及 LAN 同步，每轮隐藏后等待相同时间，对比多轮的专用提交、托管存活量和原生资源。不要用定时 GC 或裁剪工作集掩盖增长。
