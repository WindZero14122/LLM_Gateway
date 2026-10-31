# Responses 检查点容量诊断（2026-11-01）

## 现场证据边界

追溯码 `GW-bf4df7836d914a95808e7a36e36003c2` 的记录指向 0.67.4：压缩请求的上游 HTTP 200 成功，网关在合并上下文检查点时返回 502。诊断没有保存请求正文或检查点字节数，因此不能断言当时的精确 payload 大小，也不能从追溯码还原用户原文。

## 源码根因与修复范围

- `CodexCompactionText.TryMergePriorFacts` 会合并之前五类事实、当前模型返回的事实、最近四条用户原文与 16 条 recent context，再按 JSON UTF-8 字节预算拒绝超限结果。默认 JSON encoder 会把大量非 ASCII 字符写成转义序列，使中文检查点占用远多于原文 UTF-8。
- 模型摘要与 `lgw2` 保持 128 KiB JSON 上限；合并生成的 `lgw3` 单独使用 1 MiB。对应预算贯穿编码、解码、marker 提取和下一轮重合并。旧 `lgw1` / `lgw2` 读取路径仍被接受。
- 使用 `JavaScriptEncoder.Create(UnicodeRanges.All)` 后，普通 Unicode 直接写为 UTF-8；编码器仍转义控制符及 HTML 敏感字符。
- 不截断任何事实。模型摘要或合并检查点超限时返回 `compaction_checkpoint_too_large`。可选诊断保存阶段、JSON 总字节数和每类数组的条数与序列化字节数，不写入文本、摘要、工具结果或其他正文。
- recent context 去重按每条文本最后出现的位置排序，再裁剪到 16 条，避免重复出现的新内容因旧位置被窗口淘汰。

## 验证边界

定向与全量测试使用模拟 Responses 上游和临时数据。验证没有调用真实模型上游、没有修改真实用户配置或数据库。当前记录证明源代码、模拟端点与打包门禁通过，不代表现场追溯码对应任务已部署验收。
