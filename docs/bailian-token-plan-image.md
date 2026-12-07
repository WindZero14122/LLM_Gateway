# 阿里云百炼 Token Plan 文生图

网关复用已启用的「阿里云百炼 · Token Plan」供应商实例。使用[百炼套餐的图像生成接口](https://help.aliyun.com/zh/model-studio/token-plan-image-generation)和 `wan2.7-image`，一次生成一张图。套餐文档提供同步接口，因此此路由直接返回结果，不创建任务或轮询。视频生成、参考图编辑和组图不在本轮范围。

## 本地接口

`POST /v1/media/images` 需要网关本地 API Key。请求使用未压缩的 JSON：

```json
{
  "provider_id": "已启用的 Token Plan 供应商 ID",
  "prompt": "黄昏时的城市天桥，写实，留出右侧标题区。",
  "aspect_ratio": "16:9",
  "allow_cloud_processing": true
}
```

- `prompt` 必填，最多 2000 个 UTF-16 代码单元；只提交获准发给百炼的描述。
- `aspect_ratio` 可选：`1:1`（默认，1024×1024）、`16:9`（1280×720）或 `9:16`（720×1280）。实际像素以[万相返回值](https://help.aliyun.com/zh/model-studio/wan-image-generation-and-editing-api-reference)为准。
- 不接受外部图片链接、文件路径、上游模型覆盖或任意参数。不会自动重试、走普通百炼或回退到按量计费。

成功响应包含 `model`、`billing`、所请求的 `aspect_ratio`、`image_url` 和上游实际报告的 `usage.image_count`、`usage.width`、`usage.height`（未提供时为 `null`）。图片链接有时效，响应为 `Cache-Control: no-store`。网关不会访问该 URL、代理图片或把它存入媒体库。客户端若要下载，应检查实际来源、限制文件大小，只从信任的 HTTPS 主机下载，不附带网关或百炼密钥，也不要公开分享带签名的地址。

默认日志和详细诊断都不保存提示词或签名链接。账本保留上游真实提供的 token 计数（如有），不把图片张数当作 token，也不推算 Credits 或人民币。真实套餐的权限、生成图像和扣费须在你的百炼账号中另行核验。
