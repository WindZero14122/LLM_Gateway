# LLM Gateway 1.0.0

合并 0.97.6 基线的前后端审查修复与后续视频处理更新。Windows 安装器仍为自包含 Inno Setup EXE，提供原生 x64 和 ARM64。

## 主要修复

- 原生 Chat、Responses 与 Anthropic Messages 在流式响应意外中断时正确处理连接和用量，避免把未完成响应记成成功；保留实际收到的用量。竞速请求也保留已产生的候选用量和凭据归属。
- Chat、Responses、Messages 和竞速路径共用供应商并发限制。OAuth 刷新绑定发起请求时的账户和凭据，重新登录不会被旧的刷新结果覆盖。
- WebDAV 导入失败会清理临时附件，并在文件写入回滚时恢复已替换的旧附件。
- Windows 安装器先请求应用正常退出；遇到未保存的供应商草稿时中止安装，不强制退出。启动故障、托盘恢复、WorkBuddy 登录、侧栏生命周期、导航排序、端口输入和主题显示均有修正。

## 视频处理

- [本地剪辑工作区](local-media-workspace.md)和[剪辑 MCP](local-media-mcp.md)支持导入素材、编辑时间线、预览和导出；本地渲染需 FFmpeg。
- 阿里云百炼 Token Plan 支持[转写](bailian-token-plan-transcription.md)、[配音](bailian-token-plan-speech.md)、[文生图](bailian-token-plan-image.md)和[异步文生视频](bailian-token-plan-video.md)。普通百炼独立配置，不自动回退到按量计费。

## 安装与验证

- 从 0.97.6 升级前建议先退出旧版并备份“关于”页显示的数据目录。现有 EXE 安装可在原位置覆盖；不要同时运行两个使用相同数据目录的实例。
- 发布检查覆盖全量 Windows 测试；x64 和原生 ARM64 均在 Windows 虚拟机实际完成安装、启动和空闲关闭。x64 还覆盖从 0.97.6 升级、打开旧版创建的 SQLite 并保留设置，以及实际 WinUI 草稿阻止安装。
- 没有使用真实 OAuth 凭据或付费上游做端到端验证；未覆盖物理 ARM64 设备或所有显示器组合。可用 `SHA256SUMS.txt` 校验两个 EXE。
