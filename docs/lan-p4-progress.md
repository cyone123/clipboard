# P4 LAN 开发记录

日期：2026-11-05。各阶段实现、验证与待验收项在对应提交中记录；构建通过不代表真机通过。

## P4.1 协议与安全基础

- 新增独立 .NET LAN 库与 Android LAN 协议/密钥/TLS 模块，不改变普通模式入口。
- 固定 OkHttp4.12.0、Okio3.6.0、Sqlite8.0.33、ProtectedData8.0.0，更新依赖锁和 Gradle SHA256。
- .NET `dotnet run --project tests/Clipboard.Lan.Tests`：21项通过，包含真实 Kestrel TLS 回环、正确固定公钥及替换公钥拒绝。
- Android `LanProtocolTest`：3项通过，覆盖共享9条契约向量、双方确认/超时/重复揭示、非法UTF-8/超限。
- Windows 私钥 DPAPI、Android Keystore 已接入；真机密钥持久化与 TLS 仍待设备验收。
- 发现、配对界面及实际跨设备网络属于后续阶段；当前不能称 LAN 功能已交付。
