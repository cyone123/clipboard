# Android Shizuku 开发记录

真机验收由用户执行；未进行模拟器或真机视觉验证。

## S1

接入固定 13.1.5 API/Provider、权限保护、安装/服务/授权能力检查及统一普通捕获协调器。仅 shell 身份纳入支持目标，其他身份明确不可用。验证：assembleDebug、testDebugUnitTest、lintDebug 成功；48 项测试通过。首次依赖解析更新 lock 与 SHA-256 校验。Manifest 检查确认 Provider 权限保护。
