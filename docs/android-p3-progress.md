# Android P3 开发与验证记录

依据：[分阶段计划](android-p3-development-plan.md)。日期：2026-11-03。

按用户要求逐阶段实现 P3.1～P3.5，每阶段验证后提交。未启动模拟器或真机，不进行设备视觉验收；Robolectric 在宿主 JVM 运行，不代表真机行为。设备安装、焦点、URI 接收应用、ColorOS 与视觉验收统一待执行。

## P3.1：工程与普通模式能力骨架

- `apps/android` 单模块原生工程：Kotlin 2.2.20、Compose BOM 2025.09.00 / Material 3、Room 2.7.2 / KSP 2.2.20-2.0.3、AGP 8.11.1、Gradle Wrapper 8.14，Java 17 字节码；宿主 Java 21.0.4；minSdk 29、target/compileSdk 36。
- MD3 动态/蓝紫色主题、深浅色、圆角层级、三栏导航、边到边布局；平台能力样例可前台读写文本，接收单 PNG 样例到私有目录并写回 URI。
- Room v1 设置持久化与 schema 导出；普通捕获/写入接口；磁贴打开前台界面，API 34+ 使用 PendingIntent，锁屏先请求解锁；私有图片 Provider 不暴露数据库。
- 自动备份/迁移排除；脱敏诊断仅允许固定事件码。构建脚本复用本机工具链，不修改系统环境，输出固定 APK、版本元数据及 SHA-256。
- 官方版本依据：[AGP 8.11 兼容表](https://developer.android.com/build/releases/agp-8-11-0-release-notes)、[Compose Compiler 插件](https://developer.android.com/develop/ui/compose/setup-compose-dependencies-and-compiler)。

验证：`./scripts/Build-Android.ps1 -Verify -RefreshLocks` 通过，APK 已输出；3 项 Robolectric 测试通过，覆盖无焦点拒读/自写回标记、图片 Provider 流/MIME/禁止写入/路径越界、Room 关闭重开。Lint 为 0 errors、15 warnings（新版本提示、图标检查等）；已生成依赖锁文件、SHA-256 依赖校验元数据与 Wrapper 校验值。

实现选择：采用自有只读 ImageProvider，按单文件 URI 授权，canonical parent 必须为私有 blobs 目录，不暴露数据库；避免 AndroidX FileProvider 在 Windows 宿主 JVM 的路径分隔符假设。磁贴旧 API 的 Lint 抑制只作用于 API 29～33 兼容分支，API 34+ 使用 PendingIntent。

未执行：设备安装/启动、磁贴焦点与锁屏、真实来源 URI 撤权、目标 App 粘贴、动态色/深浅色与排版视觉验证。

## P3.2：文本历史与持久化

- Room v2 新增内容/实例/删除生命周期、摘要查询与迁移；保留 v1 设置，WAL 无破坏性迁移。原文完整存储，列表仅取 240 个 Unicode 字符摘要，单条文本上限 1 MiB UTF-8。
- `text:` + UTF-8 SHA-256 与 Windows 一致；32 位无连字符实例 ID；无次数统计。样本保存在 `app/src/test/resources/identity-v1.json`，P4 仍需正式冻结协议。
- Application 级 FIFO 串行捕获与控制；观察指纹和内容事务提交，失败可重试；同一系统时间戳/内容的回调、重新聚焦及进程重建不重复更新时间。
- 安装级自写入 token + 同时间戳/同文本的短时后备匹配；历史复制不更新最近时间。前台监听按 Activity 生命周期注册；分享文本可显式保存。敏感标记拒收、超限/空内容失败可见。
- MD3 历史卡片、类型与时间摘要、空状态、保存 FAB、Snackbar；队列/设备保持明确的待接入状态。

验证：`./scripts/Build-Android.ps1 -Verify`；构建、10 项宿主机测试及 Lint（0 errors）通过，固定 APK 已更新。新增真实 Room 关闭重开、UTF-8 样本/差异、重复回调、自写回、服务重建、敏感/超限拒收、注入 INSERT 失败后重试、v1→v2 迁移检查。设备焦点、系统自动清空与跨应用复制仍待设备验收。
