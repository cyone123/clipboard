# Clip LAN 文件传输 v2

v2 独立使用 `/file-transfer/v2/{action}`，不改动 LAN v1、WebDAV v1、文件传输 v1。Android 始终主动连接。完成端到端实现后才返回 `capabilities`：`{version:2,receive:true,send:true,pageSize:128,maxEntries:10000}`。客户端查询 v2，404 后查询 v1；连接失败为未知。Android 在 v2 `list` 正文声明同样的能力，并在文件传输请求上携带可忽略的 `X-Clip-File-Versions: 1,2`。Windows 只在鉴权成功后读取该请求头：已连接的无监听客户端不带此头则为仅 v1，尚无鉴权联系则为未知。旧服务器忽略此头，v1 请求体与响应保持不变。单个普通文件大小已知不超过 1 GiB 或未知时沿用 v1；目录、多个选择或大文件选 v2。v1-only 提示升级，未知提示等待连接，不拆邀请。

## 清单与预算

字段与实现见 `BatchContract.cs` / `BatchContract.kt`。`BatchItem={id,kind,path,size}`，kind 为 file/directory；size 为非负有符号 64 位整数或 null，目录只能为 null。ID 是32位小写十六进制。相对路径 NFC，`/` 分隔，最多32段，每段1..255 UTF-16单元，总长4096；不得有控制字符、反斜杠、冒号、空段、`.`、`..`。目录必须显式列出，路径/ID不得重复，父项必须为目录。大小总和不得溢出64位。

清单顺序冻结。规范编码每项一行：`id + TAB + kind + TAB + Base64(UTF8(path)) + TAB + decimalSizeOrQuestionMark + LF`，无BOM。摘要是全部规范字节的 SHA-256 小写十六进制。禁止用实现特定的 JSON 序列化结果计算摘要。最多10000项，规范编码最多8 MiB，每页128项，尾页为剩余项。页 `{id,digest,index,items}` 从0连续。JSON控制请求上限1 MiB（包含签名正文转义）；清单页的实际 UTF-8 JSON 正文上限256 KiB，其余签名正文上限512 KiB。发送前检查页面编码预算，超限不创建邀请。

摘要 `{id,digest,count,files,directories,knownBytes,unknownFiles,roots,retryOf}`，roots 是清单顺序中的前16个顶层名称（完整列表通过清单读取），retryOf 可空。只有摘要可出现在邀请列表，绝对路径/URI永不发送。分页组装必须复算摘要和全部统计。缺页、重复页、摘要不符或任一非法项拒绝；未完整提交的任务不可见、不可接受。

## 请求和授权

沿用 TLS pin、单次 challenge、SignedRequest。签名 action=`file-v2-`加操作名。控制 POST；download GET / upload PUT 通过 X-Clip-Proof 携带 Base64(SignedRequest UTF8)。每次重新验证配对，签名 target 是 HTTPS 设备身份。任务键 `{id,digest,entry:null}`；文件键 entry 为清单条目 ID。任务、摘要、条目及收发角色共同授权，不能跨任务借用条目。

|操作|正文 / 行为|
|---|---|
|capabilities|{}；双向能力|
|list|{receive:true,send:true}；仅当前设备参与的完整任务摘要，轮询间隔1秒|
|offer|BatchSummary；客户端上传声明，相同ID仅接受完全一致声明和原发件人|
|manifest-put|BatchPage；仅发送方，允许完全一致重复页|
|commit|任务键；校验所有页，原子发布邀请，重复调用不重复邀请|
|manifest|任务键加 index；仅参与者可读对应页|
|accept / reject|任务键；仅接收方；本地Windows接收时先准备目录|
|download / upload|文件键；仅接收方下载/发送方上传，必须接受且为文件项；流结束后保留字节数和 SHA-256，下载结束后通过 details 查询 SHA-256 并在发布前校验，上传成功返回保存回执|
|saved|文件键加 bytes、hash；已发布文件的接收方回执；目录 bytes=0,hash=null；幂等且声明必须一致|
|entry-fail|文件键加 error；参与者报告单项失败，其余项继续|
|finish|任务键；仅所有项终结后按明细汇总 saved/partial/failed|
|cancel / fail|任务键；任一参与者可终止在途任务|

