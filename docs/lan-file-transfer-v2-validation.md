# LAN 文件传输 v2 阶段 5 验证报告

验证日期：2026-12-14。代码范围：阶段 5 提交（父版本 `a9bf68b`）。本次按用户要求跳过实机测试和 UI 验收，仅交付本机自动化、模拟文档提供方及实际 HTTPS 的验证。

## 环境与测量范围

- Windows x64，系统内核 `10.0.26100`，仓库 SDK `.NET 8.0.427`；Windows 两个独立身份、独立 SQLite 本地日志，实际 Kestrel HTTPS / TLS pin / 挑战签名。
- OpenJDK Zulu `21.0.4`，Robolectric API 34，测试 JVM 最大堆 2 GiB，使用文件系统支持的模拟 DocumentsProvider。Android 端调用实际 `LanBatchTransfers`、SAF 目录实现及 OkHttp；接收端 Windows 调用实际 `LanBatchManager`。
- 网络为同一主机的 `127.0.0.1` HTTPS。Windows → Windows 的收发角色在同一测试进程；跨语言收发使用独立的 Windows 宿主与 JVM 进程。没有连接两台实体 Windows 或 Android 真机，也没有执行 UI 自动化、原生剪贴板操作或通知验收。
- 使用 Debug 测试宿主。每方向、数据集、并发数各跑一次，共 24 组。计时包含接受、调度与各自调用路径中的准备成本，最终目录树核对单独计时。部分测试准备及独立回归存在后台负载重叠，未控制缓存、JIT 与 GC，因此这些是预算与明显回归观察，不是稳定吞吐基准。
- 每 50 ms 采样测试进程的堆用量；Windows 另采样私有字节与工作集，跨语言另记录双方进程的原生内存快照和进程生存期工作集峰值。未强制 GC。JVM 数值含 Robolectric、运行时和未回收对象，不代表 Android 真机 RSS。

## 可重复数据集与完整性

正文使用固定 64 KiB 字节模式流式生成，不建立整包或与正文等量的内存数组。`large` 为 1 GiB + 64 KiB 的单文件，`mixed` 包含两个 600 MiB 文件、中文文件、零字节及嵌套空目录；Android 上传时还将一个 600 MiB 文件的元数据大小标为未知，验证分块上传和实际字节计量。`small` 为 1,000 个约 130 字节文件及 12 个目录。

| 数据集 | 文件 | 目录（含顶层） | 正文字节数 | 目录树指纹 SHA-256 |
| --- | ---: | ---: | ---: | --- |
| baseline | 1 | 1 | 33,554,432 | `69876340f1ba8799848265d2e697bea91c39a4face8ee72fe7c9dfcd39b13bbd` |
| large | 1 | 1 | 1,073,807,360 | `59cd8651777c67f27f2f9ef4c096945216d6b82d514cf8a05765cc489f850f72` |
| mixed | 4 | 3 | 1,258,292,434 | `52e462e7cde2379e53c9fc43d05894249ed7561378979691677fbca16a37dced` |
| small | 1000 | 12 | 129,950 | `b2d7f0cabe95f54d060f102a5eb1f2f2424d712f23cca56822c9c50120db8271` |

所有 24 组最终的相对路径、类型、文件长度、空目录和逐文件 SHA-256 均与生成清单一致；不允许多文件、漏文件或残留 `.part`。目录树指纹独立于每次任务的随机条目 ID：按路径排序，每项编码为 `Base64(UTF8(path)) TAB kind TAB sizeOrQuestionMark TAB hashOrQuestionMark LF` 后求 SHA-256。每次实际目录树单独落为本地 JSON，汇总脚本再次核对指纹。

## 顺序与有限并发结果

Windows → Windows 的堆峰值是整个收发测试宿主；另两条方向的堆峰值是 JVM。堆增长为本次峰值减本次开始值，包含尚未 GC 的分配。MiB/s 对微小文件意义有限，`small` 应主要参考完成时间。

