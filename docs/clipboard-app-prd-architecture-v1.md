# 原生跨平台剪贴板应用：产品需求与技术设计

> 状态：V1.1 设计基线（图片互通方案已细化，少量兼容性细节待开发时验证）  
> 日期：2026-11-02  
> 平台：Windows 11 / Android  

## 0. 执行摘要

本产品是一款轻量、极简、本地优先的剪贴板管理应用，首版支持文本、图片历史，快速搜索和粘贴、显式连续复制队列，以及 Windows/Android 间的 LAN 或 WebDAV 同步。Windows 使用 C#、.NET、WinUI 3 与 Win32 互操作；Android 使用 Kotlin、Jetpack Compose、Material Design 3，标准模式可用，Shizuku 提供可选增强。开源优先、离线可用、敏感信息可控。

**已确定的四轮决策**：

1. Android `enhanced`：普通模式 + 可选 Shizuku 增强；不要求 Root。
2. 同步 `both` 且通道 `manual`：支持 LAN 和 WebDAV，每个设备在某个时刻使用用户明确选择的一个主动同步通道；切换后按游标补齐。
3. 队列 `toggle`、构建 `hybrid`：快捷键显式开启收集，自动入队 + 历史手动编排；自动捕获去重，手动允许重复；专用快捷键粘贴，不接管 `Ctrl+V`。
4. `balanced`：最小但可日常自用的 V1。
5. 历史与自动收集 `dedupe`：内容去重，重复复制更新最近时间；手动添加重复队列项是明确例外。
6. 实时系统剪贴板同步与历史同步 `separate`，实时同步默认关闭（`history`）。
7. `safe`：默认安全，可配置排除/保留/同步，支持暂停及清空。
8. 图片 `original`：原件优先，保留可获得的原始编码；必要时生成无损 PNG 兼容表示，独立生成缩略图。Windows/Android 通过平台适配器分别读写剪贴板。
9. Windows UI `compact`：托盘 + 一个历史/队列/收藏快捷浮窗 + 设置页，无独立管理主窗口。
10. `bounded`：默认限制历史容量，可自定义，收藏内容免于普通自动淘汰。
11. 删除 `propagate`：用户主动删除历史时传播删除事件。
12. 队列 `recover`：重启后恢复队列、游标，但不自动触发粘贴。
13. Android 降级 `notify`：增强能力失效时主动通知，同时继续支持普通功能。

## 1. 产品需求文档（PRD）

### 1.1 目标用户、问题与成功标准

主要用户是大量复制代码、链接、文档片段、截图的 Windows 开发者及 Android 用户。普通系统剪贴板只保留当前项；原生历史搜索不一定支持可靠的顺序队列；跨设备复制、历史整理分散在多种工具中。

**V1 的成功定义**：在 Windows 上，用户可不离开当前工作流完成 `复制多项 → 队列收集 → 逐项粘贴`；也可唤出浮窗快速找回历史。Android 上可以管理历史、选取内容复制、按系统能力捕获内容，并在网络可用时与 Windows 同步。断网不影响本地功能。

非目标：云账号、多人协作、AI/OCR、文件管理器、完整富文本编辑器、系统级输入法、无障碍自动注入、macOS/Linux 客户端、跨设备共享正在运行的队列、同步系统密码管理器私密字段。

### 1.2 功能优先级

| ID | 需求 | 平台 | 级别 | 验收要点 |
| --- | --- | --- | --- | --- |
| FR-01 | 自动捕获文本、可读取的图片 | Win；Android 能力分级 | P0 | 正常复制被记录，重复不产生新逻辑条目 |
| FR-02 | 历史搜索、最近排序、类型过滤 | 双端 | P0 | 10,000 条文本可流畅搜索 |
| FR-03 | 选择历史后恢复系统剪贴板 | 双端 | P0 | 文本、可支持图片可在目标应用粘贴 |
| FR-04 | Windows 浮窗快捷粘贴 | Win | P0 | 选择、Enter、关闭、回到原窗口 |
| FR-05 | 队列自动收集、手动多选、拖动排序 | 双端（Android 手动入队为主） | P0 | 自动去重，手动可重复 |
| FR-06 | Windows 顺序粘贴、队列回退与恢复 | Win | P0 | FIFO，专用热键，不接管 Ctrl+V |
| FR-07 | 原图保存、兼容表示与缩略图 | 双端 | P0 | 原始字节可得则保存；必要时无损 PNG；透明度与尺寸可验证 |
| FR-08 | SQLite 持久化、图片 Blob | 双端 | P0 | 进程异常退出后不损坏已提交历史 |
| FR-09 | LAN 配对与同步（文本、图像、删除） | 双端 | P0 | 离线补齐，重复事件幂等 |
| FR-10 | WebDAV 同步适配器 | 双端 | P1（V1 完成前） | HTTPS、自定义服务端、断线重试 |
| FR-11 | 历史同步、实时剪贴板同步独立开关 | 双端 | P0 | 默认仅历史；远端系统剪贴板默认不被覆盖 |
| FR-12 | 收藏、批量删除、清空、容量限制 | 双端 | P0 | 收藏不被普通淘汰；用户删除同步传播 |
| FR-13 | 敏感应用排除、暂停捕获 | Win 完整；Android 能力受限 | P0/P1 | 规则生效且告知平台限制 |
| FR-14 | Android Shizuku 增强与失效通知 | Android | P1（V1 完成前） | 正常模式独立可用；失效有通知且能恢复 |

首版发布门槛必须包含 FR-10、FR-14；开发顺序可以在 P0 稳定之后实现。图片 OCR、文本转换、文件剪贴板等不进入 V1。

### 1.3 基础用户故事

