# 商汤视觉测试输出预算与 DeepSeek 限流

日期：2026-09-30。范围：基础模型诊断；不改变供应商凭据、上游协议、能力声明、用户配置或自动重试策略。

## 官方资料与检索

- 查询：`Responses max_output_tokens reasoning tokens incomplete`、`RateLimitExceeded.EndpointTPMExceeded`、`商汤 日日新 TPM RPM 限流 max_tokens deepseek-flash`。
- [OpenAI reasoning guide](https://developers.openai.com/api/docs/guides/reasoning)：输出上限包含思考与可见答案；预算耗尽会返回 incomplete / max_output_tokens，可能没有任何可见答案。
- [商汤官方限流说明](https://www.sensecore.cn/help/docs/model-as-a-service/nova/pricing)：模型有不同的 RPM/TPM 限额，超过任一限额会返回 HTTP 429。这份资料不能用来推断当前账户或新版模型的具体数值。
- [商汤官方 API 仓库](https://github.com/OpenSenseNova/SenseNova6.8/blob/main/API_CN.md)：Flash Lite 的视觉输入与思考输出说明；真实调用以当前 token 主机的 Responses 返回为准。
- 本轮指定搜索 MCP 不可用，使用现有网页工具读取官方来源，没有模拟搜索。未把其他厂商出现同名错误码当作商汤后台架构的证据。

## 有界真实对照

- 用户已授权使用保存的 Key 测试。只从现有数据库读取，DPAPI 在内存解密，固定发送至 `https://token.sensenova.cn/v1`，关闭重定向；没有修改账户、凭据或模型配置，没有保存完整响应或输出密钥。
- 相同 flash-lite 图片与既有提示，Responses 上限 32：HTTP 200 / incomplete / max_output_tokens；input=189、output=32、reasoning=32，visibleChars=0。上限 512：HTTP 200 / completed；input=189、output=96、reasoning=88，正常输出测试标记。
- 8 Token 的 DeepSeek Responses 请求返回 HTTP 400，提示至少 16 Token，不能拿它与成功的 Chat 8 Token 请求作协议差异结论。
- 同提示、16/256 Token 的 Responses/Chat 对照都遇 HTTP 429，包含已知 RPM 错误码及 rps exhausted。随后停止连续探测，间隔数分钟后使用真实 ModelTestService 单独复验 DeepSeek Text，仍返回 HTTP 429 / EndpointRPMExceeded。这是本轮真实上游拒绝，不是本地 JSON 转换异常；无法从响应得出账户限额的具体数值或永久停用结论。
- 修复后通过真实 ModelTestService 单独复验 flash-lite Vision：Passed（识别测试标记）。之前的 Text/Tool 成功证据见 `sensenova-call-error-null-2026-09-30.md`，本轮没有重复整批调用。

## 实现与边界

- 统一采用实际请求协议判断：Responses 视觉测试上限 512，普通 Chat 保持 32；固定上限，不无限扩容、不自动重试。
- 空答案若 finish_reason=length，明确输出预算耗尽，保持 Inconclusive，不判模型不支持图片。
- Text/Streaming/Tool/Vision 的 HTTP 429 保持 Inconclusive，已知 TPM/RPM code 映射固定安全说明，其他代码与非 JSON 使用通用限流提示，不回显任意上游正文。既有 UI 只采纳 Passed/Failed 更新能力，Inconclusive 不会覆盖能力设置。
- UI 保留用户此前要求的非通过统一显示“未通过”，展开 Detail 可区分限流和输出预算原因。本轮无 UI 布局改动，也未自动安装或替换运行中的实例。
- DeepSeek 仍需供应商侧限流恢复或检查控制台账户/模型限额；不通过静默切协议、替换模型或伪造通过掩盖 429。
