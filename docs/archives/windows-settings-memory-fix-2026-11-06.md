# 设置页重复打开的内存泄漏修复

后续已改为首次进入创建、后续复用页面，详见[设置页复用记录](windows-settings-page-reuse-2026-11-06.md)。本文的测试数据和退出销毁行为对应修改前的泄漏修复版本。

## 原因

用户定位到每次进入设置后内存增加、返回后持续累积。已通过隔离测试复现并修复，与图片预览无关。

`LanSettingsControl` 每次创建时向原生 `DispatcherQueueTimer.Tick` 注册捕获控件实例的匿名回调。原来的 `Dispose()` 只调用 `timer.Stop()`，没有解除回调。停止计时不会删除订阅，回调继续持有 LAN 控件；LAN 控件的 `showDialog` 委托又指向 `SettingsPage.ShowLanDialogAsync`，使整个设置页及其原生控件不能回收。即使 LAN 未开启，设置页仍创建这个控件和定时器。

引用关系：定时器回调 → LAN 设置控件 → `showDialog` 委托 → 设置页。之前仅清空 `PageHost.Content`、调用页面 `Dispose()` 和停止定时器，都没有切断此链。

修复将 `Tick` 和 `Loaded` 改为可解除的具名处理器，在 `Dispose()` 中解除订阅；加载处理器检查 `disposed`，避免已退出的控件再次启动定时器。没有增加常规定时 GC、缓存设置页或裁剪工作集。

参考：[微软关于计时器事件订阅泄漏的说明](https://devblogs.microsoft.com/visualstudio/unlocking-the-secrets-of-managed-memory-dive-into-event-handler-leak-insights/)。本次归因的主要依据为项目自身的修复前后对象回收对照。

## 对照结果

同机 Release / x64、自包含程序。测试启用真实的 LAN 设置控件，但使用独立临时数据库，LAN 不开启，捕获禁用，不操作用户剪贴板。程序显示窗口，每次设置打开、关闭各留至少 100 ms 处理 UI 事件。每 5 次测试主动执行回收并检查弱引用，区分“尚未触发 GC”和“GC 后依然被引用”。此回收仅存在于显式诊断模式。

| 场景 | 专用提交 | 旧设置页存活数 | 旧 LAN 控件存活数 | 句柄 |
| --- | ---: | ---: | ---: | ---: |
| 修复前，0 次 | 56.47 MiB | 0 | 0 | 921 |
| 修复前，30 次 | 209.69 MiB | 30 | 30 | 1195 |
| 修复后，0 次 | 55.00 MiB | 0 | 0 | 920 |
| 修复后，30 次 | 94.78 MiB | 0 | 0 | 1024 |
| 修复后，另一轮 30 次 | 94.44 MiB | 0 | 0 | 1030 |
| 修复后，同一轮 100 次 | 94.72 MiB | 0 | 0 | 1031 |

修复前约每次多保留 5 MiB；修复后 30 → 100 次专用提交仅变化约 0.28 MiB，旧页面与 LAN 控件始终能回收。首次打开后的框架、模板、运行时缓存仍会提高平台，不承诺回到刚启动时的内存数字。

上述约 95 MiB 平台是**定期主动回收的诊断结果**，不能当作正常运行内存保证。另跑了循环期间不主动 GC 的 100 次快速导航：专用提交从 50.68 MiB 到第 30 次 199.23 MiB、第 100 次 283.05 MiB；存活旧页面会随自然 GC 下降，例如第 90 次有 33 个，第 95 次降至 5 个。最后诊断回收后页面与 LAN 控件均为 0，专用提交降至 178.17 MiB，仍高于初始值。这证明原事件引用泄漏已解除，也说明快速反复构建 WinUI 设置页仍有明显的临时分配及进程保留开销，尚不能宣称实际内存完全稳定或已解决全部增长。原始数据：[自然回收测试](measurements/windows-settings-2026-11-06/after-100-natural.json)。

原始计数：[修复前 30 次](measurements/windows-settings-2026-11-06/before-30.json)、[修复后 30 次](measurements/windows-settings-2026-11-06/after-30.json)、[修复后 100 次](measurements/windows-settings-2026-11-06/after-100.json)。数字为进程专用提交，不是任务管理器的专用工作集。

## 回归与交付

新增显式诊断模式：

```powershell
artifacts/Clip-Windows-x64/Clipboard.App.exe --smoke-test --settings-memory-test
```

运行 100 次设置导航，结果写到包目录 `settings-memory-result.json`。全部退出后仍存活的页面或 LAN 控件会使检查失败，记录于 `smoke-result.json`。该测试覆盖 LAN 设置控件，原常规 smoke 检查不创建 LAN 管理器，只验证已调用 Dispose，无法发现本问题。

追加 `--settings-memory-natural` 可在循环期间不主动 GC，仅在最后做一次对象可回收验证；每个样本通过 `Collected` 区分回收与自然运行阶段。

Release 构建、Clipboard.SelfTest、常规 `--smoke-test`、修复后 100 次回收检查和自然回收检查均通过。自然回收模式的通过标准是最终对象可回收，不是进程内存达到某个上限。固定测试包已更新至 `artifacts/Clip-Windows-x64`，未终止用户的现有实例。启动修复包前，需要从托盘退出旧包，避免单实例机制仅唤出旧进程。
