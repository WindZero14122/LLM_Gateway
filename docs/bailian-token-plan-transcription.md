# 阿里云百炼 Token Plan 转写

「供应商 → 添加供应商 → 阿里云百炼」下可分别添加 Token Plan 或普通百炼实例。两种模式的官方端点和本机加密密钥独立；已保存实例不能切换计费模式。空密钥可以保存停用配置，格式校验不代表账号已实测。

当前只实现 Token Plan 的 `qwen-audio-3.0-asr-flash`，创建套餐实例时自动添加该模型。普通百炼仅保存设置，不发按量请求。两者均不进入通用聊天、Responses、Codex 目录、竞速路由或通用模型测试。

## 本地转写接口

向网关的 `POST /v1/media/transcriptions` 提交 JSON，使用已有的 Bearer Local API Key。供应商详情显示 `provider_id`。只提交有权发往百炼的音频；使用 Token Plan 个人版前请检查[数据使用条款](https://help.aliyun.com/zh/model-studio/token-plan-permissions-and-usage)。

```json
{
  "provider_id": "provider-示例",
  "audio_wav_base64": "<WAV 字节的 Base64，不含 data URL 前缀>",
  "allow_cloud_processing": true
}
```

第一版只接受单声道、16 kHz、16 位 PCM WAV，最多 5 分钟且不超过 10 MiB；不接收文件路径、URL 或压缩请求。成功返回 `model`、`billing`、`text`、`time_basis=source`、`duration_ms` 和 `words`。词时间戳以源音频毫秒表示，`[start_ms,end_ms)`；不承诺说话人分离。静音结果可以为空。

请求只发给[套餐语音识别官方 HTTPS 端点](https://help.aliyun.com/zh/model-studio/token-plan-speech-recognition)，不跟随重定向，不重复提交，不回退到按量。账本保留上游报告的用量，未知的 Credits 和人民币成本不记成 0；实际 Credits 在百炼控制台核对。请求音频、转写文本、密钥和上游错误正文不进入诊断。

## 真实账号验收示例

先启用已保存正确密钥的 Token Plan 实例。使用获准上传的短录音；以下示例只读取 Windows 当前进程中已有的本地网关密钥，不需要向脚本提供百炼密钥。若网关不是默认 8317 端口，替换 URL。

```powershell
ffmpeg -i .\allowed-input.mp4 -vn -ac 1 -ar 16000 -c:a pcm_s16le .\short-test.wav
$body = @{
  provider_id = '复制供应商详情里的 ID'
  audio_wav_base64 = [Convert]::ToBase64String([IO.File]::ReadAllBytes((Resolve-Path .\short-test.wav).Path))
  allow_cloud_processing = $true
} | ConvertTo-Json -Compress
Invoke-RestMethod -Method Post -Uri 'http://127.0.0.1:8317/v1/media/transcriptions' `
  -Headers @{ Authorization = "Bearer $env:LLMGATEWAY_LOCAL_API_KEY" } -ContentType 'application/json' -Body $body
```

验收分两层：模拟上游测试覆盖协议、凭据隔离、鉴权、时间戳和记账；真实账号须另用短素材明确授权测试。此轮不接视频剪辑 MCP、TTS、图像或视频生成。
