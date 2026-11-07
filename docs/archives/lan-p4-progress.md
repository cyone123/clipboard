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

## P4.4 图片与传输恢复

- 增加认证 HTTP Range 和客户端反向分块上传，256KiB，上限16份/128MiB临时文件、24小时过期回收；最终校验长度/SHA256后才导入。
- 复用原生图片导入/缩略图，验证实际MIME/方向后尺寸/字节/像素限制，远端图片不经捕获，不自动入队。Android继续保留既有16M像素更小限制，Windows40M。
- 同步图片增加待传输引用；独立正文确认后才释放，元数据ACK不能提前释放原件。删除与容量淘汰继续区分。
- .NET45项LAN检查通过，Windows完整自检通过，Windows构建0警告/0错误。Android全量98项中97通过、1项互通测试在无隔离服务器时按预期跳过；专用互通脚本用于实际运行该项。
- Android新增PNG/JPEG/WebP原件落盘、无回流/无队列、断点/损坏验证。修复抽取导入路径导致失效URI异常漏转换的回归。
- 真机图片粘贴、后台URI及跨设备网络仍待用户验收。

## P4.5 生命周期与实时剪贴板

- Android独立connectedDevice服务、私密常驻通知、暂停LAN/设置动作与通知权限门禁；只在可见页面主动启动，保留意愿，无开机自启/永久锁。
- 连接按1/3/10/30/60秒抖动退避，认证/协议错误等待操作；网络变化触发恢复，取消时关闭请求并隔离旧代回调。无设备时降低轮询，增量支持短长轮询。
- 实时收发默认关闭；15秒内存消息、3秒逐跳网络预算、重连基线、全序裁决和512项有界去重；不自动粘贴/入队。全局捕获暂停停止实时但不停止历史。
- .NET52项LAN检查与Windows完整自检通过。Android上轮全量102项（101通过、1互通项待专用脚本），另新增两API的FIFO实时写回测试，LanRealtimeTest6项通过。Lint通过，最终全量在P4.6执行。
- 图片拒绝隔离为内容错误，不使设备认证失败或阻断后续文本。手机前台服务、通知权限和实际耗电仍待用户验收。

## P4.6 双端界面、集成验证与交付

实现完成；宿主机验证通过；真机验证待用户执行。

- Windows Fluent设置接入规模确认、监听端口、发现/手动地址、双向配对、设备移除、实时发送/接收与状态；Android MD3设置/设备页、配对短码、常驻通知权限和独立后台开关。
- 同步清空/删除确认明确传播范围；后台LAN与Shizuku捕获独立。更新隐私说明、使用指南和L01～L28人工验收表。
- Windows之间交换反向端点，由较小ID发起逻辑会话；地址变更必须通过原公钥和准确设备ID校验。撤销会关闭连接，启动/关闭操作串行化。
- 完善图片失败隔离、待传输原件引用/正文ACK、空间反馈、被收藏的淘汰内容恢复、私有分块和迟到回调隔离；原件不可得时显示未完成。
- 共享15条协议向量，补充重复JSON键、缺字段、类型/深度/尾随数据拒绝；Schema结构验证与双语言语义断言通过。图片Schema与API文档已落成。

### 最终宿主机验证

| 验证 | 结果 |
| --- | --- |
| Windows本地/迁移/原生图片/队列自检 | 158项通过 |
| .NET LAN协议/安全/TLS/一致性/分块/实时检查 | 60项通过 |
| Android全量（专用互通服务器参与） | 105项通过，0失败/错误/跳过 |
| JVM OkHttp→真实Kestrel TLS | 公钥固定、SAS、DER签名、增量及UTF-8/哈希通过 |
| Windows Release win-x64自包含发布 | 0警告，0错误 |
| Windows隔离WinUI smoke | passed；临时数据库、不改真实剪贴板 |
| Android构建/Lint/离线严格依赖校验 | 通过；Lint 0 errors、17 warnings |
| APK静态Manifest与签名 | API29～36、versionCode7、connectedDevice非导出；APK v2调试签名通过 |
| Schema与git diff检查 | 通过 |

Windows原生解码测试已验证PNG透明样本、旋转JPEG与静态WebP的LAN导入保持原始字节；平台目标应用粘贴仍待人工验收。Lint警告包含依赖版本建议、Modifier参数、私有SPKI固定TLS信任管理器及磁盘空间检查等，未抑制阻断错误。

机器报告：[host-validation.json](measurements/lan-2026-11-05/host-validation.json)。没有安装/运行Android模拟器或真机，没有调整防火墙或读写用户真实剪贴板。设备发现广播、ColorOS后台/Keystore、Fluent/MD3视觉、无障碍、目标应用粘贴与24小时耗电都保持待用户验收。

### 测试包与校验

- Android `artifacts/Clip-Android/Clip-debug.apk`，版本0.4.0-lan（7），SHA256：`54e6550b7e81a67f436b7d56c0ffe93baf28873a992ee7e6c41df25db8edd919`。
- APK签名证书SHA256：`687d8437cdf3cd7e06b1a1c7f5926e23ab5e1eeaa2629c95eb31104f465573e4`，与上一调试包一致，可覆盖安装。
- Windows完整目录 `artifacts/Clip-Windows-x64/`；压缩包 `artifacts/Clip-Windows-x64.zip`，SHA256：`4dea32b9517fc12f460c0627bacc8fd2ae6559c1dfa00169bde443d927c4ed54`。Windows为未签名测试构建，请保留完整发布目录。
- 旁侧`.sha256`及机器报告记录完整校验，不能只复制Windows EXE运行。

### 分阶段提交

P4.1 `e490d87`；P4.2 `6c12b3d`；P4.3 `25c7718`；P4.4 `5ed148b`；P4.5 `e53c849`；P4.6为本记录所在集成提交。未推送远端。

AT-13/15/16/17/21仍待用户真机结果，P3.6、AT-11/12不自动关闭。WebDAV、Android服务端和开机自启未进入本轮。

## 0.4.1 使用反馈修订

三个问题分别提交：`fdaf59f`（实时更新本机剪贴板单一接收开关）、`bcc1fc4`（Android取消配对IO清理及迟到回调隔离）、本节所在提交（Windows状态化设置与配对倒计时）。

更新包与本轮验证见 [修订记录](lan-p4-refinements.md) 和 [机器报告](measurements/lan-2026-11-05/refinements-validation.json)。Android113项0跳过、Windows LAN81项、Windows本地158项通过；Lint0错误/17条既有警告、签名/依赖验证通过。Windows0.4.1位于独立目录`artifacts/Clip-Windows-0.4.1-x64`；运行中的旧默认目录未被用作本次交付，切换前请正常退出旧应用。上文0.4.0包哈希与报告保留作原始阶段证据。

真机取消配对复测和新设置视觉/交互仍待用户验收，见R01～R05；不将宿主机构建和状态模型检查等同于真机修复确认。
