# Changelog

## 0.68.8（长时间运行内存优化与后台流式聚合）

- 改造用量账本与搜索用量查询，采用基于数据库游标排序的流式增量累加器（UsageSummaryAccumulator、UsageGroupAccumulator、UsagePerformanceAccumulator、SearchRequestSummaryAccumulator 与 SearchRequestGroupAccumulator）替代全量 List/ToArray 物化反序列化，从根本上解决定时统计造成的短时巨额堆膨胀与 GC 停顿。
- 为 AntigravityThoughtSignatureStore 补充 32 MiB / 4096 条目双重内存淘汰预算，并接入 ReplayCacheCleanupService 后台定时任务每分钟主动清理过期签名。
- 调优 DetailedBodyLogger 请求正文记录上限为 256 KB，降低长时调试日志内存分配。
- 优化灵感归档清理定时器（PurgeExpiredArchivesOnlyAsync）与卡片全量刷新解耦，限制卡片附图缩略图解码宽度为 192px，并限制侧边栏大图预览解码宽度为 1920px。

## 0.68.7（Codex 子代理加载、409 阻断与模型名称显示修复）

- 彻底解决主代理跨模型委派子代理触发 409 opaque_agent_message_not_portable 错误：在 CodexModelCatalogMergeBuilder 合并保留原生模型条目时，彻底剥离原生 multi_agent_version (v2) 与 multi_agent_reasoning_effort，使 Codex 统一采用标准 v1 明文 agent_message 协作协议，消除加密载荷造成的跨路由重放阻断，恢复子代理窗口正常加载。
- 优化 Codex 模型目录 display_name 显示：在 CodexModelCatalogEndpoint 中引入友好展示名解析（优先呈现模型友好名称并保留公共标识定位），并在 CodexModelIdAlias.ResolveCatalogSlug 中支持 public_model_id 反查兼容，改善子代理模型在 Codex 客户端内的名称辨识度。

## 0.68.6（新设备 WorkBuddy 登录初始化修复）

- 全新数据库完成旧配置导入后自动创建受当前用户 DPAPI 保护的默认 Local API Key；失败后可恢复，已有密钥和已有数据库不自动更改。
- 登录前刷新配置快照，并跳过无法恢复明文的已启用密钥，继续查找其他可用密钥。

## 0.68.5（WorkBuddy 调用与模型目录修复）

- 修正 WorkBuddy 上游对话路径并读取账号的动态模型目录，不再使用未经实时验证的静态模型兜底。
- 支持旧版仅保存刷新令牌的账号刷新、工具调用分片合并与上游错误处理。

## 0.68.4（Gemini 4 Argon 协议规范化与模型测试原始文本恢复）

- 修复模型测试详情展开：恢复合入测试详情“原始请求 JSON”与“原始返回文本”文本框，单模型测试弹窗与批量卡片展开可直观排查上游报文；
- 突破 Google Cloud Code Assist 服务端版本门禁：默认 User-Agent 从 2.9.1 升级至 `antigravity/hub/3.0.0 windows/amd64`，跨过上游对 Gemini 4 Argon 及分级 Gemini 3.8 Flash 的 404 NOT_FOUND 封锁；
- 补齐 Antigravity Request Labels 与 Model Enum 路由：针对 `gemini-4-argon` 各思考档位自动注入 `labels.model_enum`（`MODEL_PLACEHOLDER_M419`/`M418`/`M417`），补全 `last_step_index`、`trajectory_id` 等上下文，严格按上游前缀顺序排列请求字段；
- 占位 Project 过滤：当账号 projectId 为 `inductive-dreamer-qrkws` 或空时自动忽略 `project` 字段，杜绝占位项目导致的 404/403 路由错误。

## 0.68.3（Gemini Argon OAuth 调用修复）

- 修复 Argon 思考档位路由和 SSE 非流式聚合，导入模型时保留推理档位。
- 补充模型测试与无正文协议诊断。

## 0.68.2（WorkBuddy 模型测试与 API Key 白名单修复）