- U1：从浏览器、IDE 连续复制三段文本，打开队列后用热键依次贴到表格不同单元格。
- U2：在历史浮窗输入关键字，键盘选择一条旧代码片段并粘贴到此前活动窗口。
- U3：复制同一条文本两次，历史仅一条、最近复制时间更新，不记录复制次数；自动队列只有一条。
- U4：从历史主动添加同一条内容两次，队列允许两个独立位置。
- U5：手机离线时复制内容；恢复连接后可按 Android 当前授权能力和捕获情况同步已入库历史。
- U6：从 Windows 删除历史后，离线 Android 在恢复连接时收到删除事件，不会把旧副本复活。
- U7：Shizuku 断开时收到一次可理解的通知，手动复制与历史管理仍可用。

## 2. UI/UX 规范

### 2.1 Windows

核心组成只有：托盘入口、一个可唤出的紧凑浮窗、设置页。浮窗顶部用「历史 / 队列 / 收藏」分段控制切换；历史有搜索框和文本/图片筛选；长条目省略显示，按需预览；列表支持键盘导航、鼠标选择和多选。设置页独立但简单，分「通用、快捷键、历史与隐私、同步、关于」。

推荐默认尺寸：宽 440 DIP，高度按内容自适应、最大约 620 DIP；记住位置和大小，多显示器上保证面板完整可见。UI 采用 Fluent 控件和克制的 Mica/Acrylic 效果，效果必须可关闭，不影响低端设备性能。

**焦点规则**：打开浮窗前保存可交互的目标窗口标识；选择历史并粘贴时先恢复目标焦点，再把数据放入剪贴板并请求粘贴。若目标不存在、权限级别不兼容或粘贴失败，保留剪贴板内容供手动 `Ctrl+V`，不谎称成功。历史条目中的“Enter 粘贴”操作可能受目标应用限制。

**初始可配置快捷键**（均是建议，非已注册默认键；安装时检测冲突）：

| 动作 | 建议快捷键 | 备注 |
| --- | --- | --- |
| 打开/关闭历史浮窗 | `Ctrl+Alt+V` | 避免与常见终端 `Ctrl+Shift+V` 冲突 |
| 开始/结束队列收集 | `Ctrl+Alt+Q` | 非空队列按设置执行：清空并新建 / 追加（默认）/ 每次询问 |
| 粘贴队列下一项 | `Ctrl+Alt+J` | 收集中自动结束收集并粘贴；不拦截普通 Ctrl+V |
| 回退队列一项 | `Ctrl+Alt+K` | 只修改游标，不删除目标应用已贴内容 |
| 正常复制/粘贴 | `Ctrl+C` / `Ctrl+V` | 不修改系统习惯 |

不使用 Windows 徽标键作为必需默认组合；`RegisterHotKey` 失败必须给出用户可理解的冲突及重设入口。Win32 低级键盘钩子不是 V1 必需依赖。

### 2.2 Android

MD3 视觉，默认动态色优先，也提供稳定的蓝紫色主题。底部导航「历史 / 队列 / 设备」；顶部搜索和设置。历史卡片单击复制到系统剪贴板，长按多选，图片以缩略图展示，点击进入有限预览；队列页可拖动排序和“复制下一项”。

**能力分层**：

1. 普通模式：前台访问当前剪贴板、Android 分享入口、快捷设置磁贴、主动保存及读取历史；后台不保证捕获。
2. 增强模式：用户明确授权 Shizuku 后尝试后台监听；失效时主动通知并降级。实现应通过独立 `ClipboardCaptureProvider` 接口隔离，禁止把 Shizuku 作为核心业务依赖。
3. 不做 V1 的跨应用自动输入或辅助功能注入。Android 队列“下一项”将条目写回系统剪贴板，用户自行在目标应用执行粘贴。

需要逐项适配 ColorOS 16 的后台存活、电池限制、权限变更。Shizuku ADB 模式在重启后通常需重新启动，不能宣传永久稳定后台监听。

### 2.3 反馈与可访问性

正常复制尽量无通知；队列开启可选非抢焦点轻提示；同步失败在状态入口显示且有手动重试。支持系统缩放、高对比度、键盘全操作、屏幕阅读器标签；图片提供尺寸和类型说明。

## 3. 业务状态机与关键行为

### 3.1 历史捕获与去重

`ClipboardChanged -> Parse -> Validate -> Canonicalize -> Hash -> Upsert -> EmitChange`。

- 文本按精确 UTF-8 字符序列去重，不 trim、不统一换行或大小写。文本规范化仅用于索引搜索，不用于身份判断。
- 图片保留来源可获得的原始编码字节；若来自 DIB/Bitmap 且无可复用原编码，可无损转换为 PNG 并记录 `representation=normalized`。V1 可靠去重基于 `blobHash`（原始/规范化编码字节），可选 `pixelHash` 仅在两端采用相同方向、色彩空间、RGBA8、Alpha 和行顺序规范后启用。**不得将未经规范化的 Android Bitmap / Windows DIB 内存字节直接跨端比较**；同一同步事件始终按 `assetId/opId` 幂等处理。
- `contentId` 是内容身份；`itemId` 是逻辑历史条目；`captureEventId` 是复制事件身份。新事件与已知 `contentId` 相同时更新 `lastCopiedAt`、`copyCount`；同时写入事件日志供同步。
- 自己将历史或远端内容写回剪贴板必须标记来源并在短时匹配指纹，防止回环。不能简单忽略所有与最近项相同的外部复制事件，否则会丢失用户真正的重复操作统计。

### 3.2 队列状态机

`Idle -> Collecting -> Ready -> Pasting -> Completed`，取消回 `Idle`；重启后恢复最后持久化状态与消费游标，但永不自动向其他应用粘贴。

