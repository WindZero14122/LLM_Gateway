# Codex 独立网关入口

Codex 客户端连接 llm_gateway 自定义 Responses provider，以 auth.command 运行现有 PowerShell DPAPI 凭据助手，stdout 返回 Local API Key。省略 requires_openai_auth、env_key 和 experimental_bearer_token。网关继续调用 OpenAI OAuth 的原生 Responses 后端；第三方仍按其协议适配，不增加 Responses→Chat→Responses 往返。

上游账号由网关所选 CodexOAuth 供应商绑定账号决定，不再从客户端 ChatGPT JWT 选择。用户 auth.json 不改写。Codex 账号菜单、原生功能可用性由自定义 provider 和当前模型能力决定，不能承诺与内置 OpenAI provider 完全相同。

旧版管理块在连接/同步时校验后迁移，恢复操作还原用户原配置；未安装新网关、未主动连接/同步前不会修改现场配置。迁移改变认证分区；请重启 Codex 并新建会话，已有密文历史不能用文本头替代其正文，不能靠重命名 provider 自动恢复。

官方依据：
- https://learn.chatgpt.com/docs/config-file/config-advanced （自定义 provider 与 command-backed authentication）
- https://learn.chatgpt.com/docs/auth （第三方 provider 认证方式）

验收须覆盖临时 profile 的配置迁移/恢复、真实桌面包 CLI 的配置解析、凭据助手、工具轮次和本地模拟 SSE。模拟端点不证明真实上游或桌面 UI 验收。

实际 CLI 验收：桌面包 codex-cli 0.165.0-alpha.1.2 在临时 profile 使用命令凭据认证成功，真实工具 exec_command 执行固定 Write-Output 测试命令，两次 Responses 请求以 call_id 关联结果并完成最终文本。实际 include 仍有 reasoning.encrypted_content，没有 output.encrypted_content；这不能证明所有子代理或长会话都不产生密文，独立入口不是取消 Agent Loop 的开关。MCP、原生 ChatGPT 账号菜单和真实模型上游不在此 headless fixture 的证明范围内。

第一方原生恢复：对无 sidecar、reasoning 后相邻的全部 function/custom 调用逐一验证完整工具轮次及来源路由；通过后保持原生请求副本与原生项 blocker，避免先降级便携输入后误报加密代理消息不可移植。真正来源冲突或轮次不完整继续拒绝，不丢弃密文，不把明文头当作任务正文。
