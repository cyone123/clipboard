# Clip for iPhone

最低系统为 iOS 18.0，支持 iOS 27。用 Xcode 27 打开 [Clip.xcodeproj](Clip.xcodeproj)，选择 Clip 和 iPhone 模拟器。真机运行需在 Signing & Capabilities 选择自己的团队，按签名要求调整 Bundle Identifier。工程引用当前目录的 [ClipCore](Package.swift)，无第三方依赖。

当前版本提供离线历史页。点底部系统粘贴按钮导入一条文本或图片，点行尾按钮复制，点正文预览。右滑收藏，左滑删除，长按可查看操作。系统剪贴板只在用户操作时参与导入或复制。同步默认关闭。Debug 左上角的听诊器用于隔离测试，退出后不保留配对身份。正式同步和传输功能见[开发计划](../../docs/ios-development-plan.md)。

## 手动连接 TCP 转发地址

iOS 的配对、同步和文件传输使用 Network.framework，通过 TLS 1.2 或更高版本直连，固定 Windows 设备公钥。WebDAV 仍使用系统 HTTPS 信任。

使用 FRP 时选择纯 TCP 转发，手动输入 `https://服务器IP:映射端口`。转发端不能终止 TLS 或替换证书。首次配对务必在两台设备上核对六位码。转发可能让 Windows 将公网请求视为本机或内网请求，请在公网入口限制来源地址或使用私有隧道。客户端不会自动建立公网映射。

## 阶段 2–4 真机测试

建议使用测试历史和隔离的 WebDAV 目录。首次启用和切换目标会合并双方的现有事件，包括删除和收藏。只在前台自动同步，切到后台会停止任务。

1. **LAN** 在 Windows 启用 LAN 并开启配对窗口。iPhone 从设置进入「发现或手动配对」，选择电脑或输入 `https://电脑IP:47381`（以实际端口为准），双方核对六位码并确认。正式配对不要用听诊器。更换地址可重新配对。设置里左滑电脑撤销本机信任，电脑端也可独立撤销。
2. 分别新增文本、图片、收藏、删除，断网编辑后再连接。确认同步不改变系统剪贴板，缺正文时可点重试。收到记录后点复制，再到外部 App 粘贴。
3. **WebDAV** 填写与其他端完全一致的 HTTPS 仓库根目录（例如 `https://host/dav/clipboard/v1/`），使用应用密码测试读写，然后加入已有仓库或在空目录初始化。检查 Windows、Android 和 iPhone 双向收敛。仓库身份变化后需手动重新加入。仓库内容没有端到端加密。
4. **传输** 切回 LAN，在传输页选择电脑发送单个文件，反向在电脑发送后在 iPhone 选择目录接收。保持双方前台。单个普通文件大小未知或不超过 1 GiB 时走 v1，发送需要临时快照空间。检查空文件、重名、拒绝、取消、空间不足、断网和重启补回执。可将接收文件复制到电脑后用 `Get-FileHash` 对照原件。中断时取消旧任务并重新邀请。更大的单文件自动切到 v2。

## 阶段 5 · 批量传输

在「传输」页选择一台已配对电脑，用「选择文件」多选普通文件，或用「选择文件夹」发送目录。确认清单后由对方选择目标目录。需要双方都支持 v2，旧电脑仍可用 v1，连接失败时等待重新协商。文件夹包含空目录，不跟随符号链接。每个任务最多 10,000 项，单页 128 项，每次并行传输至多两个文件。

接收端为重名项分配新名称。每个文件在临时位置核对长度和 SHA-256 后再发布。发送端直接上传源文件，随后分块重读以校验电脑回执，请在完成前保持文件可读且不要修改。完成的文件保留。任务中断后不会自动续传，发送端可点「重试未成功的条目」重新确认当前来源和必要父目录。重试依赖电脑仍保留任务明细，以及系统文件授权仍有效。回执丢失时优先补发回执。

真机待验收项目

- 双向测试多选、同名文件、嵌套目录、空目录、零字节文件、129 项跨页和超过 1 GiB 的单文件。对照两端文件 SHA-256，并记录 iPhone 峰值内存。
- 传输中取消、切后台、撤销配对、断网或改动一个源文件。检查已发布内容保留，未完成临时文件清理，重试只包含未成功项及父目录。
- 保存后断网再重启，确认补回执不重复保存。在相同目录重试时验证目录映射，在新目录重试时验证重新分配。用仅支持 v1 的电脑验证兼容路径。

### 本地验证 · 2026-12-18

