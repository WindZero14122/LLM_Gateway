# 阿里云百炼 Token Plan 异步文生视频

复用已启用的百炼 Token Plan 实例。网关按[套餐视频接口](https://help.aliyun.com/zh/model-studio/token-plan-video-generation)提交，并按[万相 3.0 协议](https://help.aliyun.com/zh/model-studio/wan3-video-generation-api-reference)查询。固定 `wan3.0-video` 标准版、720P、5 秒、无音轨、关闭提示词改写；仅支持文字提示词。图生视频、参考素材、调长和视频编辑不在当前范围。

## 提交

`POST /v1/media/videos`，用已配置的网关本地 API Key 作为 Bearer 凭据，发送未压缩的 JSON：

```json
{
  "provider_id": "Token Plan 供应商 ID",
  "prompt": "黄昏时的远景，镜头缓慢掠过城市天桥。",
  "aspect_ratio": "16:9",
  "allow_cloud_processing": true
}
```

提示词最多 2000 个 UTF-16 代码单元，宽高比为 `16:9`（默认）、`9:16` 或 `1:1`。仅上传你获准传给百炼的文案。成功返回 HTTP 202 和网关生成的 `job_id`；202 代表百炼已接受任务，不代表视频已生成。

## 查询与取回

用提交时的本地 API Key 调用 `POST /v1/media/videos/status`，JSON 只传 `{"job_id":"提交时返回的 ID"}`。查询不会创建新任务，不需要重传提示词，也不会把任务 ID 放进 URL。状态为 `pending`、`running`、`succeeded`、`failed`、`canceled` 或 `unknown`。待完成时每隔至少 3 秒查询；过早会返回 HTTP 429 和 `Retry-After`。成功返回临时 `video_url`，以及百炼实际报告的输出秒数和帧率（缺失时为 `null`）。

任务表只在该网关进程内保存所有者、任务 ID 和凭据绑定，最多保留 256 个、最长 24 小时；进程重启后不能用旧网关 ID 查询，也不能查询别人的任务。如果改动或轮换供应商密钥，已有任务不会被拿去用新密钥查询。客户端应及时下载：验证实际来源、只向信任的 HTTPS 主机发起有大小限制的下载，不附带本地或百炼 Authorization。网关不下载或代理视频，也不把签名链接、任何密钥或提示词写进诊断和日志。

网关不会自动重试收费提交，也不走普通百炼作为回退。若提交超时而没有拿到任务 ID，先核对百炼控制台，再决定是否重提，以免重复扣费。账本把 202 记录为请求被接受，不记成视频生成成功；轮询不重复记账。真实 Credits 扣除以百炼控制台为准。自动化使用模拟上游，真实账号未联调。
