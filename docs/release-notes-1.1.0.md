# LLM Gateway 1.1.0

合并 0.97.6 基线的前后端审查修复与后续视频处理更新。Windows 安装器仍为自包含 Inno Setup EXE，提供原生 x64 和 ARM64。

## 主要修复

- 原生 Chat、Responses 与 Anthropic Messages 在流式响应意外中断时正确处理连接和用量，避免把未完成响应记成成功；保留实际收到的用量。竞速请求也保留已产生的候选用量和凭据归属。
- Chat、Responses、Messages 和竞速路径共用供应商并发限制。OAuth 刷新绑定发起请求时的账户和凭据，重新登录不会被旧的刷新结果覆盖。
- WebDAV 导入失败会清理临时附件，并在文件写入回滚时恢复已替换的旧附件。
- Windows 安装器先请求应用正常退出；遇到未保存的供应商草稿时中止安装，不强制退出。启动故障、托盘恢复、WorkBuddy 登录、侧栏生命周期、导航排序、端口输入和主题显示均有修正。

## 模型管理

- 编辑、测试模型等工作对话框随窗口大小调整，水平和垂直方向居中。
- 单模型测试在同一弹窗选择基础或详细测试和本次使用的 API Key；多 Key 默认选主 Key，运行时保留本轮选择。进度与结果仍在同一个弹窗。

## 视频处理

- [本地剪辑工作区](local-media-workspace.md)和[剪辑 MCP](local-media-mcp.md)支持导入素材、编辑时间线、预览和导出；本地渲染需 FFmpeg。
- 阿里云百炼 Token Plan 支持[转写](bailian-token-plan-transcription.md)、[配音](bailian-token-plan-speech.md)、[文生图](bailian-token-plan-image.md)和[异步文生视频](bailian-token-plan-video.md)。普通百炼独立配置，不自动回退到按量计费。

## 安装与验证

- 从 0.97.6 升级前建议先退出旧版并备份“关于”页显示的数据目录。现有 EXE 安装可在原位置覆盖；不要同时运行两个使用相同数据目录的实例。
- Windows 检查覆盖全量测试和真实 WinUI 冒烟，包含对话框居中、缩放和脱敏密钥选择；安装器检查覆盖 x64 和原生 ARM64 清洁安装、启动和空闲关闭，以及 x64 从 0.97.6 原地升级、保留已有 SQLite 设置和未保存供应商草稿阻止安装。实际结果以对应提交的 Actions 为准。
- 没有使用真实 OAuth 凭据或付费上游做端到端验证；未覆盖物理 ARM64 设备或所有显示器组合。源码版本不代表已发布的 GitHub Release。
