# Codex 消息 ID 修复调查

追溯码 GW-f47873358adb45f8a9e169d820cb72ce：0.63.5 发往 CodexOAuth / gpt-6-luna 的流式请求，上游返回 400 invalid_value。368 项输入准备为 343 项，128 对工具调用与结果保留。诊断没有正文，具体 item_UUID 来源未还原。

CodexResponsesRequestNormalizer 过去只修正工具 ID 与 system 角色。本次对完整普通消息增加确定性 msg_ 映射，只处理发送副本；原始语义快照不改。Chat 转 Responses 两条输出路径新建 msg_ ID，流式消息固定一个 ID。工具关联、原生密文与来源路由规则保持。

官方参考：https://developers.openai.com/api/reference/resources/responses/methods/create 。具体 msg 前缀要求由实际上游错误确认。
