# Android Shizuku 增强提前实施计划

状态：S1～S5 实现与宿主机验证完成（86 项测试、Lint 0 errors）；真机 AT-11/12 待用户执行。见 [记录](android-shizuku-progress.md) 与 [验收表](android-shizuku-acceptance.md)。

2026-11-03：原 P5 的增强能力独立提前至 P3.5 后实施；P3.6、LAN、WebDAV 不在本轮。目标为 ColorOS 16、ADB Shizuku、无 Root。后台文本为核心验收，图片仅普通 UID 已获 URI 权限时尽力支持。

| 阶段 | 范围 | 退出条件 |
| --- | --- | --- |
| S1 | 固定依赖、受保护 Provider、能力状态、普通捕获协调器 | 未安装/未启动/拒绝授权不影响普通模式；构建回归通过 |
| S2 | shell UserService、受限 AIDL、签名适配、事件与大文本传输、来源抑制 | IPC/故障/去重/队列替身测试通过 |
| S3 | specialUse 前台服务、通知权限、暂停/关闭/有限重连/一次降级通知 | 生命周期与资源释放测试通过 |
| S4 | MD3 引导及状态卡片、图片尽力支持、可查看的失败状态 | 图片失败不损坏历史或影响文本 |
| S5 | 全量回归、静态 APK 检查、升级、文档和人工验收表 | 自动化证据与测试 APK 齐全；真机状态单列 |

## 行为约定

- 用户主动开启才请求 Shizuku、通知权限；Android 13+ 无通知权限不启动。常驻通知提供暂停/恢复、关闭、设置，不包含正文。
- 记住开启意愿，打开应用后恢复已授权连接；无开机自启、无永久唤醒锁。拒权、撤销、未知系统签名直接降级。临时错误按 1/3/10 秒有限重试。
- 全局暂停停止增强读取及自动队列；显式保存沿用普通模式。连接、恢复、重连建立当前基线，不补采旧内容。
- 普通与增强共用来源抑制、观察标识、串行入库和队列。敏感、自身、多项内容拒收；文本 UTF-8 上限 1 MiB，正文通过只读 FD 传输，队列有界，失败提示可能遗漏。
- UserService 校验应用 UID，仅订阅/退订/健康检查/受限内容读取；系统调用按签名适配，无硬编码系统事务号，无通用命令或任意文件接口。
- 仅 shell 身份为首轮支持目标。图片不建立特权 URI 代理；权限失败提示使用分享入口。沿用现有大小/像素/格式限制。
- 单次失效周期通知一次，成功恢复重置。强停/系统杀进程时无法保证即时通知；再次打开显示中断并恢复。空剪贴板及锁屏不视为断线。

## 验证及提交

每阶段执行必要构建/测试/Lint 后独立提交；保留用户已有修改。使用 D:/Java/Android 工具链。开发不启动模拟器或真机，不把宿主机测试当作厂商兼容通过。S5 提供真机清单，由用户验收 AT-11/12 后关闭。

依据：[Shizuku API](https://github.com/RikkaApps/Shizuku-API)、[Android FGS 类型](https://developer.android.com/develop/background-work/services/fgs/service-types#special-use)、[AOSP ClipboardService](https://github.com/aosp-mirror/platform_frameworks_base/blob/android16-release/services/core/java/com/android/server/clipboard/ClipboardService.java)。

撤权兼容性说明：官方 Shizuku 管理器可能直接强停客户端；此时无法即时通知，下次打开显示中断/待授权。应用仍存活的失效路径验证一次通知。参见 [官方实现](https://github.com/RikkaApps/Shizuku/blob/master/server/src/main/java/rikka/shizuku/server/ShizukuService.java)。
