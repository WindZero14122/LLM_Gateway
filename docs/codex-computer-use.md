# Codex Computer Use

Gateway 扩展目录原先固定输出 `node_repl_disabled=true`。0.63.0 改为由模型的工具调用能力决定；视觉能力仍决定能否接收截图。竞争池沿用所有启用、有效成员的能力交集。旧目录没有显式布尔声明时，合并器保持禁用。

## 生效流程

升级 Gateway 后，在 Codex 连接页执行目录同步，再重启 Codex 读取 `model_catalog_json`。这一步使用现有连接管理器、原子写入和配置冲突检查；本版本构建不会自动覆盖真实用户目录或重启 Codex。

Computer Use 仍由 Codex 本地 `node_repl` 加载 `@oai/sky` 执行，Gateway 仅负责模型目录和协议。原生目录项保留自身 REPL 与审批策略；扩展项保留安全模板的审查要求。不会改写 `approvals_reviewer`、用户 `features.js_repl` 或应用访问权限。

支持工具调用的文本模型可以使用 REPL 的文本结果。截图需要视觉能力；明确不支持视觉的模型会在发送前被拒绝，不能以空图片继续执行。旧的 `js_repl` 功能开关与插件 MCP 的运行链不能直接等同。

## 截图与历史

Responses 原生路由保留原始工具结果。转换到 Chat 时，工具文本仍使用 `role=tool`，工具结果中的图片按原顺序放入关联调用 ID 的用户观察消息。并行调用的全部结果返回后才追加观察，避免打断 Chat 的调用/结果配对。

Anthropic 与 Gemini 复用既有 Chat 桥接；便携快照保存原始 Responses 语义，合成观察只存在于当前上游请求，不反写到历史。独立图片消息继续使用已有转换。未知工具结果块明确拒绝，不能静默删除。直连的媒体门禁在历史准备后执行，也检查工具结果数组中的图片。

## 验证

```powershell
dotnet test tests/LLMGateway.Tests/LLMGateway.Tests.csproj -c Release
node eng/Validate-CodexComputerUse.mjs '<desktop codex.exe path>'
dotnet build tests/LLMGateway.ComputerUseSmoke/LLMGateway.ComputerUseSmoke.csproj -c Release
```

CLI 探针创建独立 `CODEX_HOME`、回环模型端点与无副作用 MCP fixture，不使用真实模型凭据。它通过实际工具搜索与函数调用返回合成 PNG，记录图片在下一轮请求中的位置，并对照目录字段及 `js_repl` 开关。模拟 MCP 本身不执行桌面插件门禁，所以四组图片往返只证明 CLI 格式与状态流，不证明模型门禁已解除。

桌面 fixture 显示随机码、输入框与验证按钮。通过官方 Computer Use 读取截图、输入码并点击后，只有码匹配才显示成功并生成结果文件。它不读取真实用户数据。`--locate-cli <report-path>` 模式链接真实 MSIX 定位代码，只输出当前用户注册的 CLI 路径。

源码与本地协议验证、官方运行时的桌面闭环、真实第三方模型调用是不同验收证据。发布构建没有修改真实 Codex 配置；最终部署验收仍需同步目录、重启 Codex，并在第三方视觉模型下完成同样的截图/动作/截图闭环及所需审批。

官方参考：[Computer Use](https://learn.chatgpt.com/docs/computer-use)、[配置参考](https://learn.chatgpt.com/docs/config-file/config-reference)、[API 工具集成](https://developers.openai.com/api/docs/guides/tools-computer-use)。