- `Collecting`：每个新捕获的内容根据 `contentId` 查重，若队列已有该内容则忽略；重复事件仍可更新历史时间。
- 手动从历史加入：产生全新 `queueEntryId`，允许引用相同 `itemId` 多次。
- 收集中触发“粘贴下一项”时，自动结束收集，等待已接受的复制处理完成，再进入粘贴流程，不提示“队列未就绪”。队列确实为空或已消费完时给出对应状态。
- 非空队列重新开始收集的行为可配置为“清空队列并新建”“追加到当前队列”“每次询问”；默认追加，保留原有顺序与游标，仅在选择每次询问时弹出选择框。
- `Ready/Pasting`：专用快捷键取游标所指条目，设置系统剪贴板、尝试发送粘贴，再推进游标；若无法确认目标执行，不显示“粘贴成功”，记录为 `triggered`。可回退、重试。
- 用户复制新的内容时，若不处于 `Collecting`，不自动改变当前队列。队列消费操作自身不会触发自动收集。
- 队列内容是本地设备特有的工作状态，V1 不跨设备同步；被用户删除的历史项若仍被队列引用，队列可持有独立安全快照或标记“条目不可用”并提示，禁止悬空引用无提示失败。推荐删除时保留当前队列的局部快照，队列完成后释放。

#### 3.2.1 可选自动收集（2026-11-03）

- 设置提供手动 / 自动收集，默认手动；自动间隔默认 30 秒，可调整，仅在自动模式下显示。已有新建 / 追加 / 询问策略仅用于显式手动开始收集，自动复制不询问。
- 用成功捕获的外部复制在被接受时的单调时钟时间判断滑动间隔。间隔不超过配置值则追加；超过时在本次有效复制的事务中新建队列。不在超时瞬间建队列，无后台倒计时。
- 重复内容未新增条目仍刷新计时、更新历史最近复制时间，不记录复制次数。自动模式只对当前队列未消费后缀去重；已经消费的内容可再次追加，追加保留游标。手动模式继续全队列去重，历史手动加入仍允许重复。
- 队列粘贴先结束收集并等待之前接受的复制提交；后续复制等待本次请求的游标提交后再分组。只有完整发送请求才推进游标，失败不推进。粘贴不刷新复制时间，普通 Ctrl+V 不消费队列，持续按住 Ctrl+Alt 的操作保留。
- 自动超时替换前保存最近一份上一队列，含快照、顺序和游标，图片纳入引用回收。提供非模态恢复入口，恢复替换当前队列，不合并、不自动粘贴，并清除分组计时；恢复后首次复制追加。清空队列同时清除恢复记录，确认文案明确说明。
- 暂停、排除应用、不支持的内容、自身写回不改变计时或自动分组。切换模式、调整间隔、重启后保留队列与游标、清除计时；自动模式首次复制追加现有队列。重启绝不自动粘贴。

### 3.3 同步与删除状态

- 历史同步和实时系统剪贴板同步独立，默认仅历史同步。
- 用户主动删除一个历史条目时产生 `DeleteItem` tombstone；离线设备之后必须接收该事件。
- **本地容量淘汰不生成全局删除事件**，只删除本机非收藏的副本及缩略图；否则一个低存储设备可能误删所有设备历史。未来来自远端的历史可按需重新下载；本地保留 `evicted` 状态以避免立即反复下载。
- 清空历史是高风险操作：必须明确提示“将同步删除已同步历史”，可要求二次确认。可独立提供“只清理本机缓存”入口。删除 tombstone 的 GC 需考虑长期离线设备；V1 不以固定短 TTL 直接清除未确认的删除事件。
- 收藏/取消收藏会同步；采用每条目的版本事件与确定性冲突规则（如 `(logicalCounter, deviceId)` 排序），不直接信任物理墙上时钟。

## 4. 数据模型与本地持久化

建议 Windows `SQLite + Dapper` 或原生轻量数据访问层；Android `Room + SQLite`。图片 Blob 存储在应用私有目录，数据库记录文件引用与校验值。SQLite 使用 WAL、迁移版本和事务，图片写入 `tmp -> verify -> atomic move -> DB commit`，并有启动时孤儿文件清理机制。

核心表（概念模型，最终 SQL 在实施阶段确定）：

| 表 / 实体 | 主要字段 | 约束 |
| --- | --- | --- |
| `clipboard_items` | item_id, content_id, type, text, blob_id, first_at, last_at, favorite, deleted_at | content_id 唯一；删除以 tombstone 表达 |
| `blobs` | blob_id, sha256, mime, width, height, bytes, local_path, source_representation | sha256 唯一；引用计数或可达性 GC |
| `image_assets` | asset_id, item_id, original_blob_id, compatible_blob_id?, thumbnail_blob_id?, width, height, origin_platform, origin_format | 原件与兼容表示可共用 Blob；缩略图可重建 |
| `captures`（可裁剪保留） | capture_event_id, item_id, device_id, captured_at, source_app | 事件去重，不意味着每次复制都必须永久存明细 |
| `paste_queues` | queue_id, state, cursor, created_at, updated_at | 每设备至多一个活动队列（V1 默认值） |
| `queue_entries` | queue_entry_id, queue_id, item_id, position, snapshot_blob_id | position 有序，同 item_id 可重复 |
| `devices` | device_id, device_name, public_key, trust_state, last_seen | 每设备稳定标识，不作为认证唯一凭证 |
| `changes` | op_id, device_id, seq, kind, item_id, payload_ref, created_at | `(device_id, seq)` 唯一，幂等处理 |
| `sync_cursors` | peer_id, channel, last_seq / seen_vector | 每通道持久化同步进度 |
| `settings` | key, value, version | 不存明文凭证 |

推荐默认保留策略（**第四轮已决策的是 bounded；以下具体数值为设计默认值，可配置**）：5,000 条非收藏历史、图片总占用 1 GiB、单图 25 MiB；另设解码后的最大像素数限制，防止小文件引发超大内存占用。收藏项不受自动淘汰，但应显示其占用并提供手动管理。低剩余磁盘空间时暂停图片捕获而非静默损坏。

敏感数据：Windows 可按进程名/路径排除；默认提供常见密码管理器的可编辑排除建议，但不要自信地声称能检测所有密码。Android 标记为敏感的内容应在能力许可时拒绝记录或同步；日志不含剪贴板正文或凭证。提供暂停、清理、导出诊断日志（脱敏）。

## 5. 系统架构与模块边界

采用双端原生模块化单体，不共享业务二进制代码；共享 `protocol/` JSON Schema、接口文档、测试向量与同步兼容性测试。

