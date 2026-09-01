# 主流模型架构目录

本目录是软件内置模型卡片的说明来源。它只记录公开资料能确认的内容；供应商没有公开的参数不填猜测值，显示“供应商未完整公开”。同一个模型经不同供应商代理时，实际能力仍以 ProviderModel 的能力配置和测试结果为准。

| 模型族 | 架构/规模 | 上下文 | 说明 | 来源 |
|---|---|---:|---|---|
| DeepSeek V4-Flash | 稀疏 MoE；284B 总参数 / 13B 激活；DSA 稀疏注意力 | 1M | 思考与非思考模式 | https://api-docs.deepseek.com/zh-cn/news/news260424 |
| DeepSeek V4-Pro | 稀疏 MoE；1.6T 总参数 / 49B 激活；DSA 稀疏注意力 | 1M | 思考与非思考模式 | https://api-docs.deepseek.com/zh-cn/news/news260424 |
| Qwen3-235B-A22B | MoE；235B 总参数 / 22B 激活 | 128K | Qwen 官方公布的 MoE 型号 | https://qwenlm.github.io/blog/qwen3/ |
| Qwen3-30B-A3B | MoE；30B 总参数 / 3B 激活 | 128K | Qwen 官方公布的 MoE 型号 | https://qwenlm.github.io/blog/qwen3/ |
| Qwen3-32B | Dense Transformer；32B | 128K | Qwen 官方公布的 Dense 型号 | https://qwenlm.github.io/blog/qwen3/ |
| Gemini 2.5 Pro | 详细参数架构未公开 | 1,048,576 tokens | 文本、图片、音频、视频、PDF 输入 | https://ai.google.dev/gemini-api/docs/models/gemini-2.5-pro |
| Claude Sonnet 4 / GPT-4.1 / GLM / Kimi 等 | 供应商未完整公开 | 以供应商为准 | 不在软件中猜测参数规模 | 对应供应商模型卡 |

软件内置匹配表位于 `src/LLMGateway.Core/ModelCatalogPresets.cs`。这是展示和初始识别资料，不会覆盖用户保存的 ProviderModel 能力、价格或测试结论。