| 方向 | 数据集 | 同时文件数 | 完成秒数 | MiB/s | 堆峰值 MiB | 堆增长 MiB | 流内剪贴板交换次数 |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Windows → Windows | baseline | 1 | 0.29 | 110.821 | 9.8 | 3.7 | 2 |
| Windows → Windows | large | 1 | 4.19 | 244.324 | 12.8 | 7.0 | 30 |
| Windows → Windows | mixed | 1 | 7.14 | 167.999 | 13.1 | 2.8 | 55 |
| Windows → Windows | small | 1 | 78.37 | 0.002 | 32.6 | 21.0 | 5 |
| Windows → Windows | baseline | 2 | 0.30 | 106.757 | 12.8 | 1.7 | 2 |
| Windows → Windows | large | 2 | 5.78 | 177.277 | 17.6 | 3.6 | 51 |
| Windows → Windows | mixed | 2 | 4.60 | 260.926 | 18.9 | 6.6 | 41 |
| Windows → Windows | small | 2 | 46.81 | 0.003 | 48.7 | 43.9 | 18 |
| Windows → Android (Robolectric) | baseline | 1 | 1.48 | 21.613 | 118.8 | 23.8 | 2 |
| Windows → Android (Robolectric) | large | 1 | 6.86 | 149.209 | 149.6 | 42.1 | 56 |
| Windows → Android (Robolectric) | mixed | 1 | 11.17 | 107.406 | 150.2 | 38.0 | 89 |
| Windows → Android (Robolectric) | small | 1 | 70.83 | 0.002 | 287.0 | 161.6 | 2 |
| Android (Robolectric) → Windows | baseline | 1 | 1.12 | 28.621 | 287.8 | 37.9 | 5 |
| Android (Robolectric) → Windows | large | 1 | 15.79 | 64.858 | 292.6 | 175.1 | 127 |
| Android (Robolectric) → Windows | mixed | 1 | 21.09 | 56.902 | 303.0 | 116.5 | 169 |
| Android (Robolectric) → Windows | small | 1 | 82.54 | 0.002 | 329.0 | 223.7 | 7 |
| Windows → Android (Robolectric) | baseline | 2 | 1.76 | 18.160 | 309.9 | 162.9 | 1 |
| Windows → Android (Robolectric) | large | 2 | 7.20 | 142.188 | 330.0 | 187.6 | 52 |
| Windows → Android (Robolectric) | mixed | 2 | 8.23 | 145.834 | 339.9 | 144.4 | 57 |
| Windows → Android (Robolectric) | small | 2 | 101.73 | 0.001 | 336.3 | 67.2 | 7 |
| Android (Robolectric) → Windows | baseline | 2 | 1.16 | 27.655 | 299.0 | 102.5 | 5 |
| Android (Robolectric) → Windows | large | 2 | 16.44 | 62.309 | 318.2 | 35.3 | 130 |
| Android (Robolectric) → Windows | mixed | 2 | 19.72 | 60.862 | 318.3 | 170.7 | 153 |
| Android (Robolectric) → Windows | small | 2 | 139.00 | 0.001 | 391.7 | 297.4 | 23 |

- `large` / `mixed` 在三条方向均成功，正文长度超过原 v1 的 1 GiB 上限，全部已知长度、实际字节数和文件哈希一致。大文件组的堆增长均低于 256 MiB 的测试预算；32 MiB 与约 1 GiB 的正文增加没有导致等量堆增长。每组超过 32 MiB 的任务都在文件流仍进行时完成了原剪贴板协议的 `exchange`。
- Windows 双身份测试宿主的采样工作集峰值约 164.6 MiB、私有字节峰值约 89.6 MiB。跨语言运行期间 Windows 宿主的进程生存期工作集峰值最终约 358.3 MiB，JVM 约 620.6 MiB；这两个数含整个运行期间的元数据、GC、运行时及前面任务，不是单个文件的净开销。
- 双文件并发下 `mixed` 耗时分别约 4.60 / 8.23 / 19.72 秒。单文件数据集两种设置实际都只打开一个正文流，单次差异受测量环境影响。
- 1,000 个微小文件约需 46.81～139.00 秒。Windows 双身份组双并发较快，Robolectric 两条方向双并发反而较慢。小文件路径包含逐项鉴权、TLS/连接管理、临时文档发布和持久化，当前没有专用打包或批量回执优化。本轮保留最大并发 2，未从 JVM 结果推导真实 Android 的自适应策略，也未扩大发送并发。

