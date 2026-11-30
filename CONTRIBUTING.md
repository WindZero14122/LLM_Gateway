# 贡献指南（Contributing to LLM Gateway）

感谢关注 **LLM Gateway**！在提交 Issue 或 Pull Request 前，请先阅读本指南与项目架构基线，这能帮助你的改动更快合入。

## 提交 Issue

- **Bug 反馈**：请使用 Issue 模板提供可复现步骤、期望行为、实际表现、源码/安装包版本以及操作系统架构（x64 / ARM64）。
- **功能建议**：建议先描述使用场景与预期交互，再讨论实现细节；注意项目遵循 **Explicit over Automatic** 原则（不引入隐式故障转移或自动轮询）。
- **严禁贴出敏感信息**：请勿在 Issue 中粘贴真实 API Key、OAuth Token、Cookie、`gateway.db`、本机 `auth.json` 或未脱敏的请求/响应正文。

## 开发环境准备

- **系统**：Windows 10 / 11（x64 或 ARM64）
- **SDK**：.NET SDK `10.0.302`（见根目录 [`global.json`](global.json)）
- **推荐阅读**：
  1. [项目架构与行为基线](docs/project-architecture.md)
  2. [构建、版本与发布手册](docs/build-and-release.md)
  3. [仓库工程规范](AGENTS.md)

## 开发与提交流程

1. **Fork 并切出独立分支**：不要直接在 `main` 分支上开发或提交，请基于最新 `main` 创建语义化分支（例如 `feat/your-feature` 或 `fix/issue-name`）。
2. **保持最小且完整的改动**：
   - 遵循项目现有分层（`Core` / `Infrastructure` / `Providers` / `Server` / `App`）。
   - 数据库变更必须通过 EF Core Migrations 演进，禁止在生产代码中回退 `EnsureCreated`。
   - 涉及凭据、路径或协议回放边界时，需严格保持隔离与 fail-closed 行为。
   - **纯文档调整不修改版本号**；涉及产品代码变更时请参照 [`docs/build-and-release.md`](docs/build-and-release.md) 处理版本与验证。
3. **本地构建与测试**：

```powershell
$env:MSBUILDDISABLENODEREUSE = '1'
$env:DOTNET_CLI_USE_MSBUILD_SERVER = '0'

dotnet restore LLMGateway.slnx -p:EnableMsixTooling=false
dotnet build LLMGateway.slnx -c Release -p:EnableMsixTooling=false --no-restore --no-incremental -m:1 -nodeReuse:false
dotnet test tests/LLMGateway.Tests -c Release --no-build --no-restore -m:1
pwsh -File eng/Validate-Project.ps1
```

4. **提交前自检**：
   - 确认工作区与暂存区不包含 `.env`、`*.db`、`artifacts/`、`Release/`、`publish/` 或临时调试文件。
   - 在 PR 描述中如实说明改动范围、已执行的测试/构建层级以及未覆盖或未真实验收的项目。
