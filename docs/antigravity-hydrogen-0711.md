# 0.71.1 Antigravity Hydrogen 目录修复

## 原因与修复

2026-11-13，官方 Antigravity CLI 1.5.4 的 `agy models` 返回 Hydrogen 的 low、medium、high、xhigh 四档。其本地日志确认目录请求使用 `https://daily-cloudcode-pa.googleapis.com/v1internal:fetchAvailableModels`。

使用网关当前账号、相同项目和 `antigravity/hub/2.31.2 windows/x64` 对照：旧 `cloudcode-pa` 端点 HTTP 200 返回 26 个模型且没有 Hydrogen；CLI 使用的 `daily-cloudcode-pa` 端点 HTTP 200 返回 31 个模型，包含 Hydrogen 四档。因此默认 ModelCatalogEndpoint 改为 CLI 的实际端点；继续尊重调用方显式配置的端点，不增加预置目录、自动跨主机重试或模型别名。

动态目录版本、推理客户端标识和推理协议保持原有行为。官方更新清单本次仍返回 2.31.2，仅替换 CLI User-Agent 不能让旧端点下发 Hydrogen。

## 验证

- Antigravity 定向测试 189/189，通过；全量 Release 测试 2614/2614，通过，0 失败、0 跳过。测试编译保留既有三项 CS8602。
- 完整解决方案 Release 构建成功，0 错误，仅既有 WMC1506；版本门禁通过 0.71.1 / 0.71.1.0。
- 使用新构建的 AntigravityOAuthClient.DiscoverModelsAsync 真实调用官方目录，在启用和关闭动态版本获取两种路径中均返回 31 个模型。Hydrogen 四档的 ID、显示名、Reasoning/Vision/Video 能力和 Low/Medium/High/XHigh 思考强度均正确解析。
- 新增四档回归同时验证默认目录主机、Bearer 请求头、已存项目和目录携带的 1048576 上下文上限、262144 输出上限。
- 真实验证的凭据仅保留在内存及临时子进程环境中，未保存原始目录实验数据或凭据；用户数据库和配置没有修改。

本次验收范围为模型发现，尚未安装新版本、操作桌面模型选择器或执行 Hydrogen 真实推理。

## 安装器

x64 和 ARM64 自包含安装器均通过打包脚本的版本、运行时、XBF/PRI、资源及 PE 架构门禁，FileVersion 均为 0.71.1.0；仅构建，未运行或安装。

- `LLMGateway-Setup-0.71.1-x64.exe`：67,328,111 字节。
- `LLMGateway-Setup-0.71.1-arm64.exe`：62,451,647 字节。

仅这两份安装器已上传 OpenList `/天翼家庭盘/WindowsSoftware/LLM Gateway`，远端文件名和大小已复核，未上传校验清单。
