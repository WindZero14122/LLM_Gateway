# 模型目录真实凭据验收（2026-09-30，v0.34.1）

## 范围与隐私

用户明确授权使用本机已保存凭据验证模型目录，随后单独确认将已验证有效的自定义商汤加密 Key 复制至内置商汤卡片。只做模型目录 GET，没有推理或新增授权。明文凭据只在进程内存，未打印、落盘或提交。临时探针在被忽略的 `tmp/catalog-probe/`。

## OpenAI

- 实际运行版为 0.34.0。旧 Codex OAuth 凭据有效，独立 SIWC grant 不存在；因此 UI 在本地直接报缺少目录授权，未查询上游。
- 同一旧 OAuth access token，目录 `client_version=0.156.1` 返回 9 个模型，不含 `gpt-6.1-sol`；`client_version=0.159.2` 返回 10 个模型，包含该模型。0.159.2 与本机 Codex 模型缓存的客户端版本一致。
- 修复后真实 GatewayHost 依赖注册、持久化 OAuth 运行配置和统一目录服务验收：返回 10 个模型，包含 `gpt-6.1-sol`。未启动额外 Kestrel 服务，未改用户推理配置。
- SIWC 已授权时仍使用独立 token 查询公开目录；只有本地缺少 grant 才使用旧 OAuth 的 Codex 目录。账号不匹配、无效 grant 或权限错误不静默回退。目录版本独立于 Responses 推理版本；高级手工配置继续有效。

## 商汤

- 内置 Responses 卡片与同 URL 的自定义卡片，解密后比较 Key 不相同（仅记录布尔）。内置原 Key 在 `GET https://token.sensenova.cn/v1/models` 返回 HTTP 401，白名单错误 `code=16; message=Forbidden`；自定义 Key 同端点返回 HTTP 200，共 9 个模型。
- 用自定义有效 Key 在内存调用现有 `SenseNovaModelCatalogClient` 获取成功。问题不是内置目录请求协议或解析。
- 用户确认后，只更新 `provider-builtin-sensenova-responses` 的 `ProtectedApiKey` 列。条件包含原密文快照防并发覆盖，实际影响 1 行。未改变 URL、启用状态、模型、限额或自定义卡片。
- 从数据库重新加载内置卡片后，用保存的 Key 调用真实内置客户端：9 个模型，成功。有效 Token Plan Key 对旧管理接口仍返回 HTTP 403，不能将旧管理接口权限等同于当前 Key 有效性。
- 被退休的旧商汤卡片保留数据，未修改。

## 官方资料与现成实现

- [OpenAI SIWC 模型目录](https://developers.openai.com/siwc/token-sharing-open-source/models-and-inference)：SIWC token 公开目录为 `GET https://api.openai.com/v1/models`，使用 `models[].slug` 并按 `visibility=list` 显示。
- [OpenAI SIWC 授权](https://developers.openai.com/siwc/token-sharing-open-source/sign-in)：动态注册与旧 Codex OAuth 不是同一客户端授权。
- [官方 Codex 模型目录实现](https://github.com/openai/codex/blob/main/codex-rs/model-provider/src/models_endpoint.rs)：Codex backend 目录不同于公开模型接口，请求包含客户端版本。旧 OAuth 兼容目录不是 SIWC token 的推理路径。
- [商汤官方 API](https://github.com/OpenSenseNova/SenseNova6.8/blob/main/API.md)：Token Plan 主机与 Bearer Key；[官方 FAQ](https://github.com/OpenSenseNova/SenseNova-Skills/blob/main/docs/faq.md)说明 401 的凭据检查。`platform.sensenova.cn/docs` 网页抓取不可用，结论以官方仓库和真实对照为证据。

## 验收边界

本记录证明真实供应商目录与修复后服务逻辑；不替代新版桌面安装、点击导入、SIWC 新授权或模型推理验收。构建、测试及交付状态见 `HANDOFF.md`。
