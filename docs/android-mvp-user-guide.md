# Android 本地 MVP：构建与使用

开发范围与状态见 [开发计划](android-p3-development-plan.md) 和 [逐阶段记录](android-p3-progress.md)。当前为本地开发测试包，不含跨设备同步；已接入可选 Shizuku 增强，见 [实施计划](android-shizuku-development-plan.md)、[开发记录](android-shizuku-progress.md) 与 [真机验收表](android-shizuku-acceptance.md)。

当前版本：`0.3.6-shizuku`（P3.1～P3.5、增强 S1～S5 实现及宿主机验证；真机、视觉和厂商后台验收待用户执行，AT-11/12 未关闭）。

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

## 队列

从历史条目的“更多 → 加入队列”，或长按多选后使用顶部队列按钮加入。同一内容可以手动加入多次。队列页可长按右侧把手拖动，也可在条目菜单中上移、下移或移除；只允许调整未消费部分。

“开始收集”会把之后成功读取/显式导入的内容自动加入队列，并按全队列去重。普通模式不能保证后台收集；设置中可选择非空队列重新收集时追加、新建或询问。暂停捕获会结束收集，但仍允许主动保存到历史。

“复制下一项”结束收集并等待前序捕获完成，将当前项放入系统剪贴板后推进游标。请自行在目标应用粘贴。回退只改变队列游标，不删除已经粘贴的内容；普通复制/粘贴不推进队列。失败保留进度可重试，极端情况下系统已复制但进度尚未提交，需用户确认是否重复。

重启保留队列和游标，不会自动复制。删除历史后队列保留独立快照；完成后仍可回退，确认清空队列或新建才释放快照。清空历史与清空队列分别执行。

## 数据与诊断

历史页可搜索并按文本/图片/收藏筛选，轻点卡片复制，预览入口可查看完整内容或分享。长按进入多选，支持收藏和删除；删除及清空均需确认。设置支持暂停前台自动捕获、主题配色与保留策略；暂停时仍允许主动保存和分享导入。

默认保留 5,000 条非收藏历史、图片总量 1 GiB、单图 25 MiB；文本上限 1 MiB，图片像素上限 1600 万。收藏免于普通淘汰。主动删除后可重新保存为新生命周期，自动容量淘汰只针对本机。

数据库位于应用私有 `databases/clip.db`，原件位于 `files/blobs/`；诊断仅包含固定事件码和时间，不记录正文或 URI。数据默认排除系统备份/设备迁移。

系统“清除应用数据”与卸载会删除全部本地内容。开发测试使用独立数据；不要把日常资料作为唯一副本导入测试包。


## 可选 Shizuku 增强

首轮目标为 ColorOS 16、ADB 启动的官方 Shizuku，UID 2000，不要求 Root。不支持 Root/Sui 身份作为本轮增强目标。使用“设置 → Shizuku 增强”安装/启动/授权；仅主动开启时请求权限。Android 13+ 需要允许通知，并保留“后台剪贴板监听”和“增强模式状态”两个通道。

启用后通过系统事件尝试后台文本捕获，前台服务通知提供暂停、关闭、设置。增强就绪仅表示监听已注册，实际兼容以真机验收为准。文本仍执行 1 MiB UTF-8、敏感/自身复制过滤与队列去重；快速复制可能因系统覆盖或有界积压遗漏。默认关闭，不自动请求授权。

记住开启意愿；重新打开应用后可恢复已授权连接，不做开机自启。设备重启后通常需重新启动 ADB Shizuku。连接、重连和恢复以当前剪贴板建立基线，不补采旧内容。暂停会停止后台读取及队列自动收集，恢复后若需收集请再次开始。

断线或撤销授权降级为普通模式，每个运行中的失效周期提醒一次；短暂连接失败最多按 1/3/10 秒重试。未知接口或拒权不循环重试。关闭通知后可能无法再发失效通知，请回到应用查看状态。强行停止/系统杀进程无法保证即时提醒，下次打开显示中断并恢复。

后台图片仅使用 Clip 自身已经获得的 URI 读取权限；Shizuku 的 shell 权限不会自动授予普通应用图片权限。失败在增强页“最近状态”和同一运行通知显示，请使用系统分享导入。不保存远程 URL、不搭建特权图片代理、不自动粘贴、不上传内容。Root、工作资料、多用户与虚拟设备场景不作为本轮支持承诺。

撤权兼容性说明：官方 Shizuku 管理器可能直接强停客户端；此时无法即时通知，下次打开显示中断/待授权。应用仍存活的失效路径验证一次通知。参见 [官方实现](https://github.com/RikkaApps/Shizuku/blob/master/server/src/main/java/rikka/shizuku/server/ShizukuService.java)。