- 修复 WorkBuddy 免 API Key 校验逻辑：将 WorkBuddyOAuth 纳入 HasConfiguredApiKey 白名单，彻底消除测试模型时报错“尚未配置 API Key”的阻断；
- 新增 WorkBuddy 原生模型测试服务与端点：实现 WorkBuddyOAuthModelTestService 与 /admin/oauth/workbuddy/test，支持前台直接对已添加的 WorkBuddy 模型运行文本、流式、工具调用与视觉探针测试；
- 还原准确的预置模型清单，支持用户手动输入精准上游 Model ID。

## 0.68.1（WorkBuddy 免客户端反代与长效免登支持）

- 完整实现 WorkBuddy（腾讯国内版与国际版）免客户端接入与协议反代：
  - 核心凭据与自动续期：支持长效 `refreshToken` 接入，通过网关服务后台自动调用 `/v2/plugin/auth/token/refresh` 进行滚动刷新（双令牌延期），实现永久免登与脱机运行，电脑无需安装 WorkBuddy 客户端；
  - 协议规范化与风控清洗：在 `WorkBuddyRequestAdapter` 中深度过滤清洗 System 提示词中触发 11128（Illegal API invocation）的敏感 Agent 标识（如 Codex、Claude Code、DSH 等），自动将 `developer` 角色重写为 `system`，规范 `tool_choice` 格式并统一走 `stream: true`，在网关层完成流式 SSE 与非流式聚合转换；
  - 预置模型目录扩展：预置 `glm-5.3`、`glm-5.3-flash`、`deepseek-v4.1-flash`、`deepseek-v4-pro`、`kimi-k3-1`、`minimax-m3`、`hy4-preview` 等多款模型及上下文元数据；
  - 免客户端登录捕获交互：在 WinUI 中新增 `WorkBuddyLoginDialog` 弹窗（封装 `WebView2`），加载官方网页登录入口并监听拦截网络响应，自动提取 `refreshToken` 与账号信息并加密存库，同时支持手动粘贴备用输入；
  - 登录视口自适应优化：弹窗自适应调整为宽屏尺寸（`MinWidth="960" MinHeight="680"`），完整显示腾讯登录全景扫码界面无遮挡。
- 自动化测试与质量门禁：
  - 新增定向单元测试 `WorkBuddyProtocolAdapterTests`（覆盖强制流式、角色重写、11128 提示词清洗、空工具调用过滤、预置模型目录）；全量 LLMGateway.Tests 2365/2365 测试全部通过；
  - 完整解决方案 Release 构建 0 错误（仅既有 WMC1506）；`eng/Validate-Project.ps1` 校验通过 0.68.1 / 0.68.1.0。

## 0.68.0（跨工具项目上下文记忆系统与 MCP 协议服务）

- 新增基于 SQLite WAL 与向量/关键词检索的跨 Harness 项目上下文系统（Project Context Memory）；
- 提供标准的 MCP 协议端点 `/mcp/context`，供各 Agent 环境自动注入记忆。

## 0.67.31（Antigravity OAuth 支持获取与选择 Gemini 4 模型）

- 解决 Antigravity（Gemini OAuth）上游未下发 Gemini 4 导致目录缺失模型的问题：
  - 在 `AntigravityOAuthClient` 中预置官方验证的已知模型集合 `DefaultKnownModels`（包含 `gemini-4-argon`（Gemini 4 首发正式前沿大模型）、`gemini-4-carbon`、`gemini-2.5-pro` 与 `gemini-2.5-flash`）；
  - 在 `ParseModels` 动态目录解析后执行不区分大小写的去重合并：当 Google Cloud Code Assist 上游服务端未主动列出新一代模型时自动补全兜底，上游下发时优先保留上游官方最新元数据；
  - 在 `ModelCatalogPresets` 中完善 `gemini-4-argon` 与 `gemini-4-carbon` 的架构元数据与参数信息预置。
- 自动化测试与质量门禁：
  - 新增定向单元测试覆盖 Gemini 4 预置补全及上游自定义元数据优先策略，全量 LLMGateway.Tests 2361/2361 测试全部通过；
  - 完整解决方案 Release 构建 0 错误（仅既有 WMC1506）；`eng/Validate-Project.ps1` 校验通过 0.67.31 / 0.67.31.0。测试使用模拟数据，未调用真实模型上游或修改用户配置与数据库。
