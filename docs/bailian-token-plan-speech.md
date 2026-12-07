# 阿里云百炼 Token Plan 配音

在网关中选用已启用的「阿里云百炼 · Token Plan」实例，复用该实例的套餐密钥，不需要重新添加供应商。走[百炼套餐语音合成的原生接口](https://help.aliyun.com/zh/model-studio/token-plan-speech-synthesis)，不调用普通百炼，不自动重试或转按量，也不进入聊天模型目录。

## 本地接口

`POST /v1/media/speech` 需要网关的本地 API Key，JSON 请求包含：

```json
{
  "provider_id": "已启用的 Token Plan 供应商 ID",
  "text": "这是一段配音示例。",
  "voice": "与 qwen-audio-3.0-tts-plus 匹配的音色 ID",
  "format": "wav",
  "allow_cloud_processing": true
}
```

网关把文本发给百炼，请仅提交获准上传的素材。一次最多 2000 个 UTF-16 代码单元，格式只支持 WAV（默认）和 MP3，采样率 22050 Hz。音色必须显式指定，不默认填入示例音色；使用[百炼的模型音色说明](https://help.aliyun.com/zh/model-studio/qwen-audio-tts-http-api)确认当前账号和模型允许的音色。此阶段不创建或克隆音色、不支持 SSML 或播放流。

成功返回 `audio_url`、`expires_at`（上游提供时为 Unix 秒）、格式、采样率以及上游实际报告的 `usage.characters`。网关不下载、不代理、不重定向音频。客户端需要下载时，应验证来源和过期时间，只从其信任的 HTTPS 主机下载，并且不要附带网关或百炼的 Authorization。音频链接可能具有访问权限，不要转发、记录或长期保存；响应为 `Cache-Control: no-store`。

默认日志和详细诊断都不保存文案、音色 ID 或签名链接。账本不将字符换算成 token 或人民币；真实 Credits 扣除情况以百炼控制台为准。当前自动化测试使用模拟上游，真实账号和具体音色另行联调。