Windows Swift 测试启用 `$env:CLIP_LARGE_TEST='1'` 后运行 `./scripts/Test-iOS.ps1`，22 项通过。大文件用例以 64 KiB 缓冲写入 1 GiB 加 1 字节并核对独立计算的哈希，所在测试进程峰值工作集为 34,959,360 字节（约 33.3 MiB）。运行该用例需临时目录至少有 1.1 GiB 空间。该测量仅覆盖 Windows 核心测试，未测 iOS 网络栈。

`dotnet run --no-build --project tests/Clipboard.Lan.Tests` 通过 227 项检查。Swift 语法和 Xcode 工程文件格式检查通过。阶段 5 尚未进行 Apple SDK 编译或真机互传。

## 下载真机测试包

推送 iOS 代码到 `ios` 或 `main` 会触发 [Clip iOS unsigned IPA](../../.github/workflows/ios-ipa.yml)。在 GitHub Actions 中打开对应提交的运行记录，从 Artifacts 下载 `Clip-ios-unsigned-<提交短哈希>.ipa`，保留 14 天。摘要中提供 SHA-256。测试包使用 Debug 配置，包含互操作测试页，需自行重签后安装到 iOS 18.0 及以上版本的真机。工作流无需 Apple 证书或描述文件。

## 从仓库根目录验证

Windows 使用 PowerShell、Swift、MSVC x64 和 Windows SDK。测试脚本为本机 Swift 6.4.4 缺失的并行程序集在 `.tools/ios-tests` 准备本地副本，环境变量在运行结束后恢复。Windows 使用系统 BCrypt 和 WinSQLite，Apple 平台使用 CryptoKit 和 SQLite3。

```powershell
./scripts/Test-iOS.ps1
dotnet run --project tests/Clipboard.Lan.Tests
```

macOS 使用以下命令，Swift 测试还会覆盖 ImageIO 的原生解码。共享向量位于仓库内，测试时保留完整目录结构。

```sh
swift test --package-path apps/ios
xcodebuild -project apps/ios/Clip.xcodeproj -scheme Clip -configuration Debug \
  -destination 'generic/platform=iOS Simulator' CODE_SIGNING_ALLOWED=NO build
```

## 真机核对步骤

1. Windows 与 iPhone 连入同一可信局域网，Windows 在仓库根目录执行 `dotnet run --project tests/Clipboard.Lan.Tests -- --ios-probe`。测试进程仅使用内存数据库与临时身份，监听随机端口，配对窗口为 120 秒。用电脑的局域网 IPv4 地址替换输出中的占位符。
2. 在 Debug 测试页输入完整 HTTPS 地址并允许本地网络访问。核对两端六位码后，电脑输入 `yes`，手机点确认。若不一致则取消，下一次测试重新启动测试端。
3. 手机先使用错误公钥重连，必须由 TLS 回调明确拒绝，再使用已确认的公钥重连，取挑战并签名发送空 exchange。双方均须显示成功。该测试不会交换真实历史。
4. 在测试页选一个空的本地测试目录，确认能创建临时文件、改名并清理。拒绝授权或取消后检查无文件遗留。
5. 从其他 App 复制含换行的文本或图片，切回 Clip，确认列表未变化。手动粘贴后验证搜索、预览、收藏、重复导入和删除确认。覆盖 PNG、JPEG、WebP 及其他图片转 PNG。离线重启后复制回外部 App，核对文本、图像内容及方向。确认没有自动写入或自动导入。

## 验证记录 · 2026-12-17

| 范围 | 结果 |
| --- | --- |
| Windows x64，Swift 6.4.4 | 8 项 Swift Testing 测试通过，包含 15 个共享事件向量、UTF-8 身份、离线重开、原始图片字节、损坏正文、冲突回滚与 257 个生命周期拆分 |
| .NET 8.0.427 | Clipboard.Lan.Tests 227 项通过。Swift 验证 .NET 生成的承诺、揭示、六位码、请求证明字节及文本事件。向量可通过 `dotnet run --project tests/Clipboard.Lan.Tests -- --ios-vector apps/ios/Fixtures/dotnet.json` 重新生成，随机身份会改变 |
| 工程静态检查 | plutil 校验 project.pbxproj，swiftc 解析 SwiftUI 源码。未使用 Apple SDK 做类型检查 |
| [首次 Actions 构建](https://github.com/cyone123/clipboard/actions/runs/50080536094) | Xcode 27.1 真机目标构建通过，macOS 上 9 项测试通过，含 ImageIO。该次产物最低版本为 iOS 27.0 |
| 待执行 | iOS 18 和 iOS 27 真机与 Windows 联机核码和签名、文件提供方及剪贴板交互。验收时记录 Xcode 版本、iPhone 型号和系统版本 |