```mermaid
flowchart TD
    subgraph Windows
      WUI["WinUI 浮窗 / 设置"] --> WA["Application 层"]
      WA --> WC["Clipboard/Hotkey Win32 适配器"]
      WA --> WD["SQLite + Blob Store"]
    end
    subgraph Android
      AUI["Compose UI"] --> AA["Application 层"]
      AA --> AC["Clipboard / Shizuku 适配器"]
      AA --> AD["Room + Blob Store"]
    end
    WD <--> WS["Windows Sync Engine"]
    AD <--> AS["Android Sync Engine"]
    WS <--> T["LAN 或 WebDAV"]
    AS <--> T
```

两端逻辑接口：`IClipboardCapture`, `IClipboardWriter`, `IHistoryRepository`, `IPasteQueueService`, `ISyncTransport`, `IBlobStore`, `ICredentialVault`。不同语言采用语义一致的接口，不追求一一对应的源代码。

Windows 的系统托盘与消息循环、全局热键、目标窗口焦点恢复应封装在平台层；UI 线程与截图/哈希/磁盘/网络工作线程隔离。Android 的普通、Shizuku 适配器使用能力状态枚举 `Available/PermissionRequired/Unavailable/Error`。权限升级只发生在用户主动选择增强模式后。

### 5.1 Windows / Android 图片剪贴板互通专项设计（V1.1）

**结论**：图片同步只交换平台无关的 `ImageAsset` 元数据与二进制 Blob；Windows 与 Android 各自负责剪贴板格式读取、无损兼容转换和写回。优先传输可获取的原始编码文件；当源数据仅为内存位图或目标不支持原始格式时生成无损 PNG。缩略图用于展示，不能替代原图。

#### 5.1.1 三层表示与生命周期

| 表示 | 说明 | 存储 / 传输策略 |
| --- | --- | --- |
| `original` | 源程序暴露的 PNG/JPEG/WebP 等编码流；如果源只有 DIB，则用 PNG 无损规范化并标记 `normalized` | 必须持久化并同步，优先直接使用 |
| `compatible` | 可选的无损 PNG 兼容表示 | 原图已兼容时引用同一 Blob；按需生成/传输，避免 JPEG 无条件膨胀 |
| `thumbnail` | 小尺寸历史列表图片 | 本地派生缓存，可用 WebP/JPEG/PNG，不要求跨端同步 |

`ImageAsset` 和图片字节的生命周期独立于平台剪贴板：Android 源 `content://` URI 可能失效，不能当作永久历史地址；Windows 的位图格式和延迟渲染源可能在源进程退出后不可用。捕获时应及时将数据导入应用私有临时文件、校验并持久化。**同步成功不等于目标应用必然支持粘贴该图片**，界面可提供 Android 分享、Windows 另存为备用操作。

#### 5.1.2 Windows 捕获与写回

使用 Win32 剪贴板格式枚举/读取 + WIC 图像编解码；WinRT `DataPackageView.GetBitmapAsync()` / `DataPackage.SetBitmap()` 可作为高层适配路径。建议优先识别已注册的 `PNG` 格式并保留编码流，再尝试 `CF_DIBV5`、`CF_DIB`、`CF_BITMAP`、WinRT Bitmap；实际按格式可用性与质量信息决策，不把这个列表误当成系统强制格式优先级。

- DIB/Bitmap 不等于 PNG；需校验行方向、stride、BGRA/RGBA、Alpha、颜色配置文件及像素边界。
- 仅有 DIB/Bitmap 时通过 WIC 无损编码 PNG，记录来源 `originFormat` 与 `representation=normalized`。
- 写回时尽可能同时提供目标程序常见的 `PNG` 注册格式和 `CF_DIBV5`，必要时 `CF_DIB`；可通过平台支持的延迟生成避免无谓编码，但必须保证粘贴前数据仍可提供。
- Windows 剪贴板监听可通过 WinRT `Clipboard.ContentChanged` 或 Win32 `AddClipboardFormatListener/WM_CLIPBOARDUPDATE`，去重与来源抑制仍在应用层处理。
- 本项目的文件剪贴板 `CF_HDROP` 不属于 V1 图片捕获范围；不把复制图片文件和复制图片像素混为一谈。

#### 5.1.3 Android 捕获与写回

Android 使用 `ClipboardManager` 获取 `ClipData`，识别 `ClipData.Item` 中的 `content://` URI；通过 `ContentResolver.getType()` 与 `openInputStream()` 检验并读取真实图像流，保存到应用私有存储。不要把 URI 字符串当作图片内容，也不要在后台权限不可用时假设能读取剪贴板。

写回使用应用自己的 `ContentProvider` / 可受控的 `FileProvider`，为已持久化 Blob 生成 `content://` URI，用 `ClipData.newUri(contentResolver, label, uri)` 和 `ClipboardManager.setPrimaryClip()` 写入。Provider 需要正确返回 MIME、流及必要的读取权限；不要长期授予无范围的全局文件访问。验证目标 App 的 URI 权限与 MIME 支持；当目标文本框不支持图片粘贴时，提供通过系统 Sharesheet 分享图片的操作。

#### 5.1.4 V1 格式支持矩阵

| 格式/来源 | 捕获与保存 | 同步载荷 | 粘贴策略 |
| --- | --- | --- | --- |
| PNG（含透明） | 原始编码 | 原始 PNG | Windows 多格式；Android Provider URI |
| JPEG | 原始编码，保留可得元信息 | 原始 JPEG | 接收端可直接使用则不转换 |
| BMP/DIB | WIC 无损规范化 | PNG | 通过平台适配器恢复 |
| 静态 WebP | 支持可解码的来源，保留原件 | WebP 或必要时 PNG | 目标不支持再生成兼容表示 |
| GIF 动图 | 尽量保留编码原件 | GIF | 系统粘贴可能只保留首帧，须说明限制 |
| HEIC/AVIF | 有系统解码能力时可选支持 | 原件或兼容 PNG | 首版不承诺各机型稳定支持 |
| HTML 图片 URL / 文件复制 | V1 不主动下载，不属于图片像素剪贴板 | 无 | 后续单独扩展 |