## 构建、回归和边界

| 项目 | 执行范围 | 结果 |
| --- | --- | --- |
| Windows 构建 | `dotnet build apps/windows/Clipboard.App -p:Platform=x64` | 通过，0 警告、0 错误 |
| Windows 自检 | `dotnet run --project tests/Clipboard.SelfTest` | 225 个 PASS，含两个管理器的 98/2 部分失败、仅失败项重试及真实辅助进程终止恢复 |
| LAN 与 v1 边界 | `dotnet run --project tests/Clipboard.Lan.Tests -- --file-transfer-limit` | 229 个 PASS，含 v2 新增边界、异常和 v1 1 GiB 正文回归 |
| Android 构建、单测、lint | `Build-Android.ps1 -Verify` | 133 tests，0 failures，4 skipped；新增契约与存储用例实际执行，构建和 lint 通过 |
| 常规跨语言 LAN | `Test-Lan-Interop.ps1` | 原 v1、v2、100 文件部分失败、失败项重试与补回执；指定用例须为 1 test / 0 failures / 0 skipped |
| 大文件跨语言 LAN | `Test-Batch-Validation.ps1` | `BatchValidationInteropTest` 为 1 test / 0 failures / 0 skipped，内部完成 16 组；另 8 组 Windows 数据经汇总脚本核对 |
| WebDAV | `Test-WebDav.ps1` | 双向原日志流与 UTF-8 正文回归；不改变 WebDAV v1 契约 |

普通 Android 测试的 4 个跳过项为环境门控网络用例，包括专用阶段 5 测试。常规 LAN、大文件 LAN 和 WebDAV 脚本分别提供隔离服务端，必须分别读取专用报告确认实际执行，不能把普通单测中的 skip 当作通过。

- .NET 经实际 HTTPS 接收 10,000 项的 79 页清单，逐项及摘要一致；Android 独立组装相同规模清单。两端均拒绝 10,001 项；服务端在发布前拒绝超量声明、超过 256 KiB 的页和不完整提交。
- 阶段 1 的同一共享样例仍由两端消费，包含多页摘要、缺页、篡改、重复 ID、非法路径、空目录、零字节、未知长度、错误数字类型和必填字段。
- 通过实际 HTTPS 拒绝无关的已配对身份读取清单，以及跨任务借用条目 ID；既有未配对、未接受、过期、摘要不匹配与单次挑战检查继续通过。
- v1-only 测试宿主不挂载 v2 路由，实际返回 404；新客户端随后完成原 v1 单文件传输及剪贴板交换。仅 v1 与能力未知分别对应升级提示和等待连接。旧发布包与实体设备的组合没有执行，已按实机范围跳过。

## 异常、恢复和保留内容

