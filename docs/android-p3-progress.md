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