保留原始编码不意味着保证保留所有来源文件属性。EXIF 方向、ICC 配置与颜色管理会影响呈现结果；兼容 PNG 转换应尽量保持可见像素、尺寸和透明度，不承诺逐字节还原原始编码。

#### 5.1.5 建议协议模型

```json
{
  "schemaVersion": 1,
  "assetId": "uuid",
  "type": "image",
  "width": 1920,
  "height": 1080,
  "original": {
    "blobId": "sha256:...",
    "mimeType": "image/png",
    "byteSize": 458291,
    "representation": "normalized"
  },
  "compatible": null,
  "thumbnail": null,
  "origin": { "platform": "windows", "sourceFormat": "CF_DIBV5" }
}
```

`original` 是必需字段；`compatible` 和 `thumbnail` 可缺省。`assetId` 是逻辑资源身份，`blobId` 是字节内容校验/寻址身份，不能相互替代。具体字段应在 `protocol/schema/image-asset.v1.json` 冻结；接收端先验证元数据限制、下载哈希、MIME 魔数、解码宽高及像素上限，再原子提交。

#### 5.1.6 去重和安全

- V1 先用文件字节 `blobHash` 做可靠去重；同一同步内容通过 `assetId/opId` 幂等，不能依赖图片重新编码后哈希一致。
- 可选 `pixelHash` 必须明确 EXIF 方向、ICC/sRGB、RGBA8、Alpha、行顺序、字节序；跨编码 JPEG 有损差异不应强行认定相同。
- 同时限制压缩字节数和解码像素数，防止高压缩比图片造成内存耗尽。图片 URL 不主动远程抓取；损坏格式或 URI 失效应产生可诊断状态，不保存伪图片。
- 原图可直接使用时不进行转码；兼容表示和缩略图按需缓存、引用计数回收。不得让同步过程中途失败的 Blob 出现在有效历史中。

#### 5.1.7 双端测试矩阵

每个方向都要验证 **捕获 → 持久化 → 传输/校验 → 对端预览 → 写回剪贴板 → 代表性目标应用粘贴**；不仅验证历史列表出现缩略图。

| 样本 | Win → Android | Android → Win | 关键断言 |
| --- | --- | --- | --- |
| 普通 PNG | 必测 | 必测 | 尺寸/像素一致 |
| 透明 PNG | 必测 | 必测 | Alpha 无黑底/白边 |
| JPEG 照片、EXIF 旋转 | 必测 | 必测 | 方向与画质保持 |
| Win 截图 DIB | 必测 | 不适用 | 无损规范化 PNG |
| Android `content://` 图片 | 不适用 | 必测 | URI 失效前完成持久化 |
| 静态 WebP | 必测 | 必测 | 可解码，必要时兼容 PNG |
| 大图、异常尺寸、损坏数据 | 必测 | 必测 | 安全拒绝且不崩溃 |
| ICC 广色域、GIF 动图 | 建议 | 建议 | 记录颜色或动画退化限制 |

原生实现选型：Windows 优先 Win32 + WIC；Android 优先 ClipboardManager + ContentResolver + ImageDecoder/BitmapFactory + ContentProvider。**V1 不要求 SkiaSharp 或跨平台图片库**，仅在实测发现原生解码器缺口后再通过 ADR 引入。

## 6. 同步协议设计（Draft Protocol v1）

### 6.1 总体约定

- 每台设备生成持久 `deviceId` 与独立密钥对；LAN 配对通过双方确认短码/指纹建立信任。
- 用户在设置中明确选择 `LAN` 或 `WebDAV` 为当前主动通道。切换前完成本地变更落盘，切换后用统一事件身份和同步游标补齐；禁止因为通道变化生成新内容 ID。
- 所有操作有 `opId`（全局唯一）与 `(originDeviceId, seq)`；重复投递幂等。内容项的 `contentId` 不代表操作事件 ID。
- 事件：`UpsertItem`, `TouchItem`（允许合并为最新使用元数据）, `SetFavorite`, `DeleteItem`, `BlobAvailable`；不传播本地容量淘汰与队列状态。
- 实时剪贴板推送仅在用户开启该功能时执行；它是一个独立的短生命周期操作，不覆盖历史事件处理。远端回写不能再次广播。
- 图片同步发送 `ImageAsset` 元数据 + 所引用的原始/必要兼容 Blob；接收端按 MIME 与能力生成适合本地剪贴板的格式。缩略图默认本地派生，无须跨端同步；原件可用时不无条件转 PNG。
- 保留协议版本 `protocolVersion=1`、能力协商、尺寸限制、消息校验；遇到未知版本应提示而非错误解析。

### 6.2 LAN 通道

推荐 mDNS 发现 + TLS 传输（允许平台可用的安全实现）+ 设备配对确认；可通过 HTTP API 或 WebSocket 传递事件与二进制 Blob。首次配对必须显式确认，之后公钥固定绑定设备身份，支持移除/撤销已配对设备。仅同网发现不等于认证，不能使用公共硬编码密钥。

握手概念：`Hello(protocolVersion, deviceId, capabilities, nonce) -> Pair/Authenticate -> ExchangeCursors -> FetchChanges -> FetchMissingBlobs -> Ack`。图片使用有大小限制的分块传输与 SHA-256 校验，写入临时文件，校验通过后提交。连接中断按事件与 Blob ID 恢复，不将一次发送当作唯一数据副本。

### 6.3 WebDAV 通道

2026-11-07实施细化见 [P5计划](webdav-p5-development-plan.md)：默认手动、可选5分钟前台同步（Windows驻留运行可执行）；每上传设备独立批次日志保留原事件身份；本轮不做E2EE与云端自动回收。原建议布局以冻结的WebDAV v1协议为准。

P5.1～P5.6实现与宿主机验证见[开发记录](webdav-p5-progress.md)；真实服务/真机项目见[验收表](webdav-p5-acceptance.md)，未确认为通过。Android仅前台运行WebDAV，不沿用LAN常驻服务；WebDAV仅历史同步，不提供实时剪贴板。

