# Antigravity 周期额度显示：官方 CLI 报告方案

日期：2026-10-04；版本：0.43.0。

## 搜索日志与来源

- 查询 `Antigravity CLI usage /usage output-format json changelog` 与 `Antigravity FAQ third-party login`，限定官方域名 `antigravity.google`。
- 已打开 [Antigravity Changelog](https://antigravity.google/docs/changelog/)、[Antigravity FAQ](https://antigravity.google/docs/faq/)、[Antigravity Plans](https://antigravity.google/docs/plans/)。
- 官方 CLI 自 1.1.11 起提供结构化 usage 报告（`-p /usage --output-format json`）；更早版本会把 `/usage` 当作普通模型提示词发送。因此实现做最低版本门禁 `>= 1.1.11`，低于该版本直接拒绝执行，不尝试猜测输出。
- 报告字段以固定参考实现 CodexBar（commit `3bbf6bc48c20d8e507b30ed93dbdce19ed928bb6`）与 CLI 实际 JSON 为准：`status`、`command.name`、`command.data.groups[].buckets[]`，周期信息位于 bucket 的 `bucketId` / `displayName` / `window` / `resetTime` / `remainingFraction`。
- 官方 FAQ 明确提示第三方软件复用 Antigravity 登录存在账号封禁风险。本实现只调用用户已安装、已登录的官方 CLI 进程本身，不读取、复制或导出其凭据文件，不调用 Google 内部额度接口，也不提供自动回退。

## 数据源与协议

- 版本探测：`agy.exe --version`，3 秒超时，仅用于解析 `major.minor.patch` 并执行门禁。
- 额度读取：`agy.exe -p /usage --output-format json --print-timeout 90s`，95 秒超时，参数经 `ProcessStartInfo.ArgumentList` 传递，不经过 shell；stdout 上限 1 MiB，stderr 只做限流读取且不记录、不返回。
- 解析规则：仅接受 `status=SUCCESS` 且 `command.name=usage`；兼容 camelCase / snake_case 字段与 `remainingFraction`、`remaining.case/value` 两种比例编码；比例缺失、越界或日期非法时保留“未知”，不补 0 或伪造重置时间。
- 取消、超时或进程异常时终止整棵进程树；错误分类映射为稳定错误码，不携带上游正文。

## 展示与边界

- 侧边栏成本页新增独立 Antigravity 卡片，动态渲染服务端返回的分组与周期，复用既有 `QuotaRing`、一位小数百分比与重置倒计时格式化。
- 功能默认关闭，需在卡片主动启用；CLI 路径可显式选择 `agy.exe`，留空时只在 PATH 中查找 `agy.exe`。
- 额度仅用于展示，不参与路由、鉴权或供应商启停；端点 `GET /admin/oauth/antigravity/quota` 仅接受回环地址与 Local API Key。
- 报告没有可核实账号身份：卡片固定显示“身份未核实”，不借用网关 OAuth 邮箱；刷新失败会清空旧数字，避免 CLI 切换账号后展示旧账号额度。
- 无数据库迁移，不复用 Codex 额度历史表，不改动 v0.42.x OpenAI OAuth 金额推算链路。

## 验证与缺口

- Antigravity 定向测试 51/51（CLI 客户端解析/版本门禁/超时与输出上限、服务端设置与鉴权、展示格式化）；正常本机回环权限全量测试 967/967。
- 未运行真实 `agy.exe`，未做真实账号 usage 拉取、桌面卡片截图或账号切换验收；测试全部使用 fake runner 与临时文件，不触碰用户已安装 CLI 与生产数据。
- 若上游 CLI 调整 JSON 结构，解析器会按字段名容错；显示层不猜测周期语义，直接使用报告中的分组名与窗口名。