| 情景 | 自动化方式 | 结果与范围 |
| --- | --- | --- |
| 两个来源不可读 | Windows 两个管理器；Android 管理器及模拟文档提供方，经实际 HTTPS | 98 文件保存、2 文件失败；修复后新邀请只重试 2 文件及必要父目录，原目录最终恰有 100 文件，内容一致 |
| 中途断流 | 在接收进度达到 64 KiB 后取消真实 HTTP 流 | 当前文件失败，独立文件继续；已发布内容完整，未完成临时目标清理 |
| 空间耗尽 | 接收目标流在写入时抛出模拟磁盘满错误 | 部分失败及清理通过；没有实际填满磁盘 |
| 文档提供方发布失败 | 模拟 DocumentsProvider 在 rename 时失败 | 未误报保存；临时文档清理，已有发布文件保留 |
| 撤销配对 / 关闭 LAN | 在真实 HTTPS 活跃源流上撤销许可或停止服务 | 在途流中止、源句柄释放、旧邀请恢复连接后仍不能重新写入 |
| 进程中断 | Windows 隔离辅助进程在一文件发布、另一文件正在写临时目标时被实际终止 | 新管理器恢复为 interrupted，保留已发布文件，清理记录中的残留，不自动续传 |
| Android 存储恢复 | 遗留已记录的临时文档后创建新存储实例并 recover | 已发布文档保留，未发布残留清理；Android 系统强杀和真实授权生命周期没有执行 |
| 保存回执丢失 / 重复请求 | delivered 后拒绝重新下载；恢复日志并重放保存回执；Android 补发持久回执 | 不重开源、不重复发布；重复回执必须保留相同长度及哈希；保存终态保留 |
| 取消、并发及空目录 | 双流阻塞源、第三个流拒绝、终态后取消、纯空目录任务 | 至多两个活跃文件源；取消释放句柄；保存与取消保留一致终态；空目录不需要正文流 |
| 名称与路径 | 同名来源、大小写/名称转换碰撞、平台保留名、源及目标符号链接 | 文件保留副本、统一映射；禁止沿链接读写所选范围外 |

上述断流、配对及 LAN 状态控制是程序化注入，不代表真实 Wi-Fi 断开与网络恢复已经验收；模拟写满不代表真实磁盘或 SAF 空间不足行为已验收。已发布与未完成内容的区分由这些自动化用例验证。

## 最终参数与跳过项

保留每任务最多 2 个活跃文件、每页 128 项且 JSON 不超过 256 KiB、每任务 10,000 项（含目录）、路径 32 层/4,096 个 UTF-16 单元、规范清单 8 MiB、64 KiB 正文缓冲、10 分钟邀请期、60 秒正文空闲超时及 24 小时等待回执。仍按文件从头重试，不提供字节级续传。Windows 默认控制/响应头等待与 Android 二进制流超时各沿用其传输实现，以上实测没有触发正文空闲上限。

按用户要求跳过：两台实体 Windows、Android 真机、模拟器可见 UI、托盘与系统通知交互、关闭面板的实际点击、普通锁屏、Doze、Wi-Fi 重连、通知权限关闭、系统文档选择器与真实文档提供方、真实磁盘写满及 Android 系统强杀。这些项标记为“跳过”，没有标记为通过。Android 本机模拟 DocumentsProvider 的结果只能覆盖其模拟契约。

## 重跑与本地证据

```powershell
# 一次生成数据并执行三条方向的 24 组，默认结束后删除约 2.2 GiB 的生成正文
./scripts/Test-Batch-Validation.ps1

# 已保留数据时的迭代入口；最终汇总仍要求全部 24 组证据
./scripts/Test-Batch-Validation.ps1 -ReuseData -SkipWindows -KeepData
python scripts/Summarize-Batch-Validation.py artifacts/lan-file-transfer-v2-validation
```

生成、树核对及性能宿主在 `tests/Clipboard.SelfTest/BatchValidation.cs`，跨语言测试在 `BatchValidationInteropTest.kt`。边界、兼容和异常分别见 `BatchBoundaryChecks.cs`、`BatchCompatibilityChecks.cs`、`BatchFailureChecks.cs`，强制终止恢复见 `BatchCrashChecks.cs`。

`artifacts/lan-file-transfer-v2-validation/` 保存 `datasets.json`、逐次实际树 JSON、`windows.json`、`android.json`、`summary.json`、专用 JUnit XML、环境说明和构建/回归日志。这些是可重新生成的本地证据，不纳入 Git。汇总脚本必须确认 24 组齐全、全部状态 saved、每组目录树指纹相同、所有大文件预算通过且有流内剪贴板交换，才输出成功。

本次运行使用了 `-KeepData`，约 2.2 GiB 的生成正文保留在本地 `artifacts/lan-file-transfer-v2-validation/data`，未纳入 Git。目录树、哈希、性能和测试报告另存于其上一级目录。
