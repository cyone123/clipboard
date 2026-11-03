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

## P3.3：图片与 URI

- 私有原件/缩略图分开存放；ContentResolver 流式读取、字节限额、MIME/魔数核对、ImageDecoder 解码及像素限制，临时文件 fsync 后原子移动，再提交 Room。启动及失败后回收临时/无引用文件。
- PNG（透明）、JPEG/EXIF 旋转、静态 WebP 原字节保留，SHA-256 内容身份与独立 assetId；缩略图最长边 384px、有限预览最长边 1024px。PNG 兼容表示按用户请求无损生成，原件不被覆盖；全尺寸兼容转换先进行内存预算检查。
- 单图默认 25 MiB；因用户暂不做设备验证，像素上限先固定为保守的 16,000,000 像素，不声称已适配目标设备内存。目标机内存/性能验收保留 P3.6。动画、HEIC/AVIF 与远程 URL 不在本次支持内。
- 卡片轻点复制，独立预览入口；预览中可复制、改用 PNG、通过系统 Sharesheet 分享。Provider 支持准确 MIME/流和单 URI 读取授权；首次分享启动的错误提示缓存在应用级通知队列，避免界面订阅前丢失。
- 图片来源 URI 不作永久历史引用；来源失效、伪 MIME、损坏编码、超限和低磁盘空间可安全失败。图片原件/缩略图与数据库故障回收均在同一 FIFO 下执行。

验证：构建、16 项宿主机测试及 Lint（0 errors）通过；新增 6 项原生图形 Robolectric 测试（Windows native runtime），覆盖原件字节/透明度/方向、WebP、兼容 PNG 尺寸、重复实例、源删除、关闭重开、编码/字节/像素拒收、低磁盘、原子移动后 DB 失败及孤儿文件回收。测试仍不替代真实 URI 撤权、目标 App 图片粘贴和设备视觉验收。

## P3.4：历史管理、入口与隐私

- ViewModel/StateFlow 驱动历史查询，50 条摘要起步按需加载更多；最近排序、字面关键词搜索（转义 `%`/`_`/反斜线）、类型/收藏筛选、长按多选、收藏与确认删除/清空、文本/图片预览。UI 采用 MD3 搜索框、FilterChip、圆角色阶卡片、底部导航、设置 BottomSheet、首次能力说明；最大内容宽度 720dp。
- 分享解析器检查 action、MIME、URI scheme、多项分享及异常 Parcelable；多项/远程 URL/不支持类型有明确提示。磁贴只引导前台保存，后台没有读取服务或轮询。首次分享的错误可在页面订阅后展示。
- 暂停在平台读取前生效；显式保存/分享仍可用，敏感标记始终拒收。恢复时以系统剪贴板时间戳区分旧内容和恢复后新事件，不追溯补采旧内容。
- 可配置条数、图片总量与单图上限；收藏免于自动淘汰。用户删除保留无正文的生命周期元数据，自动淘汰标记 `evicted`，两者均可重新保存且不混用全局删除语义。
- 统计去重后的原件/兼容表示/缩略图与收藏引用；超出不可释放容量时说明原因；低磁盘拒收新图。设备页显示持久本机 ID、能力、真实本机存储信息及同步尚未接入说明。
- 日志仅含固定事件码，可通过系统分享导出；自动备份/迁移排除继续生效。FIFO 内合并独立设置变更，避免慢任务期间旧 UI 快照覆盖另一个开关。

验证：`./scripts/Build-Android.ps1 -Verify`；构建、26 项宿主机测试及 Lint（0 errors）通过。覆盖字面搜索/筛选/分页、删除重建/清空、收藏及本机淘汰、图片预算回收、暂停/恢复/主动保存、配置与稳定 ID、并发设置、分享解析、日志脱敏。Windows JVM / Robolectric API 34 的 10,000 条文本、100 次搜索初步 P95 约 7 ms；此为宿主基线，手机 P95 与视觉/触控/厂商权限行为尚未测量。

提交后的末轮复测暴露测试时钟不稳定：同一毫秒的 A/B 写入按 ID 确定排序，测试却假设 A 时间更早。已将历史管理测试改为注入递增时钟，淘汰断言使用明确先后，不改变生产排序规则；修正验证后单独补交，再开始 P3.5。
