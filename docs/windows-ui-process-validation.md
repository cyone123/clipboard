# Windows 后台 / UI 分进程验证

## 实现范围

基于 `a5e1861` 复用已提交的 `DesktopRuntime` / `Native` 职责拆分。后台持有真实服务，UI 使用只读数据库和显式命令代理。同一个 `Clipboard.App.exe`，后台按需启动 `--ui`，隐藏 60 秒后退出 UI 进程。没有改数据库结构、双端协议或快捷键配置；没有强制 GC、工作集裁剪、自动提交或推送。

工作分支为 `codex/windows-ui-process`，独立 worktree 为 `C:/Users/ZSH/.codex/worktrees/windows-ui-process/clipboard`。原 `D:/CS/clipboard` 主工作区未改动。发布包位于 worktree 的 `artifacts/Clip-Windows-processes/`。

## 自动验证

- Release / x64 / self-contained 发布成功；使用仓库 .NET SDK 8.0.427。
- `Clipboard.SelfTest`：225 个 PASS；原生剪贴板隔离回归通过，不操作用户桌面剪贴板。
- `Clipboard.Lan.Tests`：227 个检查通过。
- LAN 跨语言互操作：1 个测试；WebDAV：15 个测试，失败、错误、跳过均为 0。WebDAV 脚本确认 .NET 回读 Android 日志及 UTF-8 正文。
- 既有 UI smoke、100 次设置导航及传输 UI 检查通过。历史单进程生命周期弱引用检查仍失败，复核结果为 RetainedPanels=0、RetainedControls=4；未将这一结果记为通过，也不把托管弱引用作为分进程回收依据。
- 分进程自检使用隔离数据、合成剪贴板和模拟粘贴请求；实际运行 WinUI、Win32 宿主、命名管道、SQLite 与 LAN HTTPS。后台从未创建窗口或加载应用级控件字典；20 次 UI 进程均退出，再次打开得到新进程，60 秒内复用同一进程。
- 实际显示队列开始收集确认框，经 UI 选择新建队列后，后台清空原队列并开始收集；也检查了旧 modal 状态不会误拦刚关闭对话框后的 UI 队列命令。
- UI 崩溃后后台捕获与队列仍可用，并能重建 UI；另起隔离后台再终止它，验证其子进程随父进程退出。
- 无 UI 时收到实际 HTTPS 传输邀请不会启动 UI；UI 代理接受后，后台记录变为 accepted。另用受控源流维持实际 HTTPS 下载，待 UI 进程退出后继续读取并校验完整正文，验证流归属后台。
- UI 创建前及全部重建后，后台图片、文件捕获、暂停/恢复和 LAN 实时写入通过；每轮退出后文本捕获、手动队列收集及粘贴游标推进通过。

正式一分钟测试为 `scripts/Test-Ui-Processes.ps1 -SkipPublish -RealTimeout -MeasureMemory`。结果保留为 `artifacts/Clip-Windows-processes/process-lifecycle-real.json`，`RealTimeout=true`、20 次重建、崩溃恢复及父进程退出检查通过。第一次隐藏使用 60 秒，后续缩短到 250 ms；最终源代码还执行短周期复核（`process-lifecycle-result.json`）。两次结果区分保存。

## 内存与唤出观测

以下为本机一次 Release/x64 隔离实验，100 条起始文本，再持续加入合成捕获及队列操作。首次界面还打开设置、保存主题、收藏条目，并接受传输。自然运行，不强制 GC，不裁剪工作集。启用外部采样时还会运行 WMI。

| 阶段 | 后台专用提交 MiB | 后台句柄 |
| --- | ---: | ---: |
| 冷后台，LAN 未启用 | 27.45 | 587 |
| 首次 UI 退出，LAN 已启用 | 46.02 | 913 |
| 第 5 次退出 | 46.56 | 907 |
| 第 10 次退出 | 45.82 | 912 |
| 第 15 次退出 | 51.42 | 911 |
| 第 20 次退出 | 50.54 | 901 |
| 崩溃恢复及辅助进程退出检查后空闲 | 44.83 | 915 |

首次 UI 可见快照中，子进程专用提交约 70.97 MiB，后台与 UI 合计约 111.01 MiB；UI 退出后合计只剩后台的约 46 MiB。即使后台继续保留运行时和网络缓存，UI 自己的堆与原生对象随进程退出释放。打开 UI 时是两个进程，不能只看后台计数评价总内存。

外部每秒采样 `memory-processes-20261218-164104/samples.csv`：冷后台阶段专用工作集中位数约 22.23 MiB（3 个样本），首次退出后的阶段约 34.17 MiB（仅 1 个样本），最终空闲约 36.11 MiB（3 个样本）。原始 CSV 含时间与阶段；`ui-visible` 标签在随后的隐藏等待期间继续使用，不能把这一整段解释为一直可见。句柄与专用提交没有随 20 次重建持续递增，但自然 GC 和任务预热带来波动，不能宣称无限期零增长。

唤出耗时以后台发送打开请求到收到 UI 首次可见状态为界，包含启动、初始化和最多一个状态轮询周期：首次约 979 ms，后续 19 次中位数约 1091 ms。它与旧报告中的“布局完成耗时”口径不同，不能直接比较；该设计以进程重启开销换取隐藏后 UI 资源的完整回收。

历史单进程报告的最终专用提交为 125.82 MiB；当前测试额外启用了 LAN 并运行跨进程/网络检查，负载与测量边界有差异，所以不计算相对节省百分比。当前结论限定为：测试负载下 UI 退出后其进程内存消失，后台重建序列中未复现旧版那种持续资源增长。

## 限制与审阅材料

尚未执行真实 Windows / Android 双端长时间同步、人工热键目标粘贴、大量图片和 OCR 模型的实机验收；跨语言协议检查不替代这些场景。当前文件流验证为本机隔离 HTTPS 对端，不是第二台物理设备。后台仍使用 Windows App SDK 消息循环，分进程不意味着冷后台占用降至原生 Win32 级别。

- `artifacts/Clip-Windows-processes/process-lifecycle-real.json`：正式 60 秒与自然内存阶段快照。
- `artifacts/Clip-Windows-processes/process-lifecycle-result.json`：最终短周期复核。
- `artifacts/Clip-Windows-processes/memory-processes-20261218-164104/`：外部后台采样及环境元数据。
- `selftest-processes.log`、`native-processes.log`、`lan-processes.log`、`interop-lan-processes.log`、`interop-dav-processes.log`、`ui-processes.log`：本地原始日志；`legacy-lifecycle-recheck.json` 记录失败的历史单进程弱引用复核，未覆盖成全通过。
- `artifacts/Clip-Lan-Interop/LanInteropTest.xml` 与 Android `test-results/testDebugUnitTest/TEST-*Dav*.xml`：跨语言测试报告。

迭代中修复了同步 IPC 的 UI 线程续接死锁、队列命令对旧 modal 状态的误判，以及配对取消/超时的后台归属。加入了同一用户及对端 PID 核验；外部同步协议没有变更。
