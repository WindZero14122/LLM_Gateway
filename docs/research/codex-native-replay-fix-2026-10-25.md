# Codex 第一方原生续聊与可移植快照

日期：2026-10-25。版本：0.61.0。基线：a4fc3f8（0.59.4）。

用户确认跨模型上下文兼容已开启、始终使用第一方，且升级并重启 0.59.4 后仍收到 `A Responses input item cannot be safely replayed across upstreams.`。现场核实 8317 的进程来自 `D:\LLM Gateway\LLMGateway\LLMGateway.exe`，版本 0.59.4.0。旧日志只包含该错误，没有原始 input item 结构，因此本次不能确定现场具体类型。

## 代码证据

`PreparePortableRequest` 在选择同 route 原生副本前调用 `AppendConversationInput`。旧语义白名单不识别合法的 shell_call / apply_patch_call 等原生项，故即使没有切换模型，也会在发送第一方请求前返回 409。新增用例在 0.59.4 基线上复现同一消息；这证明代码缺口，不等于确认现场类型。

0.59.4 对 tool_search_call / tool_search_output 的修复会从第一方完整 input 中删除这两类项。官方协议中 tool_search_output.tools 可以承载后续工具定义，故 0.61.0 在第一方原生请求中保留它们。没有工具定义的发现元数据继续可从 portable 历史省略；非空动态工具定义无法跨协议等义保留时形成明确边界。

## 实现契约

- 仅 CodexOAuth 的兼容路径显式启用 allowNativeOnlyItems。其他供应商及竞争池不能因此获得第一方原生透传资格。
- 第一方已识别的 Shell、Apply Patch、Computer、MCP、file search、code interpreter 和 image generation 原生工具项在本次请求中保留；Gateway 不执行这些工具。对无法等义转换的项，语义副本省略正文但必须携带 PortabilityBlocker，不能作为完整可移植请求使用。
- PreparedResponsesContext.IsPortable 描述快照是否完整；同 route 原生执行仍可成功。端点保存时传整个 PreparedResponsesContext，包含 fallback 请求路径；禁止仅保存 PortableRequestJson 而丢掉标记。
- 成功 JSON 或 SSE response.completed / output_item.done 中的原生项在 replay entry 中形成标记。标记跨轮继承，源 route 可以继续；跨 route 返回 native_item_not_portable。新的 Gateway 可移植压缩摘要可重置该状态。
- 原生 item 身份仅保存 SHA-256 摘要，按实际 route 及现有认证分区检查，随快照按 TTL / 容量淘汰。工具发现调用与结果使用同一身份族并规范化类型大小写。
- 既有 reasoning 验证不放宽。未知 reasoning 紧邻新原生工具调用时明确拒绝，避免删除其依赖状态。未知类型不自动透传，错误指向原始 input 下标；损坏的原生表示返回 400。
- prepare 日志仅包含至多 32 个受限类型名、位置、开关、是否提供 previous ID、route 散列和构建标识。store 失败单独记录 code / 参数位置。两者不记录正文、工具参数、结果、响应 ID、Authorization 或 opaque 内容。
- 不新增持久化会话正文、数据库迁移、配置或 UI。CommandCode 和 Chat 转换复用同一工具搜索类型分类，保留目标协议既有清洗。

## 验收边界

本地测试覆盖原生完整 input、previous_response_id、JSON/SSE 的输出捕获、后续标记继承、不同 route / 分区拒绝、TTL、Gateway 压缩摘要、首次切回第一方的 fallback、新增原生输出和诊断脱敏。端点用隔离 SQLite fixture 与 fake executor 检查实际发送的 input，不访问真实用户凭据或上游。

全量并行复核曾出现既有 SQLite 全局连接池清理干扰导致的 ObjectDisposedException；多项原有测试调用 ClearAllPools。本次使用 xUnit 官方命令行 `-- xUnit.ParallelizeTestCollections=false` 串行验收，不修改无关数据库业务或测试全局配置。

安装并启动新版本、在用户原失败会话续聊、确认实际被拒 item 以及真实上游缓存水平，均需分别取证。不得以 stub 成功或新建会话成功替代原会话验收。

## 现场并行变更

执行期间，现场 8317 已由主目录另一组改动升级为 0.60.0，构建标识为 `25cad13b4f7228ef8953f3986a6f97d803140d38`；这不是本任务的安装操作。安装目录 Server DLL 的 SHA-256 为 `C11BBC663E88BCF1F820722E18B326BAE5B3182493B7BC39D2E405AF958A29DA`，与本任务暂存包不同。主目录仍有连接 UI、标题、上下文窗口等未提交修改。

因此本修复版本调整为 0.61.0。保留现场进程与用户修改，不使用隔离包覆盖另一组改动。部署及原会话验收应在两组源代码可安全整合后继续；这不影响本分支的自动化验证和 Git 交付。

## 最终验证

- 功能代码全量串行：1839/1839。最终 0.61.0 定向：36/36。
- 全解决方案 Release：0 错误，仅既有 WMC1506 与测试 CS8602。版本、资源、运行时、XBF / PRI 与 PE 架构门禁通过。
- x64 安装器：82,570,128 字节，SHA-256 `BC0AB5CC9E6F47528AFA74D0E3E8A02277C3E9B2AAFA7E074C0BC27E06B21966`。
- ARM64 安装器：77,718,477 字节，SHA-256 `BD72FB4B0E6F5B6F4634A5224C2141E4C2527AD2351E3ED7DF237113AA404464`。
- 两包 FileVersion 均为 0.61.0.0，仅构建，未安装或运行。未调用真实模型上游，未更改用户设置或凭据。

## 官方依据

- [Tool search](https://developers.openai.com/api/docs/guides/tools-tool-search)：已加载定义来自 tool_search_output.tools；第一方工具发现不应无条件删除。
- [Shell](https://developers.openai.com/api/docs/guides/tools-shell)：shell_call / shell_call_output 是合法原生会话项。
- [Apply Patch](https://developers.openai.com/api/docs/guides/tools-apply-patch)：patch 调用及结果通过 Responses 历史往返。
- [MCP](https://developers.openai.com/api/docs/guides/tools-connectors-mcp)、[Computer use](https://developers.openai.com/api/docs/guides/tools-computer-use)：对应原生工具项由上游 / 客户端处理。
- [xUnit RunSettings](https://xunit.net/docs/config-runsettings)：本地串行验收的命令行配置。