不使用所有设备共同覆盖的单个 `history.json`。建议每设备单写者的追加式目录，避免多设备同时修改同一对象：

```text
/clipboard/v1/
  devices/{deviceId}/changes/{000000000001}.json
  devices/{deviceId}/changes/{000000000002}.json
  blobs/{sha256-prefix}/{sha256}
  metadata/protocol.json
```

写入变更文件采用唯一、单调 seq，上传后才能推进本地远端提交游标；读方按各设备目录列举并逐步处理。若服务端支持可用的 `ETag/If-None-Match`，用于条件创建和缓存；但必须用重试、列举与幂等处理应对不同 WebDAV 服务端的实现差异。Blob 通过哈希命名，上传后校验（如可支持则读取并验证），再发布引用它的变更。

WebDAV 使用 HTTPS（不允许默认明文 HTTP 到公网），凭证分别存于 Windows Credential Manager 或 Android Keystore 保护的凭证存储；不要放入 JSON 日志。无在线设备推送保证；同步周期由设置控制、带指数退避和随机抖动。用户可手动立即同步。

**同步安全边界**：WebDAV 的 HTTPS 保障传输安全，但服务端通常能读取内容；V1 若不实现端到端内容加密，设置界面必须清楚提示这一点。LAN 配对身份验证与 TLS/应用层加密需要 Spike 选型验证。

### 6.4 一致性、冲突与删除

- 内容新增可交换、可重放；相同 `contentId` 合并为同一逻辑条目，保留来源信息，最近使用可采用来源设备独立统计再聚合，不记录或聚合复制次数。
- 同一个条目的并发收藏更新采用 `(logicalCounter, deviceId)` 的确定性总序；避免依赖设备时钟。删除优先于其前序版本的属性变更。用户删除后若再次主动复制相同内容，应创建新的生命周期/实例代号，防止旧 tombstone 永远禁止此内容重新出现。
- 旧设备离线重连：按 origin seq 补齐变化；不能把较旧 Upsert 覆盖较新删除。墓碑清理需确认所有已知设备水位，或使用显式设备撤销/全量重建协议。
- 实时剪贴板冲突：默认关闭；开启时原则上仅将用户主动的本地复制推送给其他设备，对短时间并发更新采用确定性事件优先级，界面可暂时提示来源。不要保证绝对跨端实时一致。
- LAN 与 WebDAV 切换后可使用同一 event ID 去重；但如果切换期间另一个设备只连接旧通道，只有双方再次在兼容通道上相遇时才保证最终补齐。

## 7. 隐私、故障与降级

| 场景 | 处理 | 不变量 |
| --- | --- | --- |
| 全局热键冲突 | 提示并引导重新绑定 | 不覆盖系统快捷键 |
| 剪贴板暂时被占用 | 异步有限重试，超时提示 | UI 不冻结 |
| 目标窗口消失/高权限 | 将条目复制到系统剪贴板，提示手动粘贴 | 队列不误报成功 |
| 图片 URI 过期 | 显示不可访问状态，不上传损坏数据 | 原条目可诊断 |
| 磁盘不足 | 停止新图片落盘、释放无引用临时缓存 | 已提交记录安全 |
| 程序崩溃 | SQLite 恢复，队列游标落盘 | 不自动执行粘贴 |
| Shizuku 掉线 | Android 通知一次并降级，可点按恢复 | 普通模式可用 |
| 网络离线 | 变更排队、可手动重试 | 不影响本地操作 |
| WebDAV 401/403 | 暂停同步并提示修复凭证 | 不清理本地数据 |
| 图片上传一半 | 临时上传与校验，引用不发布 | 不产生有效破损项 |
| 用户删除 | 写 tombstone 并同步 | 旧副本不复活 |
| 自动容量淘汰 | 本地清理，不发全局 tombstone | 不误删其他设备历史 |

安全默认：本地优先、历史同步可开、实时剪贴板同步默认关；手动开启设备配对和远端保存，敏感应用排除、暂停监控、保留上限、一键清除，清理全局历史时二次确认。诊断日志不记录正文、图片、WebDAV 密码或 token。

## 8. 非功能目标与测量方法

以下为工程验收目标而非既有实测承诺；所有 P95 测试需记录设备、OS 构建、样本数量和测量口径。

| 指标 | 初始目标 | 测量方法 |
| --- | --- | --- |
| Windows 浮窗温启动唤出 P95 | ≤150 ms | 100 次本地全局热键至可交互时间 |
| Windows 空闲私有内存 | 争取 ≤100 MiB | 运行 30 分钟、无任务、排除首次 JIT 峰值 |
| Windows 空闲 CPU | 接近 0%，平均 <1% | 稳定后台 30 分钟采样 |
| 10,000 条文本搜索 P95 | ≤100 ms | 本地 SQLite FTS 基准，至少 100 查询 |
| 本地复制捕获 | 不阻塞 UI，不丢失可读取普通文本 | 连续复制 100 次自动化脚本 |
| LAN 文本传播 P95 | ≤1 s（正常同网） | 100 次小文本，设备配对且在线 |
| 图像处理 | 缩略图异步，无明显列表卡顿 | 100 张大小混合图像滑动与复制 |
| 数据可靠性 | 重复投递不重复，崩溃不损坏已提交项 | 故障注入、杀进程、重启恢复 |
| 同步一致性 | 离线重连最终收敛 | 断线/重试/并发删除测试 |
| Android 后台 | 可观察耗电、存活、授权状态 | 真机 24h 采样；增强模式可靠性另报 |

对 Android 不承诺在所有厂商系统上 100% 自动后台捕获；必须通过能力展示和通知让用户知情。应用安装体积、启动时间与耗电在 Spike 后设置具体量化阈值。

## 9. 验收测试清单（Given / When / Then）

