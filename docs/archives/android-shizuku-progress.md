# Android Shizuku 开发记录

真机验收由用户执行；未进行模拟器或真机视觉验证。

## S1

接入固定 13.1.5 API/Provider、权限保护、安装/服务/授权能力检查及统一普通捕获协调器。仅 shell 身份纳入支持目标，其他身份明确不可用。验证：assembleDebug、testDebugUnitTest、lintDebug 成功；48 项测试通过。首次依赖解析更新 lock 与 SHA-256 校验。Manifest 检查确认 Provider 权限保护。

## S2

实现非 daemon shell UserService、应用 UID 校验、受限 AIDL、系统 Stub/Proxy 签名适配、8 个单次读取快照、1 MiB UTF-8 只读 FD、读写超时与资源释放、旧连接代次隔离、基线抑制和共享去重/队列。系统 API 仅在 shell UserService 使用；为该隔离类局部标注非 SDK Lint 例外，依据官方 UserService 无应用进程非 SDK 限制说明。未在普通进程绕过隐藏 API。

验证：构建、54 项测试、Lint 通过。发现并修复 readNBytes 在 API 29 不可用的问题，改为兼容版本的限长流读取。测试覆盖精确 UTF-8/畸形编码/超限、快照耗尽、旧代次/外国 UID 拒绝、签名家族与未知签名、基线/同源去重/自身复制/敏感/暂停及 A/B/A/C 队列顺序。真实 Binder、系统监听和厂商限制仍待真机；S3 接入生命周期。

## S3

接入 specialUse 前台服务与用途声明、运行/失效通知通道、通知权限门槛、通知暂停/恢复/关闭/设置、用户意愿与中断标记的原有 Settings 存储、打开应用恢复、Binder 生命周期及 30 秒无剪贴板读取的连接健康检查。无开机接收器、无唤醒锁，服务 START_NOT_STICKY。增强生效时普通自动入口让位，显式保存保留。

验证：构建、61 项测试、Lint 通过。新增 7 项确定性状态机测试，覆盖两类权限、1/3/10 秒有限重试、一次失效通知/恢复重置、暂停/关闭与迟到成功、授权撤销/不支持不重试、后台 Binder 不启动新前台宿主、内容错误不切断文本监听。原有 54 项测试继续通过。未进行设备启动/系统授权/后台实际监听验证。

## S4

实现 MD3 增强设置底页、状态与最近错误卡片、三步引导、官方安装/启动链接、通知设置和 Shizuku 打开入口、暂停/恢复/关闭。设置/设备/历史能力提示共用状态；通知深链直达增强设置。拒绝通知后提供系统设置恢复入口。

图片仅通过普通 ContentResolver 进入现有私有 Blob 导入器，无特权 URI 代理。失败回调不携带原 URI 或异常正文，状态卡和同一运行通知显示最近原因，不逐张弹通知，不阻塞文本和队列。

验证：构建、63 项测试、Lint 通过。新增普通 UID 可读图片原始字节保存、拒权/源删除失败后文本仍成功、队列快照保留和状态文案完整性测试。首次图片测试发现测试 Provider 未指定 authority，补齐其 ProviderInfo 后通过；未放宽生产权限或图片限制。MD3 视觉、字体缩放、TalkBack 实际表现留用户真机验收。

## S5

完成集成回归和收口：普通监听句柄按 Activity 隔离；连接代次与提交共享屏障；加载增强配置期间暂缓普通自动读取，读取失败回到普通模式；系统接口异常通过标准 Parcel 异常类型分类；权限/接口拒绝不重试；基线、快照过期、FD 关闭及 SDK 连接释放完善；内存快照最多 8 MiB，未消费快照 10 秒过期；诊断写盘失败不会破坏捕获控制。

扩展测试至 API 29/34，检查实际框架读取签名、UTF-8/1 MiB/畸形输入、标准异常 Parcel 往返、旧代次、队列顺序、自身/敏感过滤、暂停与有限重连、通知私密性/操作及禁用通道门槛、图片正常/拒权/源失效、设置/收藏/队列重开、日志磁盘故障。既有 Room v1→v2、v2→v3 迁移回归保留；本轮 DB 仍为 v3，无历史迁移或破坏性重建。

最终 `./scripts/Build-Android.ps1 -Verify`：**86 tests, 0 failures/errors/skipped**；**Lint 0 errors / 23 warnings**（依赖新版本提示、ModifierParameter、UsableSpace、UseKtx 等非阻断项）。离线 `assembleDebug --offline --dependency-verification=strict` 通过；`git diff --check` 通过。非 SDK Lint 例外仅限 shell 适配类，没有应用进程隐藏 API 绕过。

APK：`artifacts/Clip-Android/Clip-debug.apk`，**0.3.6-shizuku / code 6**，minSdk 29 / targetSdk 36，调试签名 APK v2 验证通过。Manifest 无网络或开机自启权限/接收器；增强服务未导出，官方 Shizuku Provider 由 INTERACT_ACROSS_USERS_FULL 保护，备份仍关闭。AndroidX ProfileInstallReceiver 继续由 DUMP 系统权限保护，不参与开机运行。

APK SHA-256：`ee1d30be24afa55bf447cfaa6e21ec6fbd69c035c393c8d52edb61d496e9b105`；大小 58,431,967 bytes。机器证据见 [host-validation.json](measurements/android-shizuku-2026-11-03/host-validation.json)。

### 交付与剩余验收

实现/宿主机自动化完成，**真机、视觉、实际 Binder、ColorOS 后台、真实图片权限、覆盖安装和 24h 耗电均未执行**。用户按 [验收表](android-shizuku-acceptance.md) 执行；AT-11 / AT-12 尚未关闭，P3.6、LAN、WebDAV 未实施。仅 shell 为本轮支持目标，图片尽力支持，界面“就绪”仅表示监听注册。发现核心文本阻断后需反馈修复并重新提供包。

官方撤权可能 force-stop 客户端，无法在该路径即时通知；计划、指南和验收表已说明。应用仍存活的断线验证一次主动提醒；强停路径验证重开时中断/待授权、恢复和数据保留。依据：[ShizukuService.updateFlagsForUid](https://github.com/RikkaApps/Shizuku/blob/master/server/src/main/java/rikka/shizuku/server/ShizukuService.java)。
