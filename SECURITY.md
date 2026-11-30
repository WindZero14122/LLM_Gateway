# 安全政策（Security Policy）

## 安全设计边界

LLM Gateway 默认面向本机单用户桌面环境运行，核心安全边界如下：

- **默认回环监听**：网关默认绑定 `http://127.0.0.1:8317`；`/admin/*` 管理接口与管理端操作额外限制为仅接受回环地址与合法 Local API Key。
- **凭据加密存储**：供应商 API Key、OAuth Refresh Token、`client_secret` 及敏感配置使用 Windows DPAPI（CurrentUser）加密持久化，不以明文落盘。
- **访问密钥隔离**：
  - Local API Key（`sk-local-`）使用 SHA-256 哈希鉴权。
  - Project Context 专用凭据（`sk-project-`）通过 `ProjectContextMcpAccessFilter` 限制仅可访问项目上下文工具，无法发现或调用宿主私有工具（如识图、联网搜索、灵感库）。
- **路径与日志边界**：工作区文件读取通过 `ProjectPathPolicy` 校验根目录边界并拒绝重解析点（符号链接/联接点）；默认不记录请求/响应正文。

## 报告安全漏洞

如果你发现了安全漏洞（例如凭据泄露、路径穿越、鉴权绕过或本地提权风险），**请不要直接提交公开 Issue**。

请通过以下方式私下联系项目维护者：
- 使用 GitHub 仓库的 **Security Advisories（私密漏洞报告）** 功能提交报告；或
- 在 GitHub 上联系仓库维护者说明概要，以便在安全通道中提供复现详情。

提交时请尽量附带：
- 影响版本与复现步骤；
- 问题涉及的模块或接口路径；
- 脱敏后的最小复现载荷（请勿附带任何真实密钥或个人数据）。