| ID | 前置 Given | 操作 When | 预期 Then |
| --- | --- | --- | --- |
| AT-01 | 本地历史空 | 复制文本 A | 新增一条 A |
| AT-02 | 已有 A | 再复制 A | 仍一条，`copyCount` / 最近时间更新 |
| AT-03 | 开启收集 | 复制 A、B、A、C | 自动队列 A、B、C |
| AT-04 | 队列 A、B、C | 手动从历史加入 A | 队列 A、B、C、A |
| AT-05 | 队列 Ready | 连续触发专用热键 | 按 A、B、C、A 请求粘贴，普通 Ctrl+V 不被接管 |
| AT-06 | 队列游标为 2 | 重启应用 | 队列和游标恢复，不自动发起粘贴 |
| AT-07 | Windows 当前目标应用存在 | 浮窗选文本 Enter | 浮窗关闭，目标应用被请求粘贴 |
| AT-08 | 快捷键被占用 | 应用注册热键 | 提示冲突，支持重新绑定 |
| AT-09 | 有 PNG 透明图片 | 捕获、保存、恢复 | 尺寸、透明度保持（允许平台表示转换） |
| AT-10 | Android 仅普通模式 | 在其他 App 后台复制 | 不声称自动捕获；手动入口可用 |
| AT-11 | Shizuku 权限有效 | 后台复制普通文本 | 在受支持测试设备上进入历史 |
| AT-12 | Shizuku 服务停止 | 后台复制 | 一次主动通知，普通模式继续使用 |
| AT-13 | 双端 LAN 已配对 | Windows 复制 A | Android 历史出现 A；实时同步关闭时系统剪贴板不被强制覆盖 |
| AT-14 | WebDAV 可用 | 离线连续复制后上线 | 增量历史全部补齐，内容无重复 |
| AT-15 | 重复收到同 opId | 重放网络事件 | 本地仅处理一次 |
| AT-16 | Android 离线且有旧 A | Windows 主动删除 A，Android 上线 | A 被标记删除，不复活 |
| AT-17 | 设备达到自动容量阈值 | 清理最旧非收藏项 | 仅本机淘汰，不生成全局删除事件 |
| AT-18 | A 收藏，达到阈值 | 自动清理 | A 仍可访问，空间占用可查看 |
| AT-19 | 图片上传被中断 | 重试恢复 | 仅校验完成的 Blob 可被引用 |
| AT-20 | WebDAV 凭证无效 | 触发同步 | 错误可见，本地复制/历史正常 |
| AT-21 | 两设备并发切换收藏 | 同步重试顺序不同 | 最终同一状态，规则确定 |
| AT-22 | 用户清空所有同步历史 | 明确确认 | 产生删除事件并传播，保留审计性元数据 |
| AT-23 | 用户删除 A 后又复制 A | 新复制 | 新生命周期可出现，不被旧 tombstone 阻断 |
| AT-24 | Windows 与 Android 分别上传同图不同编码 | 同步 | 内容哈希策略清晰且不丢图片；无法统一时接受不同条目并记录原因 |
| AT-25 | Windows 复制 `CF_DIBV5` 截图 | 同步到 Android 并粘贴 | 转换为 PNG 后尺寸、透明度与可见像素保持 |
| AT-26 | Android 复制 `content://` 图片 | 立即持久化后撤销源访问 | 原件仍能同步到 Windows 并正常预览 |
| AT-27 | 接收端已拥有同一 `assetId/opId` | 同步端重复发送图片 | 不重复产生记录/Blob，引用关系有效 |
| AT-28 | 大图、高压缩比或损坏编码 | 尝试捕获/同步/预览 | 同时校验字节数和像素数，安全失败且不崩溃 |
| AT-29 | Android 目标 App 不支持 URI 图片粘贴 | 用户点击粘贴 | 提示不支持并提供 Sharesheet 分享备用操作 |
| AT-30 | JPEG/PNG/WebP 原件在两端可解码 | 进行多次同步 | 保留原编码字节，不无条件转码压缩，缩略图不替代原图 |

**测试分层**：两端领域模型单测；SQLite 集成测试；共享协议契约测试（JSON fixture）；LAN/WebDAV 本地模拟服务测试；Windows UI 自动化；Android 仪器测试；ColorOS 真机手动回归；异常网络与杀进程故障注入。

## 10. 开发分阶段计划与交付物

P4 实施按 [LAN 分阶段计划](lan-p4-development-plan.md) 拆分 P4.1～P4.6；多设备 Windows 端点、Android 客户端、双方短码配对，实时发送/接收默认关闭。P4.1～P4.6已实现并完成宿主机验证，AT-13/15/16/17/21仍待用户真机结果；详见[开发记录](lan-p4-progress.md)。

P1 的逐次开发范围、验收条件与交付边界见 [Windows P1 分阶段开发计划](windows-p1-development-plan.md)。

P3 的逐次开发范围、任务与验收条件见 [Android P3 分阶段开发计划](android-p3-development-plan.md)。P3 仅交付普通模式本地 MVP；LAN 在 P4、WebDAV 在 P5；Shizuku 增强已提前拆分为 S1～S5，见 [增强计划](android-shizuku-development-plan.md)。该计划同时明确衔接当前 Windows 实现时不再记录复制次数。

| 阶段 | 重点工作 | 退出标准 |
| --- | --- | --- |
| P1：Windows 本地 MVP | C# WinUI 3 浮窗、托盘、SQLite、文本/图片历史、搜索、收藏 | AT-01/02/07/08/09 通过 |
| P2：队列功能 | 收集开关、手动排序/重复、FIFO、游标回退、恢复 | AT-03/04/05/06 通过 |
| P3：Android 本地 MVP | Compose MD3 历史/队列/设备 UI、Room、图片 URI、标准模式 | 普通模式流程可用，AT-10 通过 |
| P4：LAN 协议 | 设备发现、配对、事件增量、Blob、删除、幂等 | AT-13/15/16/17/21 通过 |
| S1～S5：提前 Android 增强 | Shizuku 能力、后台监听与失效通知 | 实现/宿主机验证完成，AT-11/12 待用户真机验收 |
| P5：WebDAV | HTTPS/WebDAV、游标、重试 | AT-14/19/20 通过 |
| P6：稳定化与发布 | 安全审计、性能压测、安装/更新、文档、开源许可证与 CI | 全部关键 AT 通过，性能报告，Beta 发布 |

