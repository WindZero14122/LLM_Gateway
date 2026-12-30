# 文档索引（Documentation Index）

本目录包含 LLM Gateway 的核心架构基线、工程运维手册、功能规范以及历史调研归档。建议按以下分类查阅：

## 核心架构与工程规范

| 文档 | 说明 |
| --- | --- |
| [project-architecture.md](project-architecture.md) | **项目架构与行为基线**：宿主构建、协议边界、竞争池语义、回放与缓存、数据与安全分区、WinUI 状态约束 |
| [build-and-release.md](build-and-release.md) | **构建、版本与发布手册**：.NET 10 工具链、测试命令、版本源、Inno Setup 安装器与 GitHub Release 流程 |
| [storage-layout.md](storage-layout.md) | **本地存储布局**：数据目录解析优先级、环境变量覆盖、离线迁移脚本与有界日志策略 |
| [diagnostics.md](diagnostics.md) | **诊断系统说明**：诊断模式边界、脱敏策略与日志保留规则 |
| [model-architecture.md](model-architecture.md) | **模型架构**：Direct 模型、竞争池、ExposedModel 与目录别名设计 |
| [model-testing-mechanism.md](model-testing-mechanism.md) | **模型测试机制**：连接、流式、Reasoning、工具调用及多模态测试逻辑 |
| [上游供应商管理机制.md](上游供应商管理机制.md) | **上游供应商管理**：供应商类型、并发/超时限制与配置持久化 |
| [独立OAuth上游实现方案.md](独立OAuth上游实现方案.md) | **OAuth 上游实现方案**：PKCE / Device Code 流程、账号隔离与额度估算 |

## 功能专题与接入指南

| 文档 | 说明 |
| --- | --- |
| [project-context-spec.md](project-context-spec.md) | **跨 Harness 项目记忆（Project Context）规范**：数据模型、MCP 工具、CLI 与各客户端接入模板 |
| [gemini-capabilities.md](ai/gemini-capabilities.md) | **Gemini 能力调查与 MCP 接入边界**：通用本地 stdio 开发工具、Gemini 应用连接限制及 DeepSeek-Harness 对齐清单 |
| [acp-api-0720.md](acp-api-0720.md) | **ACP 接入说明**：Antigravity ACP 纯文本配置、CLI 自动发现与工具边界 |
| [codex-computer-use.md](codex-computer-use.md) | **Codex Computer Use 说明**：协议支持与参数透传细节 |
| [race-pool-upgrade-20261002.md](race-pool-upgrade-20261002.md) | **竞争池升级说明**：竞争组与保底组调度规则 |
| [video-analysis.md](video-analysis.md) · [video-test.md](video-test.md) | **视频分析与测试说明**：视频分析配置与测试资产 |
| [model-pricing-2026.md](model-pricing-2026.md) | **模型计费参考**：内置模型定价与汇率口径说明 |

## 历史记录与内部调研归档

以下目录主要用于保留研发过程中的调研笔记、阶段交接与历史问题复盘，**不代表面向终端用户的实时使用指南**：

- `docs/research/`：各上游供应商、协议细节（Responses、Anthropic Messages、OAuth 等）的阶段性调研与兼容分析。
- `docs/history/`：特定版本的性能调优记录、缺陷复盘与规则变更历史。
- `docs/ai/`：面向 AI Coding Agent 的阶段性执行计划与交接记录（Handoffs）。
- 根目录 [`AGENTS.md`](../AGENTS.md)：长期工程规范、测试门禁与 Git 协作约定。
- 根目录 [`CHANGELOG.md`](../CHANGELOG.md)：按版本记录的行为变更、构建验证与安装器校验信息。
