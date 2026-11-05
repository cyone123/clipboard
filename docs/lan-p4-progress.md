# P4 LAN 开发记录

日期：2026-11-05。各阶段实现、验证与待验收项在对应提交中记录；构建通过不代表真机通过。

## P4.1 协议与安全基础

- 新增独立 .NET LAN 库与 Android LAN 协议/密钥/TLS 模块，不改变普通模式入口。
- 固定 OkHttp4.12.0、Okio3.6.0、Sqlite8.0.33、ProtectedData8.0.0，更新依赖锁和 Gradle SHA256。
- .NET `dotnet run --project tests/Clipboard.Lan.Tests`：21项通过，包含真实 Kestrel TLS 回环、正确固定公钥及替换公钥拒绝。
- Android `LanProtocolTest`：3项通过，覆盖共享9条契约向量、双方确认/超时/重复揭示、非法UTF-8/超限。
- Windows 私钥 DPAPI、Android Keystore 已接入；真机密钥持久化与 TLS 仍待设备验收。
- 发现、配对界面及实际跨设备网络属于后续阶段；当前不能称 LAN 功能已交付。

## P4.2 同步持久化与一致性

- Windows SQLite v5→v6，Android Room v3→v4；新增事件、生命周期、正文、设备及本地淘汰表，正文不嵌入事件JSON。
- 捕获/收藏/删除与事件同事务；首次确认开启时初始化活动历史。远端直接物化，不经过捕获/队列。
- .NET LAN29项检查通过；Windows全部既有自检与新增6项LAN历史/升级检查通过。
- Android上轮全量93项通过（既有86+协议3+存储4），随后新增API29/34迁移2项，LanStoreTest共6项通过。
- 跨设备网络与图片物化尚未完成，后续阶段继续。

## P4.3 发现、配对与文本互通

- 增加系统 DNS-SD/NSD、手动地址、双确认配对、设备信任持久化、单次挑战与签名请求、事件增量和文本正文分块。
- Windows/Android 同步管理器通过已有业务串行入口控制物化，不自动入队。双端 UI 在 P4.6 接入。
- .NET LAN37项通过，包含真实HTTPS双方确认、双向文本事件、三节点中继回环、挑战重放和撤销。
- Android全量95项通过。`scripts/Test-Lan-Interop.ps1` 已通过：实际JVM OkHttp→Kestrel TLS、公钥固定、SAS配对、DER签名、UTF-8正文/哈希；服务使用临时身份和内存数据库，仅回环监听。
- 系统 DNS-SD/NSD 的实际网络广播与解析仍待用户设备验收；没有运行真机或模拟器。
