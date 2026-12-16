# Clip Windows 原型 · 第一阶段

独立的 Windows x64 Rust 应用，使用 GPUI Kit 1.0.0、Win32 和内置 SQLite。沿用正式版的 Clip 图标，默认窗口为 480 × 680 逻辑像素。原型不采集系统剪贴板，不读取正式版数据库，不连接 LAN 或 WebDAV。

## 启动

在本目录打开 PowerShell。构建需要 rustup、Visual Studio C++ x64 工具和 Windows SDK。首次使用可单独安装指定版本的工具链，不需要更改系统默认版本。

```powershell
rustup toolchain install 1.100.1 --profile minimal
.\build.cmd
.\target\debug\clip-poc.exe
```

构建脚本会初始化 MSVC x64 环境。也可以在已初始化的 x64 Native Tools 命令行下执行。依赖版本由 Cargo.lock 锁定。

## 操作

- 首次启动在 `%LOCALAPPDATA%\ClipRustPoc\sample.sqlite3` 创建 5000 条示例记录。搜索正文或来源应用，可以叠加收藏和图片筛选。滚轮滚动时，虚拟列表按可见范围从 SQLite 读取记录。
- 1250 条图片记录共用三张程序生成的 PNG 样图。点击卡片查看预览，点击星标切换收藏。收藏、深色模式和窗口释放偏好保存在原型数据库。
- 单击托盘图标或按 **Ctrl + Alt + B** 切换显示。快捷键注册失败时底部会提示，可改用托盘。
- 关闭按钮默认隐藏窗口，保留搜索和滚动位置。在设置中开启「隐藏时释放窗口」后，隐藏会销毁主窗口，下次唤出时重新创建。托盘右键菜单也可单次释放窗口。后台 Win32 消息窗口始终保留。
- 通过设置页或托盘菜单「退出原型」结束进程。

## 功能自检

先退出已运行的原型，确保 Ctrl + Alt + B 可注册，再运行 `.\build.cmd verify`。该命令执行 SQLite 单元测试和 `--smoke-test`，后者使用内存数据库，会短暂显示窗口并自动退出。

自检创建真实托盘图标并注册快捷键，向本进程发送 Win32 快捷键与托盘点击消息，检查隐藏、原窗口复用、销毁和新窗口创建。结果写入 `target\smoke.log`。自检不模拟物理按键，也不操作系统托盘菜单。

本阶段使用开发构建，仅验证功能。尚未执行第二阶段内存、延迟或与 WinUI 3 的对照测量。
