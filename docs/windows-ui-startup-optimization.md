# Windows UI 重建启动速度优化

## 改动

以 `32cada1` 的分进程实现为基线，继续保持后台独立运行、按需启动 UI 和隐藏 60 秒退出 UI 的策略。没有预留待机子进程，没有延长销毁时间，也没有强制 GC 或裁剪工作集。

- Release 默认 ReadyToRun 预编译，减少每个新 UI 进程的 JIT 工作；可用 `-p:PublishReadyToRun=false` 发布对照包。
- 为首次 IPC 必需的 DesktopState、请求/响应及队列 DTO 生成 JSON 元数据，保留原 Web/IncludeFields 序列化约定及其他类型的反射回退。对外 LAN/WebDAV 协议没有变化。
- 后台导航变更以 Win32 消息立即通知已存在的 UI，400 ms 轮询只保留为普通状态刷新和兜底。忙碌期间收到通知会补读；UI 显示、隐藏立即回报状态，不等待下一次轮询。后台退出也发送即时通知。
- 去掉构造、ShowPanel、布局等待连续重复查询历史的路径：ShowPanel 发起一次查询，布局检查等待同一个任务。保留数据异步读取和原来的失效版本判断。

## 测量口径

同机 Release/x64/self-contained，固定 SDK 8.0.427，100 条初始文本、相同合成图片/文件捕获及队列场景。两包都加入相同的隔离阶段记录，不测开机后首次从磁盘读取的极冷状态。UI 每次均是全新进程；排除第一次包含初始化和设置检查的样本。时钟从后台调用 Process.Start 前开始，以下数值均为距该时点的累计毫秒，不是各阶段独立耗时。

基线有 12 个完整的普通历史页样本；最终包有 19 个（20 次循环中除首次外的全部样本）。对候选仅取前 12 个匹配循环时结论接近。源数据摘要及最终程序集 SHA-256 保存于 [测量摘要](measurements/windows-ui-startup-summary.json)。

| 软件观测点 | 基线中位 ms | 最终中位 ms | 候选匹配前 12 次 ms |
| --- | ---: | ---: | ---: |
| App 构造开始 | 169.90 | 109.44 | 112.43 |
| 初始后台状态收到 | 275.20 | 184.44 | 188.08 |
| Activate/BringPanelToFront 完成 | 579.98 | 447.69 | 449.64 |
| 首批历史绑定完成 | 593.39 | 457.77 | 459.45 |
| Root.Loaded | 691.06 | 539.18 | 541.92 |
| 等待历史并完成布局 | 737.23 | 601.28 | 606.57 |

最终包窗口显示约快 23%，首屏布局就绪约快 18%；之前一轮相同优化包测得约 429 / 579 ms，存在正常运行波动，不采用较好的那轮作为最终值。这些是软件调用/布局观测，不能等同于屏幕真实呈现帧时间，也不代表大量图片或 OCR 模型负载。

隐藏期限内复用一次观测约 59 ms；自检每 50 ms 检查状态，该数字包含观测粒度，不作为精确延迟保证。原来的“后台收到可见状态”包含额外轮询等待，不能拿它替代实际窗口显示时间来夸大收益。

## 内存与包体积

包含真实一分钟退出的自然测量包位于 `artifacts/Clip-Windows-startup-optimized/`，没有强制 GC 或工作集裁剪。后台阶段快照（MiB）：

| 阶段 | 专用提交 | 句柄 |
| --- | ---: | ---: |
| 冷后台，LAN 未启用 | 32.23 | 585 |
| 首次 UI 退出，LAN 已启用 | 52.86 | 914 |
| 第 5 / 10 / 15 / 20 次退出 | 57.21 / 57.07 / 55.86 / 55.93 | 906 / 911 / 916 / 908 |
| 崩溃恢复、父进程退出检查后空闲 | 51.36 | 915 |

外部采样专用工作集中位数约为冷后台 22.16 MiB、最终空闲 36.92 MiB。前一版分进程记录约为 22.23 / 36.11 MiB，常驻私有驻留页仍处于相近范围；这两轮不是同步配对的内存实验，不据此宣称差值显著。专用提交比前一版记录高约 5–7 MiB，应与工作集区别看待。UI 进程仍全部退出，后台没有随重建次数持续递增的序列。

预编译的发布 DLL 合计增加约 49 MiB，其中大部分来自 Windows SDK / WinUI 托管投影；App 程序集本身从约 0.87 增至 2.51 MiB。这是采用预编译换取启动速度的发布体积及内存代价。

## 验证与证据

- Release 发布成功；SelfTest 225 个 PASS。
- 最终包的 WinUI smoke、100 次设置导航自然回收、传输界面自检通过。
- 分进程 20 次重建、隐藏期间复用、队列确认、文本/图片/文件捕获、LAN 实时写入、跨 UI 退出的 HTTPS 文件流、UI 崩溃恢复及父进程退出回收通过。
- `Clip-Windows-startup-optimized/process-lifecycle-result.json` 为 `RealTimeout=true`；最终补充即时隐藏回报与复用计时后，`Clip-Windows-startup-final/process-lifecycle-result.json` 的短周期复核通过。两轮分别保留。
- 性能基线诊断中一次 UI 在首次 400 ms 状态回报前已隐藏，原检查未观察到可见状态而终止；完整阶段样本仍可用于软件耗时对照，不将该次功能检查记为通过。另一次中间包在崩溃测试阶段发生隔离临时目录缺失，未归因或掩盖；后续独立的真实超时及最终重跑均通过。
- 本轮没有重新诊断历史单进程弱引用保留问题，原失败记录保留在分进程验证文档中。分进程资源回收仍以旧进程退出为依据。

复现命令：

```powershell
scripts/Publish-Windows.ps1 -OutputDirectory artifacts/Clip-Windows-startup-final
scripts/Test-Ui-Processes.ps1 -OutputDirectory artifacts/Clip-Windows-startup-final -SkipPublish -TraceStartup -RealTimeout -MeasureMemory
```

`startup-traces-*/startup-<pid>.csv` 保存阶段记录；`memory-processes-*/samples.csv` 保存后台专用工作集等外部计数。`-TraceStartup` 只在 `--smoke-test --ui` 生效，正式运行不进行日志 I/O。最终包的 `smoke-check.json` / `settings-check.json` / `transfers-check.json` 为独立检查结果。

真实用户快捷键、显示器/DPI、后台负载和实际历史库规模会影响体验，仍需用户用最终包观察；本机隔离测量不代替真实双设备长时间验收。改动保留本地供审阅，不自动提交或推送。
