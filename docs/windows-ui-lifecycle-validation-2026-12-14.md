# Windows 按需界面验证记录（2026-12-14）

## 验收结论

功能生命周期验收通过，长期内存优化验收未通过。后台启动、按需创建、隐藏 60 秒销毁及后台职责拆分已实现；未打开过界面的占用明显降低，但反复重建后的专用工作集、专用提交与句柄高于旧版，不能将这一版认定为完整的常驻内存优化。

## 验证方式

- Release/x64，自包含发布，使用仓库固定 SDK。
- 单元与服务回归：`Clipboard.SelfTest` 225 个 PASS；`Clipboard.Lan.Tests` 227 个检查通过。
- .NET/Android LAN 互操作：1 个测试，失败/错误/跳过均为 0。
- WebDAV 互操作：`Dav*` 共 15 个测试，失败/错误/跳过均为 0；脚本确认 .NET 回读 Android 日志及 UTF-8 正文。
- Windows UI 验证由 `scripts/Test-Window-Lifecycle.ps1 -RealTimeout -MeasureMemory` 运行，单独检查进程退出码及结果 JSON。
- 最终 smoke、100 次设置导航、传输界面及生命周期检查全部通过。生命周期结果为 `RealTimeout=true`、`RetainedPanels=0`、`RetainedControls=0`，包含设置保存及对话框跨越销毁期限的检查。
- 生命周期自检的捕获来自内存剪贴板、粘贴注入为模拟请求。原生宿主、Dispatcher、窗口、隐藏定时器、LAN HTTPS 邀请和接受路径实际运行；这不代替真实 Windows/Android 客户端验收，也没有覆盖或读取用户的真实剪贴板。

## 同机内存对比口径

基线保留原有窗口创建和隐藏行为，仅在 `artifacts/Clip-Lifecycle-BaselineSource` 的独立源副本加入相同的测量驱动。传输界面使用工作区已有改动。基线与候选均为隔离 smoke 数据目录、相同 Release 配置、100 条文本、相同设置导航，不启动同步或 OCR。

每个进程先记录启动阶段，打开界面和设置后隐藏 65 秒，再执行 20 次操作；候选仅后续循环将销毁间隔缩短到 300 毫秒，基线继续隐藏并复用。自然测量不强制 GC，也不裁剪工作集。布局准备耗时计入创建、数据查询及布局等待，首次创建与复用需要分开看。

对比是本机一次工作负载的观测，不是所有数据规模或显卡环境下的保证。专用工作集是驻留私有页；专用提交是私有提交量；二者不混用。后台启动测量只覆盖尚未创建过 UI 的状态。

## 调查发现与边界

- 必须退订 `AppWindow.Closing`、`Window.Activated`、XamlRoot 和 DispatcherQueueTimer 事件。只停止定时器不解除委托，会使旧窗口或控件继续被持有。
- 扩展标题栏关闭时存在原生资源保留，使用 `ResetToDefault()` 减轻影响。[上游记录](https://github.com/microsoft/microsoft-ui-xaml/issues/12210)
- 试验过销毁后清空应用级控件字典；反复重建的占用更高，最终保留首次按需加载后的共享字典。
- 迭代期间一次 UI smoke 发生原生访问冲突，未产生结果文件；后续重跑正常。两次早期生命周期诊断有一组设置控件仍可达，后续包含设置保存收尾的诊断为 0。原始迭代结果仍在 artifacts，最终结果单独保存，不将失败迭代算作通过。
- 尚未进行真实双端长时间同步、真实热键粘贴目标以及大量图片/OCR 负载的人工验收。

## 最终数据

同一测试负载的进程内阶段结束快照，单位为 MiB；句柄数为该时点计数：

| 场景 | 旧版专用提交 | 新版专用提交 | 旧版句柄 | 新版句柄 |
| --- | ---: | ---: | ---: | ---: |
| 启动、未打开面板 | 53.56 | 23.68 | 981 | 523 |
| 使用界面/设置后隐藏 65 秒 | 62.75 | 73.62 | 1020 | 998 |
| 后续 20 次操作后空闲 | 75.18 | 125.82 | 1017 | 1129 |

外部采样的专用工作集：启动阶段中位数为 **34.68 → 14.94 MiB**；首次隐藏末段约 5 秒的中位数为 **45.14 → 54.12 MiB**；最终空闲阶段中位数为 **57.69 → 104.09 MiB**。隐藏末段排除阶段边界最后一条，避免采样查询期间已开始下一次打开。采样频率为 1 秒，启动阶段样本较少。

布局准备耗时：首次打开 **85.65 → 402.04 ms**；后续 20 次中位数 **26.52 → 125.53 ms**。旧版复用窗口，新版需要重新创建，这是对应生命周期策略的实际代价。

新版另一次相同二进制自然测量最终专用提交为 113.51 MiB，仍高于旧版；补测预热了 WMI 性能提供程序，解决第一轮外部采样错过启动阶段的问题。上述主表采用包含启动样本的补测，不把两轮混成平均值。

确认的结论是冷启动后台占用下降、窗口及设置控件可回收；“使用后占用更低、反复重建无持续增长”没有达标。剩余原生资源/缓存需要进一步归因，不能把差值全部归因于 WinUI 或断言是同一种泄漏。本次保留单进程范围，不引入独立 UI 进程、强制 GC 或工作集裁剪。

## 本地证据

- 发布包：`artifacts/Clip-Windows-lifecycle/Clipboard.App.exe`；原运行版本未替换。
- 最终功能日志：`artifacts/lifecycle-final-checks.log`；结果为发布目录中的 `smoke-check.json`、`settings-check.json`、`transfers-check.json`、`lifecycle-check.json` 及 `lifecycle-result.json`。
- 旧版自然测量：`artifacts/Clip-Lifecycle-BaselineMeasured/memory-samples-6532/`。
- 新版自然测量：`artifacts/Clip-Windows-lifecycle/memory-samples-18592/`；首轮结果保留在同目录的 `memory-samples-5908/`。
- 测量目录包含 `samples.csv`、`metadata.json`、`result.json`；发布目录的 `lifecycle-build-manifest.json` 记录 SDK、程序集及原生 XAML/窗口 DLL 哈希。
- 服务回归日志：`artifacts/lifecycle-selftest.log`、`artifacts/lifecycle-lan-tests.log`；LAN 互操作结果为 `artifacts/Clip-Lan-Interop/LanInteropTest.xml`，WebDAV 报告位于 Android `test-results/testDebugUnitTest/TEST-*Dav*.xml`。
- 未提交、未推送；保留原有暂存区和工作区修改。
