# CommandCode Responses Follow-Up

日期：2026-10-01。范围：Codex 经本机 Gateway 使用 CommandCode DeepSeek-V4.1-Flash max 的工具续聊与重连。

## Sources And Queries

- 本轮已尝试联网查询 `Codex response.completed stream closed Responses`、`CommandCode provider API responses tool_choice`；搜索工具未返回可用结果，未据此编造厂商合同。
- 实际读取 OpenAI 官方 [Streaming API responses](https://developers.openai.com/api/docs/guides/streaming-responses)，HTTP200。终结事件不等同于HTTP200或传输EOF。
- 实际读取已引用的 [CommandCode兼容实现源码](https://github.com/can1357/oh-my-pi/blob/32e89b84b26a7cff649924a98e2f8eec052ede66/packages/catalog/src/compat/rules/providers/commandcode.kdl)，记录store/developer角色/命名tool_choice约束。它是该客户端的实现依据，不是CommandCode官方保证。
- 本轮主要修复依据为同一真实账号、同一模型、隔离网关的单变量请求实验；未修改生产凭据、超时设置、Codex配置或用户账本。

## Reproduction

1. 只读GET确认用户实例0.37.1，CommandCode端点 `https://api.commandcode.ai/provider/v1`，保存超时10秒。既有保护确实允许超过10秒成功，但ResponsesProxy客户端仍残留120秒响应头期限。
2. 首次工具请求HTTP200，真实response.completed含function_call。原生previous_response_id和仅function_call_output续聊HTTP400；完整历史续聊HTTP200、正常completed。
3. 启用已有历史重放后，wire已移除previous_response_id，但生成 `[system,user,function_call,system,function_call_output]` 仍400。
4. 同一完整历史仅在首部加入system消息200；在function_call与function_call_output之间加入同一system消息400。reasoning有无与function_call条目id有无均成功，故本轮不新增相关字段删除策略。
5. 最终修复输出 `[system,system,user,function_call,function_call_output]`，首次、previous-id续聊与全量历史续聊全部HTTP200且completed（约5.35/3.49/2.24秒）。无伪造终结事件、自动重试或自动换路由。

## Implementation And Acceptance

- CommandCode精确主机且Responses路由使用现有有界重放，history不存在时保持409的明确失败；不直接删除previous_response_id后丢上下文。
- 有工具结果时，直接system消息稳定前置；developer先沿用0.37.1的system转换，其余输入项保持相对顺序。仅该供应商应用，文字内容不删除。
- ResponsesProxy为InfiniteTimeSpan，供应商CTS覆盖全请求与流，普通供应商配置短超时、显式不限时及下游取消均有端点回归。
- 最终实际Codex CLI 0.159.2两轮：exit0、turn.completed、工具函数与输出往返、无Reconnecting和invalid_request。Get-Location被CLI自身执行策略拒绝，故不把此验收写成shell执行成功。插件目录GitHub限流、未知模型元数据警告是隔离CLI环境提示，不是网关成功证明。
- 最终定向60/60、全量807/807（本机回环权限），结果 `tmp/commandcode-validation/tests/commandcode-targeted-final.trx`、`commandcode-full-local.trx`。不复用旧版本测试结果代替本轮验收。
- 初次CLI复验发生间歇性502与重连，不能据最终短回合通过保证上游或网络永不故障。生产仍0.37.1，v0.37.2安装器仅编译、不自动安装。
- 正式发布与版本门禁通过，安装器81,252,077字节、FileVersion0.37.2.0、SHA-256 `1D974BE0E67E2DE477B6500F38F14E9C7257A8A04E734F560CB70BC2A5B9C98F`，未运行或安装，未推送或清理旧包。
- 定向命令：`dotnet test tests/LLMGateway.Tests/LLMGateway.Tests.csproj -c Release --no-restore -m:1 -nodeReuse:false --filter 'FullyQualifiedName~CommandCode|FullyQualifiedName~ResponsesProxyTimeout|FullyQualifiedName~ResponsesProviderDeadline|FullyQualifiedName~UpstreamRequestTimeoutPolicy|FullyQualifiedName~ResponsesConversationReplayStore|FullyQualifiedName~ResponsesDeliveryTracker'`。
