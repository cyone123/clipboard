
# Clip LAN 文件传输 v1

Windows 在已有 LAN HTTPS 监听上提供 `/file-transfer/v1/`。Windows 和 Android 复用 [LAN v1](README.md) 的配对、TLS 公钥固定与单次挑战。`/v1/` 下的历史交换、实时剪贴板、Blob 和 [WebDAV](webdav-v1.md) 保持原有契约。

## 请求

JSON 控制请求使用 POST，并以 LAN v1 的 `SignedRequest` 作为请求体。二进制请求采用 GET 下载、PUT 上传，把该对象的 UTF-8 JSON 经标准 Base64 编码放入 `X-Clip-Proof`。签名中的 action 为 `file-v1-` 加上下表操作名，将操作、目标设备、挑战和声明绑定到一次请求。二进制请求的签名正文与邀请中的 `file` 相同。

| 操作 | 签名正文 | 授权与结果 |
| --- | --- | --- |
| `capabilities` | `{}` | 已配对设备可查询，返回 `{version:1,limit:1073741824}`。旧服务器返回 HTTP 404。 |
| `list` | `{revision:null}` 或上次返回的 `revision` | 返回 `{revision,transfers}`，仅含当前身份是收件人或发件人的记录。版本一致时最长等待 24 秒。 |
| `offer` | `{id,name,size}` | 已配对的无监听端提交给本地 Windows。相同发件人、ID 与声明的重复邀请返回原记录。 |
| `accept` / `reject` | JSON 字符串 ID | 指定接收端接受或拒绝来自 Windows 的邀请。Windows 接收 Android 来件时，在本地准备目标并更新状态。 |
| `download` | `{id,name,size}` | 接受后仅指定接收端可读 Windows 源文件。返回 HTTP 200 和文件字节。 |
| `upload` | `{id,name,size}` | 接受后仅指定发送端可写。返回 HTTP 204 代表 Windows 已保存。相同声明在已保存时重发仍返回 204。 |
| `saved` | JSON 字符串 ID | 下载已发送完且接收端落盘后确认。重复回执返回已保存记录。 |
| `cancel` / `fail` | JSON 字符串 ID | 在途的任一方可取消或报告失败，终止二进制流且保留终态。 |

除能力、列表和字节流以外，操作成功时返回 `{file,sender,recipient,expiresAt,state,bytes}`。文件 ID 和设备 ID 沿用 LAN v1 格式。文件名为单个文件名，无斜杠或控制字符，最多 255 个 UTF-16 代码单元。已知大小使用非负整数，Android 内容提供方未知时使用 `null`。路径、目录和内容 URI 保留在各自设备。请求鉴权失败返回 403，声明错误或当前状态不允许操作返回 400，二进制流中途失败会中止连接。

## 状态与落盘

Windows 保存邀请并负责过期。待接受的邀请保留 10 分钟。传输开始后使用独立的 60 秒空闲超时，按字节流进度刷新。下载发完后最多保留 24 小时等待回执。每端同时最多保留 64 条在途的服务端记录。接收方使用 64 KiB 缓冲区并限制输入最多 1 GiB，已知长度必须完全匹配。

`pending` 进入 `accepted` 或终态 `rejected`、`expired`。传输开始后进入 `transferring`。Windows 发送时先进入 `delivered`，收到接收方回执才进入 `saved`。Windows 接收时落盘即进入 `saved`。在途状态还可进入 `cancelled` 或 `failed`。有意义的状态变化会唤醒长轮询。

Windows 从同一读句柄发送文件。Windows 接收方使用目标目录内的临时文件，Android 接收方使用未发布的 MediaStore 条目或文档提供方的临时文档。接收完整并成功发布后才报告已保存。拒绝、取消和未完成的传输会清理临时内容。失败可由发送方重新选择来源，生成新邀请。成功但回执未到可重发原回执。
