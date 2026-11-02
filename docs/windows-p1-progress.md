# Windows P1 开发记录

按用户指示，每阶段仅进行构建及必要逻辑自检；完整验收、视觉验收和性能验收由用户统一执行。计划中的完整测试矩阵不作为本轮逐阶段提交的前置条件，不将未执行项记为通过。

## P1.1 工程与平台骨架

- 初始化 Git；固定 .NET SDK 8.0.427、Windows App SDK 1.8.260921001 与 SQLite 8.0.33。
- 建立 WinUI 3 非打包、自包含 x64 工程；单实例、托盘、浮窗、热键、焦点目标记录、剪贴板消息监听已落地。
- 后续阶段完善文本与图片的实际读写，并在最终测试包统一手工验收平台兼容性。
- 分发模型参考 [Microsoft 官方说明](https://learn.microsoft.com/en-us/windows/apps/package-and-deploy/self-contained-deploy/deploy-self-contained-apps)。