推荐仓库组织：`apps/windows/`, `apps/android/`, `protocol/schema/`, `protocol/fixtures/`, `docs/prd/`, `docs/adr/`, `tests/interop/`。先单仓库维护，两个客户端独立构建，使用 GitHub Actions 做 .NET、Gradle、Schema 与协议测试。具体包版本随开工时选择并固定锁文件。

## 11. 风险与矛盾审查

| 风险 / 潜在矛盾 | 影响 | 解决方式或决策 |
| --- | --- | --- |
| “严格去重”与“手动允许重复” | 队列结构冲突 | 已明确自动捕获去重、手动新增独立 QueueEntry |
| “原图”与 Windows DIB / Android URI | 无法永远得到来源原编码 | 保存可获得原始字节；否则无损规范化并注明来源表示 |
| PNG 兼容表示与 JPEG/WebP 原件 | 无条件转 PNG 导致体积膨胀 | 原件优先，必要时按需生成 PNG，缩略图独立缓存 |
| Android 图片 URI 权限/生命周期 | 历史只能存 URI 将很快失效 | 立即读取到私有 Blob；写回使用自身 ContentProvider 和有效权限 |
| 图片跨格式哈希不一致 | 错误去重或重复 | V1 以 blobHash + assetId/opId 幂等；pixelHash 延后到严格规范化后 |
| 解码炸弹与不可信图片 | 内存或 CPU 耗尽 | 同时限制字节与像素、解码失败隔离，严格校验后提交 |
| Android 后台自动捕获 vs 系统限制 | 高风险兼容性 | 可选 Shizuku + 真机 Spike + 主动失效通知，标准模式兜底 |
| “粘贴成功”无法可靠观测 | 错误推进队列 | 记录“已触发粘贴”，可回退重试；不宣称目标已接收 |
| 双端同步删除 vs 本机容量限制 | 意外全局数据丢失 | 用户删除传播；自动淘汰仅本地，不传播 |
| 同一内容删除后再次复制 | 旧 tombstone 永远屏蔽内容 | 使用独立生命周期/实例 ID |
| LAN/WebDAV 手动切换 | 旧通道设备可能暂时错过变更 | 同一事件日志、持久游标，重新进入共享通道补齐 |
| WebDAV 多设备同时写入 | 覆盖/数据丢失 | 设备分目录单写者、不可变增量文件，幂等读取 |
| 实时剪贴板双向回环 | 覆盖/无限循环 | 默认关闭，来源标识 + 事件 ID + 回写抑制 |
| 轻量目标与两个完整 UI 框架 | 运行时与常驻开销 | 不添加 Electron/WebView 后端；量化内存/启动目标，按测量优化 |
| 端到端加密范围不明 | 用户可能误以为 WebDAV 内容不可见 | 明确 HTTPS ≠ E2EE；若 V1 无 E2EE 则清楚标记 |
| 密码/敏感内容可能被捕获 | 严重隐私风险 | 排除、暂停、敏感标记、默认关闭实时同步；仍需告知非完美检测 |

## 12. 架构决策记录（ADR）及保留问题

**ADR-001**：双端原生 UI + 平台原生剪贴板适配器，共享协议而非业务二进制。  
**ADR-002**：本地 SQLite + 文件 Blob，队列/历史/系统剪贴板分离。  
**ADR-003**：LAN / WebDAV 手动选一路主动通道，共享事件模型。  
**ADR-004**：历史与实时剪贴板同步分开，实时默认关闭。  
**ADR-005**：用户主动删除全局传播；容量淘汰仅本地。  
**ADR-006**：Android Shizuku 可选，不作为标准模式前置依赖。  
**ADR-007**：Windows 连续粘贴使用专用快捷键，不覆盖 Ctrl+V。
**ADR-008**：图像采用 `ImageAsset + 原件 Blob + 按需无损 PNG 兼容表示 + 本地缩略图`；平台剪贴板格式在适配器边界转换。

## 13. 参考资料（主要规范/官方资料）

- Microsoft Windows 剪贴板：<https://learn.microsoft.com/en-us/windows/apps/develop/communication/copy-and-paste>
- Microsoft `Clipboard.ContentChanged`：<https://learn.microsoft.com/en-us/uwp/api/windows.applicationmodel.datatransfer.clipboard.contentchanged>
- Microsoft `RegisterHotKey`：<https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-registerhotkey>
- Android Clipboard / Compose：<https://developer.android.com/develop/ui/compose/touch-input/copy-and-paste>
- Android 10 剪贴板权限：<https://source.android.com/docs/whatsnew/android-10-release>
- Shizuku 官方使用说明：<https://shizuku.rikka.app/guide/setup/>
- WebDAV RFC 4918：<https://www.rfc-editor.org/rfc/rfc4918>
- HTTP Semantics RFC 9110：<https://www.rfc-editor.org/rfc/rfc9110>
- Windows Clipboard Formats：<https://learn.microsoft.com/en-us/windows/win32/dataxchg/clipboard-formats>
- Windows WIC：<https://learn.microsoft.com/en-us/windows/win32/wic/-wic-about-windows-imaging-codec>
- WinRT Bitmap 数据接口：<https://learn.microsoft.com/en-us/uwp/api/windows.applicationmodel.datatransfer.datapackageview.getbitmapasync>
- Android 图片剪贴板与 URI：<https://developer.android.com/develop/ui/views/touch-and-input/copy-paste>
- Android FileProvider URI 授权：<https://developer.android.com/reference/androidx/core/content/FileProvider>


2026-11-03 范围调整：Shizuku 增强由 P5 独立提前到 P3.5 后的 S1～S5，见 [实施计划](android-shizuku-development-plan.md)。P3.6 仍为整体验收，LAN/WebDAV 顺序不变；后文原阶段归属以此调整为准。
