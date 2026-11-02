# Windows P1 开发记录

按用户指示，每阶段仅进行构建及必要逻辑自检；完整验收、视觉验收和性能验收由用户统一执行。计划中的完整测试矩阵不作为本轮逐阶段提交的前置条件，不将未执行项记为通过。

## P1.1 工程与平台骨架

- 初始化 Git；固定 .NET SDK 8.0.427、Windows App SDK 1.8.260921001 与 SQLite 8.0.33。
- 建立 WinUI 3 非打包、自包含 x64 工程；单实例、托盘、浮窗、热键、焦点目标记录、剪贴板消息监听已落地。
- 后续阶段完善文本与图片的实际读写，并在最终测试包统一手工验收平台兼容性。
- 分发模型参考 [Microsoft 官方说明](https://learn.microsoft.com/en-us/windows/apps/package-and-deploy/self-contained-deploy/deploy-self-contained-apps)。
- 自检：`dotnet build` 通过，0 警告、0 错误。

## P1.2 文本捕获与持久化

- 精确 UTF-8 哈希去重、最近时间/次数更新、SQLite WAL/事务、版本入口和捕获记录已实现。
- 自身写回通过私有剪贴板格式、序列号及短时标记识别；外部新序列不会被相同内容误抑制。
- 有限异步读取重试、暂停捕获、脱敏诊断日志、后台串行入库已接入最小列表。
- 自检：构建 0 警告/错误；轻量数据自检 4 项通过（重复、文本身份、重开数据库、搜索）。

## P1.3 Fluent 浮窗与文本粘贴

- 原生 Fluent 主题资源、圆角卡片、紧凑布局、自定义标题区、Acrylic、搜索/类型筛选、空状态与错误提示。
- 搜索异步防抖；键盘上下/Enter/Esc；文本预览与仅复制；保存位置/尺寸并按显示器工作区约束。
- 专用热键可配置并持久化；记住原目标、恢复焦点、等待修饰键释放后请求粘贴，失败保留剪贴板并提示。
- 自检：WinUI XAML/C# 构建通过；桌面输入行为留给最终用户验收，未做视觉验收。

## P1.4 图片持久化与剪贴板恢复

- 原编码 PNG/JPEG/系统可解码静态 WebP 优先保留；DIB/DIBV5/Bitmap 转无损 PNG；使用系统 WinRT Imaging（WIC 路径），不引入跨平台图像库。
- 原件、派生缩略图、按需兼容 PNG 分目录；临时文件校验/原子移动后提交数据库；启动清理孤儿文件。
- 限制 25 MiB 编码大小、4,000 万解码像素；处理方向、色彩管理、32 位透明通道和 legacy DIB 的保留通道。
- 图片缩略图/预览/写回 PNG+DIBV5 已接入。非 24/32 位、压缩型 DIB 当前安全拒绝，属于已知兼容性限制。
- 自检：轻量自检 9 项通过，包括 DIBV5 像素/Alpha 回环、PNG 原件哈希、缩略图、安全拒绝；构建通过。完整图片应用矩阵未执行。

## P1.5 收藏、容量与隐私

- 收藏分段、Ctrl/Shift 多选、批量收藏/删除、清空确认；主动删除保留无正文 tombstone，再复制使用新实例。
- 自动淘汰为本机 `evicted` 状态，收藏免淘汰；按条数与图片预算限制；可查看总量和收藏图片占用。
- 独立 Fluent 设置窗口：主题、背景效果、快捷键、暂停、容量、进程名/完整路径排除、数据目录、脱敏诊断导出。
- 设置保存及删除/回收与捕获串行执行；热键冲突保留原绑定；来源识别失败时按排除规则保守跳过。
- 自检：构建 0 警告/错误；累计 17 项轻量自检通过，覆盖收藏保留、淘汰恢复、删除生命周期、隐私匹配和设置持久化。

## P1.6 集成与测试包

- 补齐历史分页（每页 100 条）、图片计数、Ctrl/Shift 多选键盘语义、Delete 删除入口、窗口最小尺寸/DPI、托盘图标/暂停状态和 Explorer 重启后的托盘恢复。
- 退出等待已接受的保存任务；来源应用在持有剪贴板锁时确定，避免重试期间套用旧来源规则；兼容 PNG 缓存增加校验。
- 通过启动自检发现并修复未打包环境下的高对比度事件异常，改为 Windows 设置消息刷新；发现并修复发布目录缺失 PRI/XBF 的问题。
- 提供 `scripts/Publish-Windows.ps1`、自绘应用/托盘图标、README 和用户说明。默认输出 `artifacts/Clip-Windows-x64`，包含 .NET/Windows App SDK 自包含运行文件。
- 自检：Debug/Release 构建通过，0 警告/错误；19 项轻量逻辑检查通过；最终发布目录的无界面启动检查通过（主浮窗、设置 XAML、主题资源、原生监听、SQLite）。未读取/修改用户剪贴板，未执行视觉验收。

## 交付核对

| P1 范围 | 实现位置 | 本轮证据 |
| --- | --- | --- |
| 单实例、托盘、窗口生命周期、热键、目标焦点 | `App.xaml.cs`、`Platform/Native.cs`、`MainWindow.xaml.cs` | 编译及原生监听启动检查 |
| 文本去重、次数、回写来源抑制、读取重试 | `Platform/ClipboardAccess.cs`、`Application/HistoryService.cs`、`Storage/HistoryRepository.cs` | 重复/文本身份自检；抑制和重试实现核对 |
| SQLite WAL、事务、版本、删除生命周期 | `Storage/HistoryRepository.cs` | 重开数据库、删除后重建、淘汰恢复自检 |
| Fluent 浮窗、搜索/过滤/分页、键盘、预览、复制/请求粘贴 | `MainWindow.xaml` / `.xaml.cs`、`UI/HistoryRow.cs` | XAML 初始化、搜索/分页自检；交互待用户统一验收 |
| 原图、DIB/PNG 转换、缩略图、Blob、安全上限 | `Storage/ImageStore.cs`、`Platform/DibCodec.cs` | BGRA/Alpha、原件哈希、缩略图、损坏/像素上限、孤儿回收自检 |
| 收藏、多选删除、清空、容量 | `Storage/HistoryRepository.cs`、`MainWindow.xaml.cs`、`UI/SettingsWindow.xaml.cs` | 收藏免淘汰、容量、清空、生命周期自检 |
| 暂停、进程/路径排除、日志、空间不足处理 | `Domain/AppSettings.cs`、`Application/HistoryService.cs`、`UI/SettingsWindow.xaml.cs` | 规则/持久化自检；其余故障路径实现核对 |
| 设置、主题、高对比度、DPI、诊断导出 | `UI/SettingsWindow.xaml` / `.xaml.cs`、`MainWindow.xaml.cs`、`Platform/Native.cs` | 设置/主题资源启动检查；系统交互待用户统一验收 |
| 分发、说明、已知限制 | `scripts/Publish-Windows.ps1`、`docs/windows-mvp-user-guide.md` | 自包含发布目录启动检查 |

性能状态：没有进行 30 分钟常驻采样、100 次唤出/搜索、100 张图片滑动或跨应用完整矩阵，因此尚无可宣称达标的 P95/内存/CPU 报告。干净机器分发、图片目标应用兼容性、强杀恢复、多显示器和无障碍仍待统一验收。本轮完成的是 P1 实现和阶段自检，不替代用户验收或 P6 发布。
