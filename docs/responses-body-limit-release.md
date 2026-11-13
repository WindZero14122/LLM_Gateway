# 0.70.12 安装器交付记录

日期：2026-11-13。实现提交：`5bad130b62ceac7234c334f9a2386ca255d3afcd`。

- 分支：`codex/request-too-large-recovery-07011`。
- x64：`artifacts/LLMGateway-Setup-0.70.12-x64.exe`，67,282,948 字节。
- ARM64：`artifacts/LLMGateway-Setup-0.70.12-arm64.exe`，62,400,353 字节。
- 两份安装器 FileVersion 均为 `0.70.12.0`；既有 Build-Installer.ps1 的自包含运行时、XBF/PRI、版本、入口和原生 DLL 架构门禁全部通过。
- 两份安装器均已复制到主工作区 `E:\07Code\LLM gateway\artifacts`，复制内容校验一致。既有历史产物归属未全面核清，保留未删除。
- OpenList 目标 `/天翼家庭盘/WindowsSoftware/LLM Gateway`：目录查询与两份安装器上传均返回工具错误，远端文件名和大小未确认；保留本地产物。未上传哈希或校验清单。
- 仅构建，未执行安装器，未替换运行中的网关；真实 Codex 长会话首次超限后的压缩和重试仍待现场验收。

此前实现验证：全量 Release 测试 2547/2547、完整解决方案 Release 构建及版本门禁通过。安装器构建复用同一实现提交，未修改生产代码。
