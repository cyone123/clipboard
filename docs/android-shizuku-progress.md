# Android Shizuku 开发记录

真机验收由用户执行；未进行模拟器或真机视觉验证。

## S1

接入固定 13.1.5 API/Provider、权限保护、安装/服务/授权能力检查及统一普通捕获协调器。仅 shell 身份纳入支持目标，其他身份明确不可用。验证：assembleDebug、testDebugUnitTest、lintDebug 成功；48 项测试通过。首次依赖解析更新 lock 与 SHA-256 校验。Manifest 检查确认 Provider 权限保护。

## S2

实现非 daemon shell UserService、应用 UID 校验、受限 AIDL、系统 Stub/Proxy 签名适配、8 个单次读取快照、1 MiB UTF-8 只读 FD、读写超时与资源释放、旧连接代次隔离、基线抑制和共享去重/队列。系统 API 仅在 shell UserService 使用；为该隔离类局部标注非 SDK Lint 例外，依据官方 UserService 无应用进程非 SDK 限制说明。未在普通进程绕过隐藏 API。

验证：构建、54 项测试、Lint 通过。发现并修复 readNBytes 在 API 29 不可用的问题，改为兼容版本的限长流读取。测试覆盖精确 UTF-8/畸形编码/超限、快照耗尽、旧代次/外国 UID 拒绝、签名家族与未知签名、基线/同源去重/自身复制/敏感/暂停及 A/B/A/C 队列顺序。真实 Binder、系统监听和厂商限制仍待真机；S3 接入生命周期。
