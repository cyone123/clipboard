# Android 本地 MVP：构建与使用

开发范围与状态见 [开发计划](android-p3-development-plan.md) 和 [逐阶段记录](android-p3-progress.md)。当前为本地开发测试包，不含跨设备同步或 Shizuku 增强。

## 构建

在仓库根目录运行：

```powershell
./scripts/Build-Android.ps1 -Verify
```

脚本复用 `ANDROID_HOME`、`GRADLE_USER_HOME`、`JAVA_HOME`；本机默认路径分别为 `D:\Java\Android\Sdk`、`D:\Java\Android\Gradle`、`D:\Java\Zulu`。若在其他电脑构建，先设置这三个环境变量。需要 Android SDK 36、兼容的 JDK（17 或已验证的 21）以及首次下载依赖的网络。

固定输出目录：`artifacts/Clip-Android/`，包含 `Clip-debug.apk`、SHA-256 文件和版本元数据。测试包使用 Android 调试签名，不作为正式发布签名。

也可独立运行：

```powershell
./apps/android/gradlew.bat -p apps/android :app:assembleDebug
./apps/android/gradlew.bat -p apps/android :app:testDebugUnitTest :app:lintDebug
```

测试在宿主 JVM 运行，使用隔离数据库/文件，不访问用户手机剪贴板。无需启动模拟器或连接真机。修改依赖后维护锁文件：`./scripts/Build-Android.ps1 -Verify -RefreshLocks`。

## 后续设备安装

本轮按用户要求暂不进行模拟器或真机视觉验证。以下仅为后续验收命令，尚未执行：

```powershell
& "$env:ANDROID_HOME/platform-tools/adb.exe" install -r artifacts/Clip-Android/Clip-debug.apk
& "$env:ANDROID_HOME/platform-tools/adb.exe" shell am start -n com.clipboard.clip/.MainActivity
```

最低 Android 10（API 29）；覆盖安装需保留相同签名。卸载会删除应用私有历史和设置，不能用卸载重装代替迁移验证。

## 普通模式边界

应用只有在窗口获得焦点时才尝试读取当前系统剪贴板，不保证后台记录其他 App 的复制。快捷设置「保存到 Clip」会先打开应用；系统分享入口可接收用户显式发送的内容。历史恢复和队列下一项只写入系统剪贴板，用户自行在目标应用粘贴。

图片通过受控 `content://` URI 提供，接收应用是否支持图片粘贴取决于对方能力；可改用系统分享。历史图片保存在应用私有目录，不依赖来源 URI 长期有效。

## 数据与诊断

历史页可搜索并按文本/图片/收藏筛选，轻点卡片复制，预览入口可查看完整内容或分享。长按进入多选，支持收藏和删除；删除及清空均需确认。设置支持暂停前台自动捕获、主题配色与保留策略；暂停时仍允许主动保存和分享导入。

默认保留 5,000 条非收藏历史、图片总量 1 GiB、单图 25 MiB；文本上限 1 MiB，图片像素上限 1600 万。收藏免于普通淘汰。主动删除后可重新保存为新生命周期，自动容量淘汰只针对本机。

数据库位于应用私有 `databases/clip.db`，原件位于 `files/blobs/`；诊断仅包含固定事件码和时间，不记录正文或 URI。数据默认排除系统备份/设备迁移。

系统“清除应用数据”与卸载会删除全部本地内容。开发测试使用独立数据；不要把日常资料作为唯一副本导入测试包。