未配对/错误参与者403；声明、条目、状态错误400；未知路由404。控制响应包括任务摘要、角色、过期时间和状态；明细通过独立 details 操作按页获取（任务键加 index，与清单同页大小），线上 SavedPath 固定 null，实际保存路径/URI只留本地。最多64个在途任务、256条内存记录。每个任务至多2个文件流；只在文件轮到时打开来源。待提交/待接受10分钟过期，接受后60秒无活动失败；字节流每次读写刷新60秒空闲超时。等待保存回执最长24小时。拒绝/过期不创建内容。

## 状态和恢复

任务 staging → pending → accepted → saved/partial/failed；最后一个条目终结时原子汇总，finish 是幂等的结束确认；pending 可 rejected/expired；非终态可 cancelled/failed。条目 pending → transferring → delivered → saved 或 failed。目录也须回执。所有成功才 saved，成功与失败混合 partial，全失败 failed。锁内处理取消/发布/完成竞争，终态先到者保留；重复接受或回执不能重新打开正文或发布第二份文件。保存成功但回执丢失只补回执；delivered 文件禁止重新下载。错误原因只包含面向用户的描述，不含凭证。

接收前验证目录能力、可写性和已知空间。每个顶层项预留不冲突名称，子项沿用映射；所有层级处理平台名称转换冲突，禁止覆盖/合并。拒绝符号链接/联接点，目标祖先也不得是链接。临时目标与最终文件同目录，完整字节数及 SHA-256 验证通过后发布，发布后持久记录回执再发送。

关闭LAN/撤销配对/取消终止调度与流；保留发布内容，清理临时目标。重启标记 interrupted，不自动续传。主动重试建立关联原任务的新邀请，仅失败项及必要父目录，再次确认。相同设备和目标复用经过验证的目录映射；来源元数据变动重新确认。源映射与保存位置仅本地持久化。

阶段 5 的本机 HTTPS / Robolectric 回归见 [验证报告](../docs/lan-file-transfer-v2-validation.md)。本轮保留每任务 2 个文件、128 项/页、10,000 项、32 层、8 MiB 规范清单及 60 秒流空闲超时；顺序调度仅作为测试对照。实机测试和 UI 验收已按用户要求跳过，不据本机吞吐承诺 Wi-Fi 性能。

## 可选扩展 · 同一会话的断点续传

iOS 在签名的 capabilities 请求中声明 `{"resume":true}`，Rust 在响应中声明同名布尔值。双方支持时，大小已知的普通单文件也使用 v2。缺少能力时沿用原规则。所有请求照常验证身份、任务、方向、清单和条目。

- upload/download 签名正文可携带非负整数 offset（字节，首次为 0）。HTTP 仅传输剩余字节，Content-Length 为完整大小减去 offset。省略 offset 的旧请求不能覆盖挂起的上传。
- 带 offset 的请求可附加 manualResumes，表示本任务在 iOS 上手动继续的累计次数。接收方取同一任务已见的最大值，避免并行文件重复计数。该字段仅供显示，不触发重试或改变传输状态。按 retryOf 关联的新邀请单独计数。
- entry-fail 的 error 可用 source-changed、integrity、storage-full、file-access、connection 表示失败类别。接收方为未知值显示通用提示，避免直接展示对方传来的任意错误文本。
- upload 另签入完整文件的 SHA-256 小写十六进制 hash。接收端保留临时文件、累计摘要和已写入长度。连接中断后条目回到 pending，details.bytes 为可续传位置。续传必须匹配偏移和摘要，最终核对全长及全文件摘要才发布。若回执丢失，先查 saved 并核对摘要。
- download 使用接收端保留的已写入长度，不能超过服务端已发送进度。发送方重新验证源文件并重新计算前缀摘要，允许从 delivered 取回未收到的尾部。接收方校验完整文件并发送 saved。
- 仅在原 accepted 任务及两端进程内有效。Rust 端空闲 24 小时后释放，取消、撤销、退出及任务终态清理断点。系统暂停后回前台继续，普通网络失败由用户手动继续。重启仍遵循原有 interrupted 规则。
