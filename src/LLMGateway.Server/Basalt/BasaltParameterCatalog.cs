using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LLMGateway.Server.Basalt;

public enum BasaltParameterScope { EngineOrModel, Server }

public enum BasaltParameterControlKind
{
    Choice,
    IntChoice,
    TriBool,
    Integer,
    Decimal,
    Text,
    AutoOrInt,
    BoolOrNumber,
    GpuShare
}

public sealed record BasaltParameterChoice(string Value, string Label);

public sealed record BasaltParameterSpec(
    string Key,
    string Label,
    string Description,
    BasaltParameterControlKind Kind,
    BasaltParameterScope Scope,
    IReadOnlyList<BasaltParameterChoice>? Choices = null,
    double? Min = null,
    double? Max = null,
    double? Step = null,
    string? Placeholder = null);

public sealed record BasaltParameterGroupSpec(
    string Id,
    string Title,
    string Description,
    BasaltParameterScope Scope,
    IReadOnlyList<BasaltParameterSpec> Parameters);

public static class BasaltParameterCatalog
{
    public static IReadOnlyDictionary<string, string> HighFrequencyDescriptions { get; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["max-context"] = "最长上下文 Token 上限；增大上下文会显著增加显存和内存占用。",
            ["gpu"] = "指定使用的 GPU 编号（与 nvidia-smi 一致），选多卡或 all 时需配合分工模式。",
            ["gpu-mode"] = "多张 GPU 的协同方式（对等/分层/张量并行/多实例池）；单卡时请留空。",
            ["gpu-share"] = "每张 GPU 对应的正数相对权重，用逗号分隔（如 3,1）；留空按模式默认分配。",
            ["kv"] = "KV 缓存量化格式；可用选项取决于具体模型与显卡。",
            ["vision"] = "启用图片/视频输入（off 关闭，dynamic 动态，cpu 较慢，或指定副卡 GPU 编号）。",
            ["vision-gpu"] = "将视觉编码侧车运行在指定的 GPU 编号上（从 0 开始）。",
            ["max-running"] = "最大并发请求槽数（1–64）；留空使用模型默认上限。",
            ["spec"] = "推测解码每次验证的窗口步数（0 关闭，范围 0–128）；留空使用模型默认值。"
        };

    public static IReadOnlyList<BasaltParameterGroupSpec> EngineLowFrequencyGroups { get; } =
    [
        new(
            Id: "sampling-thinking",
            Title: "思考与采样默认",
            Description: "当请求未显式指定时生效的默认思考与采样参数；客户端请求中的同名字段优先。",
            Scope: BasaltParameterScope.EngineOrModel,
            Parameters:
            [
                new("reasoning-effort", "默认思考强度（reasoning-effort）", "未指定时的默认思考强度。",
                    BasaltParameterControlKind.Choice, BasaltParameterScope.EngineOrModel,
                    Choices:
                    [
                        new("", "默认（跟随模板）"),
                        new("none", "关闭（none）"),
                        new("low", "低（low）"),
                        new("medium", "中（medium）"),
                        new("high", "高（high）"),
                        new("xhigh", "超高（xhigh）"),
                        new("max", "最大（max）")
                    ]),
                new("reasoning-budget-tokens", "思考预算上限（reasoning-budget-tokens）", "默认思考 Token 上限（0 表示不限制）。",
                    BasaltParameterControlKind.Integer, BasaltParameterScope.EngineOrModel, Min: 0, Step: 128),
                new("thinking-loop-tokens", "思考重复截断阈值（thinking-loop-tokens）", "思考中同一 Token 连续重复达到此次数时自动结束思考（默认 256，0 关闭）。",
                    BasaltParameterControlKind.Integer, BasaltParameterScope.EngineOrModel, Min: 0, Step: 32),
                new("answer-room", "回答保留空间（answer-room）", "为收尾思考与正文回答保留的输出 Token 数（默认 auto，0 不保留）。",
                    BasaltParameterControlKind.AutoOrInt, BasaltParameterScope.EngineOrModel, Min: 0, Placeholder: "auto 或非负整数"),
                new("temperature", "温度（temperature）", "默认采样温度，0 为贪婪解码。",
                    BasaltParameterControlKind.Decimal, BasaltParameterScope.EngineOrModel, Min: 0, Step: 0.05),
                new("top-p", "核采样（top-p）", "默认核采样概率阈值（(0, 1]，1 关闭）。",
                    BasaltParameterControlKind.Decimal, BasaltParameterScope.EngineOrModel, Min: 0, Max: 1, Step: 0.05),
                new("top-k", "Top-K（top-k）", "默认仅保留概率最高的 K 个候选 Token（0 或 -1 关闭）。",
                    BasaltParameterControlKind.Integer, BasaltParameterScope.EngineOrModel, Min: -1, Step: 1),
                new("min-p", "Min-P（min-p）", "默认相对概率过滤下限（0–1）。",
                    BasaltParameterControlKind.Decimal, BasaltParameterScope.EngineOrModel, Min: 0, Max: 1, Step: 0.01),
                new("presence-penalty", "存在惩罚（presence-penalty）", "默认存在惩罚（0 关闭）。",
                    BasaltParameterControlKind.Decimal, BasaltParameterScope.EngineOrModel, Step: 0.1),
                new("frequency-penalty", "频率惩罚（frequency-penalty）", "默认频率惩罚（0 关闭）。",
                    BasaltParameterControlKind.Decimal, BasaltParameterScope.EngineOrModel, Step: 0.1),
                new("repetition-penalty", "重复惩罚（repetition-penalty）", "默认重复惩罚倍率（须 > 0，1 关闭）。",
                    BasaltParameterControlKind.Decimal, BasaltParameterScope.EngineOrModel, Min: 0, Step: 0.05),
                new("penalty-last-n", "惩罚窗口（penalty-last-n）", "重复惩罚回看窗口长度（默认 64，范围 0–4096）。",
                    BasaltParameterControlKind.Integer, BasaltParameterScope.EngineOrModel, Min: 0, Max: 4096, Step: 16),
                new("seed", "随机种子（seed）", "默认随机种子，用于复现采样结果。",
                    BasaltParameterControlKind.Integer, BasaltParameterScope.EngineOrModel, Step: 1)
            ]),
        new(
            Id: "memory-experts",
            Title: "显存、内存与专家缓存",
            Description: "控制显卡与系统内存预留、MoE 专家驻留分层及 N-gram 表读取方式。",
            Scope: BasaltParameterScope.EngineOrModel,
            Parameters:
            [
                new("vram-reserve-mib", "主卡预留显存（vram-reserve-mib）", "主显卡预留显存（MiB；Windows 至少 256，Linux 至少 128，默认 700）。",
                    BasaltParameterControlKind.Integer, BasaltParameterScope.EngineOrModel, Min: 128, Step: 64),
                new("ram-reserve-mib", "系统预留内存（ram-reserve-mib）", "为系统保留的空闲内存（MiB，默认 2048，0 关闭内存保护）。",
                    BasaltParameterControlKind.Integer, BasaltParameterScope.EngineOrModel, Min: 0, Step: 256),
                new("peer-reserve-mib", "副卡预留显存（peer-reserve-mib）", "副卡（peer）额外预留显存（MiB，默认 600）。",
                    BasaltParameterControlKind.Integer, BasaltParameterScope.EngineOrModel, Min: 0, Step: 64),
                new("min-free-vram-mib", "加载最低显存（min-free-vram-mib）", "仅当可用显存达到此值（MiB）时才加载模型，否则返回 503。",
                    BasaltParameterControlKind.Integer, BasaltParameterScope.EngineOrModel, Min: 0, Step: 256),
                new("expert-cache", "显存专家缓存（expert-cache）", "常驻显存的 MoE 专家数量（默认 auto；指定整数时精确分配，不足则拒绝启动）。",
                    BasaltParameterControlKind.AutoOrInt, BasaltParameterScope.EngineOrModel, Min: 1, Placeholder: "auto 或正整数"),
                new("resident-experts", "锁页内存常驻专家（resident-experts）", "Flash-Next 专用：将显存外专家常驻锁页内存（RAM 不足时回退文件映射）。",
                    BasaltParameterControlKind.TriBool, BasaltParameterScope.EngineOrModel),
                new("resident-budget-gib", "内存专家预算（resident-budget-gib）", "内存常驻专家的最大容量上限（GiB，留空自动计算）。",
                    BasaltParameterControlKind.Decimal, BasaltParameterScope.EngineOrModel, Min: 0, Step: 1),
                new("mmap-experts", "文件映射专家（mmap-experts）", "Flash-Next 专用：使用文件映射替代内存副本读取专家。",
                    BasaltParameterControlKind.TriBool, BasaltParameterScope.EngineOrModel),
                new("resident-cpu-experts", "普通内存热专家（resident-cpu-experts）", "Flash-Next 专用：配合 mmap-experts 将热专家保留在普通内存。",
                    BasaltParameterControlKind.TriBool, BasaltParameterScope.EngineOrModel),
                new("shared-expert-arena", "共享专家内存文件（shared-expert-arena）", "Flash-Next 专用：多进程共享的常驻专家内存文件路径。",
                    BasaltParameterControlKind.Text, BasaltParameterScope.EngineOrModel, Placeholder: "共享文件路径"),
                new("expert-profile", "专家分布文件（expert-profile）", "启动时预置到显存的专家分布文件路径。",
                    BasaltParameterControlKind.Text, BasaltParameterScope.EngineOrModel, Placeholder: "如 data/profiles/xxx.prof"),
                new("expert-profile-save", "保存专家分布（expert-profile-save）", "Flash-Next 专用：退出及定期保存自适应专家分布的文件路径。",
                    BasaltParameterControlKind.Text, BasaltParameterScope.EngineOrModel, Placeholder: "保存文件路径"),
                new("expert-profile-save-every", "专家分布保存间隔（expert-profile-save-every）", "Flash-Next 专用：保存专家分布的间隔（分钟，默认 10，0 仅退出时保存）。",
                    BasaltParameterControlKind.Integer, BasaltParameterScope.EngineOrModel, Min: 0, Step: 1),
                new("vram-elastic", "弹性显存池（vram-elastic）", "Flash-Next 专用：分段持有专家缓存，支持通过 /v1/vram 临时出借显存。",
                    BasaltParameterControlKind.TriBool, BasaltParameterScope.EngineOrModel),
                new("vram-segment-mib", "弹性显存分段大小（vram-segment-mib）", "Flash-Next 专用：弹性显存分段大小（MiB，至少 64，默认 512）。",
                    BasaltParameterControlKind.Integer, BasaltParameterScope.EngineOrModel, Min: 64, Step: 64),
                new("ple-io", "N-gram 表读取方式（ple-io）", "N-gram 表读取方式：direct 走 SSD 直读省内存，ram 锁定到内存更快（机械硬盘需用 ram）。",
                    BasaltParameterControlKind.Choice, BasaltParameterScope.EngineOrModel,
                    Choices:
                    [
                        new("", "默认"),
                        new("direct", "SSD 直读（direct）"),
                        new("ram", "锁定内存（ram）")
                    ]),
                new("ple-row-cache", "N-gram 行缓存（ple-row-cache）", "Qwen4-35B-A3B 专用：已读取 N-gram 行的缓存条数（默认 1048576，0 关闭）。",
                    BasaltParameterControlKind.Integer, BasaltParameterScope.EngineOrModel, Min: 0, Step: 65536),
                new("ple-inflight", "N-gram 并发读取（ple-inflight）", "Qwen4-35B-A3B 专用：ple-io direct 模式下的并发 SSD 读取数（默认 256）。",
                    BasaltParameterControlKind.Integer, BasaltParameterScope.EngineOrModel, Min: 1, Step: 32)
            ]),
        new(
            Id: "adaptive-pool",
            Title: "自适应调度与并发池",
            Description: "调整自适应专家热迁移频率、统一 KV 池及 CPU 专家线程池。",
            Scope: BasaltParameterScope.EngineOrModel,
            Parameters:
            [
                new("adapt-every", "自适应迁移间隔（adapt-every）", "Flash-Next 专用：每 N 个解码窗口执行一次专家热迁移（0 关闭）。",
                    BasaltParameterControlKind.Integer, BasaltParameterScope.EngineOrModel, Min: 0, Step: 1),
                new("adapt-swaps", "主卡每轮迁移数（adapt-swaps）", "Flash-Next 专用：每轮最多向主卡换入的专家数（默认 96，0 关闭）。",
                    BasaltParameterControlKind.Integer, BasaltParameterScope.EngineOrModel, Min: 0, Step: 8),
                new("peer-adapt-swaps", "副卡每轮迁移数（peer-adapt-swaps）", "Flash-Next 专用：每轮最多向副卡换入的专家数（0 冻结副卡）。",
                    BasaltParameterControlKind.Integer, BasaltParameterScope.EngineOrModel, Min: 0, Step: 8),
                new("adapt-decay", "路由计数衰减（adapt-decay）", "Flash-Next 专用：每轮后专家路由计数的衰减系数（0–1，默认 0.85）。",
                    BasaltParameterControlKind.Decimal, BasaltParameterScope.EngineOrModel, Min: 0, Max: 1, Step: 0.05),
                new("kv-pool", "共享统一 KV 池（kv-pool）", "是否共享统一 KV 池（默认开启；关闭时每个并发槽独立预分配全上下文，且要求 max-running >= 2）。",
                    BasaltParameterControlKind.TriBool, BasaltParameterScope.EngineOrModel),
                new("peer-exclusive", "副卡专家互斥（peer-exclusive）", "Flash-Next 专用：多卡 peer 模式下内存中是否排除副卡已持有的专家。",
                    BasaltParameterControlKind.TriBool, BasaltParameterScope.EngineOrModel),
                new("pool-affinity", "CPU 线程池亲和性（pool-affinity）", "CPU 专家线程池亲和性设置（默认 auto）。",
                    BasaltParameterControlKind.Text, BasaltParameterScope.EngineOrModel, Placeholder: "auto"),
                new("pool-workers", "CPU 线程池线程数（pool-workers）", "CPU 专家线程池工作线程数（留空按核心数自动计算）。",
                    BasaltParameterControlKind.Integer, BasaltParameterScope.EngineOrModel, Min: 1, Step: 1)
            ]),
        new(
            Id: "kv-rope-prefill",
            Title: "KV 扩展、RoPE / YaRN 与预填充",
            Description: "长上下文外推、KV 内存卸载和提示词分块预填充选项。",
            Scope: BasaltParameterScope.EngineOrModel,
            Parameters:
            [
                new("kv-resident", "显存常驻 KV 单元（kv-resident）", "显存中常驻的 KV 单元/位置数，其余放锁页内存（0 关闭）。",
                    BasaltParameterControlKind.Integer, BasaltParameterScope.EngineOrModel, Min: 0, Step: 1024),
                new("rope-scaling", "RoPE 扩展方式（rope-scaling）", "超出训练长度的 RoPE 位置扩展方式（Flash-Next / Qwen3.8-27B）。",
                    BasaltParameterControlKind.Choice, BasaltParameterScope.EngineOrModel,
                    Choices:
                    [
                        new("", "默认"),
                        new("none", "不扩展（none）"),
                        new("linear", "线性（linear）"),
                        new("yarn", "YaRN（yarn）")
                    ]),
                new("rope-scale", "RoPE 扩展倍数（rope-scale）", "linear / yarn 模式的上下文扩展倍数。",
                    BasaltParameterControlKind.Decimal, BasaltParameterScope.EngineOrModel, Min: 0, Step: 0.5),
                new("rope-freq-base", "RoPE 频率基数（rope-freq-base）", "原始 RoPE 频率基数（0 使用模型默认，非专业调优请留空）。",
                    BasaltParameterControlKind.Decimal, BasaltParameterScope.EngineOrModel, Min: 0),
                new("rope-freq-scale", "RoPE 频率缩放（rope-freq-scale）", "原始 RoPE 频率缩放（0 使用模型默认）。",
                    BasaltParameterControlKind.Decimal, BasaltParameterScope.EngineOrModel, Min: 0),
                new("yarn-orig-ctx", "YaRN 原始上下文（yarn-orig-ctx）", "YaRN 原始训练上下文长度（0 使用模型默认）。",
                    BasaltParameterControlKind.Integer, BasaltParameterScope.EngineOrModel, Min: 0, Step: 1024),
                new("yarn-ext-factor", "YaRN 外推系数（yarn-ext-factor）", "YaRN 外推系数（留空自动）。",
                    BasaltParameterControlKind.Decimal, BasaltParameterScope.EngineOrModel, Step: 0.1),
                new("yarn-attn-factor", "YaRN 注意力系数（yarn-attn-factor）", "YaRN 注意力缩放系数（默认 1）。",
                    BasaltParameterControlKind.Decimal, BasaltParameterScope.EngineOrModel, Step: 0.1),
                new("yarn-beta-fast", "YaRN 高频边界（yarn-beta-fast）", "YaRN 高频边界参数 beta_fast（默认 32）。",
                    BasaltParameterControlKind.Decimal, BasaltParameterScope.EngineOrModel, Step: 1),
                new("yarn-beta-slow", "YaRN 低频边界（yarn-beta-slow）", "YaRN 低频边界参数 beta_slow（默认 1）。",
                    BasaltParameterControlKind.Decimal, BasaltParameterScope.EngineOrModel, Step: 0.5),
                new("prefill", "预填充块大小（prefill）", "Flash-Next 专用：提示词分块预填充大小（默认 auto）。",
                    BasaltParameterControlKind.AutoOrInt, BasaltParameterScope.EngineOrModel, Min: 1, Placeholder: "auto、auto:8192/16384/32768 或整数"),
                new("prefill-cpu-share", "预填充 CPU 分担比例（prefill-cpu-share）", "Flash-Next 专用：预填充时由 CPU 分担的流式专家比例（0–1，默认 0.6）。",
                    BasaltParameterControlKind.Decimal, BasaltParameterScope.EngineOrModel, Min: 0, Max: 1, Step: 0.05),
                new("short-read", "短提示词直读阈值（short-read）", "Flash-Next 专用：不超过 N 个新 Token 时直接走解码窗口读取（默认 64，0 关闭）。",
                    BasaltParameterControlKind.Integer, BasaltParameterScope.EngineOrModel, Min: 0, Step: 8),
                new("no-prompt-skip", "禁用提示词跳过（no-prompt-skip）", "DeepSeek 专用：禁用提示词跳过优化，逐层完整计算（更慢但数学等价）。",
                    BasaltParameterControlKind.TriBool, BasaltParameterScope.EngineOrModel)
            ]),
        new(
            Id: "drafting-routing",
            Title: "推测解码与路由微调",
            Description: "选择草稿引擎、后缀查找及有损加速路由选项（部分选项会改变输出）。",
            Scope: BasaltParameterScope.EngineOrModel,
            Parameters:
            [
                new("drafter", "草稿引擎（drafter）", "同时含 MTP 和 DFlash 2 的模型包（如 Qwen4-35B-A3B）选择草稿引擎。",
                    BasaltParameterControlKind.Choice, BasaltParameterScope.EngineOrModel,
                    Choices:
                    [
                        new("", "默认"),
                        new("dflash2", "DFlash 2（dflash2）"),
                        new("mtp", "MTP（mtp）")
                    ]),
                new("draft-vocab", "草稿评分词表（draft-vocab）", "Inkling 2 Mini 专用：DFlash 2 评分词表文件（none 使用全词表）。",
                    BasaltParameterControlKind.Text, BasaltParameterScope.EngineOrModel, Placeholder: "词表路径或 none"),
                new("draft-experts", "草稿专家数（draft-experts）", "DeepSeek 专用：每个草稿阶段保留的专家数（默认 32）。",
                    BasaltParameterControlKind.IntChoice, BasaltParameterScope.EngineOrModel,
                    Choices:
                    [
                        new("", "默认（32）"),
                        new("32", "32"),
                        new("64", "64"),
                        new("96", "96"),
                        new("128", "128"),
                        new("0", "全部（128，填 0）")
                    ]),
                new("suffix-draft", "后缀查找最小长度（suffix-draft）", "提示词后缀匹配最小重复 Token 数（默认 3，0 仅使用草稿模型）。",
                    BasaltParameterControlKind.Integer, BasaltParameterScope.EngineOrModel, Min: 0, Step: 1),
                new("mtp-max-t", "MTP 最大窗口宽度（mtp-max-t）", "Flash-Next 专用：限制 MTP 草稿窗口最大宽度（0 跟随 spec）。",
                    BasaltParameterControlKind.Integer, BasaltParameterScope.EngineOrModel, Min: 0, Step: 1),
                new("mtp-window", "MTP 注意力窗口（mtp-window）", "Flash-Next 专用：草稿模型仅关注最近 N 个 KV 单元（默认 32768，0 全部）。",
                    BasaltParameterControlKind.Integer, BasaltParameterScope.EngineOrModel, Min: 0, Step: 1024),
                new("relaxed-drafting", "放宽草稿接收（relaxed-drafting）", "Flash-Next 专用：放宽采样草稿接收概率阈值（会改变采样输出）。",
                    BasaltParameterControlKind.BoolOrNumber, BasaltParameterScope.EngineOrModel, Min: 0, Max: 1, Placeholder: "true 或 0–1 小数"),
                new("route-tail-skip", "跳过低排位专家（route-tail-skip）", "Flash-Next 专用：跳过排位不高于 R 的非显存专家（会改变输出）。",
                    BasaltParameterControlKind.BoolOrNumber, BasaltParameterScope.EngineOrModel, Min: 1, Max: 9, Placeholder: "true 或 1–9 整数"),
                new("route-prior", "显存专家偏置（route-prior）", "Flash-Next 专用：向显存内专家路由分数加偏置 LAMBDA（会改变输出）。",
                    BasaltParameterControlKind.BoolOrNumber, BasaltParameterScope.EngineOrModel, Min: 0, Max: 16, Placeholder: "true 或 0–16 数值")
            ]),
        new(
            Id: "session-cache-lifecycle",
            Title: "会话缓存、空闲回收与多媒体",
            Description: "管理检查点缓存、对话挂起、空闲卸载/休眠、语法约束及视频 Token 上限。",
            Scope: BasaltParameterScope.EngineOrModel,
            Parameters:
            [
                new("idle-unload", "空闲自动卸载秒数（idle-unload）", "空闲超过此秒数后自动卸载模型释放显存（0 或留空关闭）。",
                    BasaltParameterControlKind.Decimal, BasaltParameterScope.EngineOrModel, Min: 0, Step: 10),
                new("idle-sleep", "空闲自动休眠秒数（idle-sleep）", "空闲超过此秒数后进入休眠释放显存但保留内存（仅 Linux 支持）。",
                    BasaltParameterControlKind.Decimal, BasaltParameterScope.EngineOrModel, Min: 0, Step: 10),
                new("stall-seconds", "停滞重启超时秒数（stall-seconds）", "请求心跳停滞超过此秒数时重启卡死引擎（默认 60，0 永不超时）。",
                    BasaltParameterControlKind.Decimal, BasaltParameterScope.EngineOrModel, Min: 0, Step: 10),
                new("fit-max-tokens", "自动适配 max_tokens（fit-max-tokens）", "当请求 max_tokens 超出剩余上下文时自动截断适配而非报 400。",
                    BasaltParameterControlKind.TriBool, BasaltParameterScope.EngineOrModel),
                new("grammar", "结构化语法约束（grammar）", "引擎内对工具调用和 json_object/json_schema 执行语法约束（默认开启）。",
                    BasaltParameterControlKind.TriBool, BasaltParameterScope.EngineOrModel),
                new("video-max-tokens", "视频最大 Token（video-max-tokens）", "单段视频所有帧合计允许占用的最大图像 Token 数（64–262144，需开启视觉和 FFmpeg）。",
                    BasaltParameterControlKind.Integer, BasaltParameterScope.EngineOrModel, Min: 64, Max: 262144, Step: 512),
                new("prompt-cache", "对话检查点数量（prompt-cache）", "每个对话保留的检查点数量（默认 6，0 每次从头读取）。",
                    BasaltParameterControlKind.Integer, BasaltParameterScope.EngineOrModel, Min: 0, Step: 1),
                new("checkpoint-pool-mib", "检查点内存池上限（checkpoint-pool-mib）", "所有并发槽共享的锁页检查点内存池上限（MiB，默认 4096）。",
                    BasaltParameterControlKind.Integer, BasaltParameterScope.EngineOrModel, Min: 0, Step: 256),
                new("prompt-cache-every", "长提示词检查点步长（prompt-cache-every）", "Flash-Next 专用：每读取 N 个新 Token 额外打一次内存检查点（默认 16384，0 关闭）。",
                    BasaltParameterControlKind.Integer, BasaltParameterScope.EngineOrModel, Min: 0, Step: 1024),
                new("prompt-cache-root", "系统提示词检查点阈值（prompt-cache-root）", "系统提示词达到此 Token 数时在末尾打检查点（默认 2048，0 关闭）。",
                    BasaltParameterControlKind.Integer, BasaltParameterScope.EngineOrModel, Min: 0, Step: 256),
                new("turn-token", "轮次起始 Token ID（turn-token）", "标记对话轮次开始的 Token ID（默认 248045）。",
                    BasaltParameterControlKind.Integer, BasaltParameterScope.EngineOrModel, Min: 0, Step: 1),
                new("tail-role-token", "尾轮次保留 Token ID（tail-role-token）", "短尾轮次若以此 Token ID 开头，则保留其前方检查点（默认 -1 关闭）。",
                    BasaltParameterControlKind.Integer, BasaltParameterScope.EngineOrModel, Min: -1, Step: 1),
                new("conversation-cache-mib", "对话内存缓存预算（conversation-cache-mib）", "驻留挂起对话的内存缓存预算（MiB，0 关闭）。",
                    BasaltParameterControlKind.Integer, BasaltParameterScope.EngineOrModel, Min: 0, Step: 256),
                new("conversation-cache-slots", "对话缓存槽位数（conversation-cache-slots）", "内存缓存中最多挂起的对话数（默认 4）。",
                    BasaltParameterControlKind.Integer, BasaltParameterScope.EngineOrModel, Min: 0, Step: 1),
                new("conversation-cache-min-free-mib", "对话缓存空闲下限（conversation-cache-min-free-mib）", "挂起对话时要求保留的空闲物理内存下限（MiB，默认 2560）。",
                    BasaltParameterControlKind.Integer, BasaltParameterScope.EngineOrModel, Min: 0, Step: 256),
                new("conversation-cache-min-tokens", "对话缓存最小长度（conversation-cache-min-tokens）", "仅挂起长度不少于此 Token 数的对话（默认 0）。",
                    BasaltParameterControlKind.Integer, BasaltParameterScope.EngineOrModel, Min: 0, Step: 256),
                new("conversation-cache-eviction", "对话缓存淘汰策略（conversation-cache-eviction）", "内存紧张时的对话淘汰策略：lru 最久未用，value 按单位内存节省重算量最低优先淘汰。",
                    BasaltParameterControlKind.Choice, BasaltParameterScope.EngineOrModel,
                    Choices:
                    [
                        new("", "默认（lru）"),
                        new("lru", "最久未用（lru）"),
                        new("value", "按重算收益（value）")
                    ]),
                new("conversation-cache-disk-mib", "对话磁盘缓存预算（conversation-cache-disk-mib）", "挂起对话的磁盘缓存预算（MiB，0 关闭）。",
                    BasaltParameterControlKind.Integer, BasaltParameterScope.EngineOrModel, Min: 0, Step: 1024),
                new("conversation-cache-dir", "对话磁盘缓存目录（conversation-cache-dir）", "挂起对话磁盘缓存的自定义目录。",
                    BasaltParameterControlKind.Text, BasaltParameterScope.EngineOrModel, Placeholder: "磁盘缓存目录路径")
            ]),
        new(
            Id: "control-vectors-diagnostics",
            Title: "控制向量与引擎诊断",
            Description: "残差流控制向量、词表覆盖及性能追踪/评测诊断标志（日常运行通常留空）。",
            Scope: BasaltParameterScope.EngineOrModel,
            Parameters:
            [
                new("control-vector", "控制向量文件（control-vector）", "Flash-Next 专用：以 1.0 权重加载单个控制向量文件。",
                    BasaltParameterControlKind.Text, BasaltParameterScope.EngineOrModel, Placeholder: "GGUF 控制向量文件路径"),
                new("control-vector-scaled", "带权重控制向量（control-vector-scaled）", "Flash-Next 专用：加载带权重缩放的一个或多个控制向量。",
                    BasaltParameterControlKind.Text, BasaltParameterScope.EngineOrModel, Placeholder: "FILE:SCALE[,...]"),
                new("control-vector-layer-range", "控制向量层范围（control-vector-layer-range）", "Flash-Next 专用：控制向量生效的闭区间层范围。",
                    BasaltParameterControlKind.Text, BasaltParameterScope.EngineOrModel, Placeholder: "起始层 结束层，如 1 32"),
                new("cvec-mode", "控制向量模式（cvec-mode）", "Flash-Next 专用：控制向量作用方式（add 叠加，project 投影消去）。",
                    BasaltParameterControlKind.Choice, BasaltParameterScope.EngineOrModel,
                    Choices:
                    [
                        new("", "默认（add）"),
                        new("add", "叠加（add）"),
                        new("project", "投影消去（project）")
                    ]),
                new("cvec-dir", "控制向量方向（cvec-dir）", "Flash-Next 专用：逐层独立方向（per-layer）或统一使用指定层方向（single:L）。",
                    BasaltParameterControlKind.Text, BasaltParameterScope.EngineOrModel, Placeholder: "per-layer 或 single:L"),
                new("eos-ids", "自定义结束符 ID（eos-ids）", "覆盖模型包自带的结束符（EOS）Token ID。",
                    BasaltParameterControlKind.Text, BasaltParameterScope.EngineOrModel, Placeholder: "逗号分隔 Token ID"),
                new("image-pad-id", "图像占位 Token ID（image-pad-id）", "覆盖提示词中代表图片行的占位 Token ID。",
                    BasaltParameterControlKind.Integer, BasaltParameterScope.EngineOrModel, Min: 0, Step: 1),
                new("vision-external", "外部视觉编码（vision-external）", "接受外部 basalt-vision 进程传入的图像嵌入。",
                    BasaltParameterControlKind.TriBool, BasaltParameterScope.EngineOrModel),
                new("reproducible", "可复现模式（reproducible）", "使用固定代价模型替代实测耗时，提升基准测试与贪婪复现一致性。",
                    BasaltParameterControlKind.TriBool, BasaltParameterScope.EngineOrModel),
                new("profile", "阶段耗时剖析（profile）", "记录每个请求的 GPU 各阶段耗时（不适用于 A/B 测速）。",
                    BasaltParameterControlKind.TriBool, BasaltParameterScope.EngineOrModel),
                new("wait-stats", "宿主等待统计（wait-stats）", "输出解码循环中的宿主线程等待统计。",
                    BasaltParameterControlKind.TriBool, BasaltParameterScope.EngineOrModel),
                new("gap-warnings", "卡顿告警（gap-warnings）", "解码卡顿超过指定毫秒时打印原因告警。",
                    BasaltParameterControlKind.Text, BasaltParameterScope.EngineOrModel, Placeholder: "true、毫秒阈值（如 50）或 all"),
                new("trace-ring", "飞行记录追踪（trace-ring）", "启用内存飞行记录仪，保留最近 S 秒 Perfetto 追踪事件。",
                    BasaltParameterControlKind.Text, BasaltParameterScope.EngineOrModel, Placeholder: "true 或秒数（1–60）"),
                new("trace-dir", "追踪导出目录（trace-dir）", "追踪导出文件目录。",
                    BasaltParameterControlKind.Text, BasaltParameterScope.EngineOrModel, Placeholder: "默认 basalt-traces"),
                new("trace-gap-ms", "自动导出卡顿阈值（trace-gap-ms）", "解码卡顿达到此毫秒数时自动导出一次追踪（每分钟最多一次）。",
                    BasaltParameterControlKind.Integer, BasaltParameterScope.EngineOrModel, Min: 0, Step: 10),
                new("decode-timing", "解码耗时日志（decode-timing）", "每个请求输出一行解码耗时分解。",
                    BasaltParameterControlKind.TriBool, BasaltParameterScope.EngineOrModel),
                new("draft-log", "草稿窗口日志（draft-log）", "逐窗口记录推测解码宽度、接收率与耗时到文件。",
                    BasaltParameterControlKind.Text, BasaltParameterScope.EngineOrModel, Placeholder: "日志文件路径"),
                new("ppl-base", "KLD 基准文件（ppl-base）", "ppl= 困惑度/KLD 评测请求的基准文件。",
                    BasaltParameterControlKind.Text, BasaltParameterScope.EngineOrModel, Placeholder: "基准文件路径"),
                new("ppl-out", "评测输出文件（ppl-out）", "ppl= / score= 评测请求的输出文件路径。",
                    BasaltParameterControlKind.Text, BasaltParameterScope.EngineOrModel, Placeholder: "输出文件路径")
            ])
    ];

    public static IReadOnlyList<BasaltParameterGroupSpec> ServerGroups { get; } =
    [
        new(
            Id: "server-runtime",
            Title: "服务与会话控制",
            Description: "作用于整个 Basalt 托管实例的加载策略、请求上限与扩展功能开关。",
            Scope: BasaltParameterScope.Server,
            Parameters:
            [
                new("lazy", "延迟加载（lazy）", "启动时不立即加载模型，收到首个推理请求时再加载。",
                    BasaltParameterControlKind.TriBool, BasaltParameterScope.Server),
                new("model-cache-mib", "多模型休眠缓存（model-cache-mib）", "多模型切换时在内存中休眠驻留模型的总预算（MiB；仅 Linux 支持，Windows 会拒绝）。",
                    BasaltParameterControlKind.Integer, BasaltParameterScope.Server, Min: 0, Step: 512),
                new("max-payload-mib", "最大请求体（max-payload-mib）", "服务端允许读取的最大请求体体积（MiB，默认 256，超出返回 413）。",
                    BasaltParameterControlKind.Integer, BasaltParameterScope.Server, Min: 1, Step: 16),
                new("gbnf-grammar", "允许自定义 GBNF（gbnf-grammar）", "开启后允许请求附带自定义 GBNF grammar 或 grammar_schema 约束输出。",
                    BasaltParameterControlKind.Choice, BasaltParameterScope.Server,
                    Choices:
                    [
                        new("", "默认（off）"),
                        new("on", "开启（on）"),
                        new("off", "关闭（off）")
                    ]),
                new("more-samplers", "允许扩展采样器（more-samplers）", "开启后允许请求启用 tfs、typical、top_a、xtc_*、dynatemp_*、smoothing_* 扩展采样器。",
                    BasaltParameterControlKind.Choice, BasaltParameterScope.Server,
                    Choices:
                    [
                        new("", "默认（off）"),
                        new("on", "开启（on）"),
                        new("off", "关闭（off）")
                    ]),
                new("session-headers", "优先会话请求头（session-headers）", "优先用于提取会话 ID 的 HTTP 请求头列表（排在内置头之前）。",
                    BasaltParameterControlKind.Text, BasaltParameterScope.Server, Placeholder: "逗号分隔请求头名称"),
                new("force-call-on-reopen", "重开思考时强制工具调用（force-call-on-reopen）", "提供工具时若模型再次打开思考块且尚未输出正文，强制结束思考并调用工具。",
                    BasaltParameterControlKind.TriBool, BasaltParameterScope.Server)
            ]),
        new(
            Id: "server-extra-samplers",
            Title: "扩展采样默认（需开启 more-samplers）",
            Description: "为未显式指定参数的请求提供扩展采样默认值；通常需要 top_k 在 1–64。",
            Scope: BasaltParameterScope.Server,
            Parameters:
            [
                new("tfs", "TFS（tfs）", "Tail-Free Sampling 阈值（0 或 1 关闭，需 top_k 在 1–64）。",
                    BasaltParameterControlKind.Decimal, BasaltParameterScope.Server, Min: 0, Max: 1, Step: 0.05),
                new("typical", "Typical（typical）", "Locally Typical Sampling 阈值（0 或 1 关闭）。",
                    BasaltParameterControlKind.Decimal, BasaltParameterScope.Server, Min: 0, Max: 1, Step: 0.05),
                new("top-a", "Top-A（top-a）", "Top-A 截断系数（0 关闭）。",
                    BasaltParameterControlKind.Decimal, BasaltParameterScope.Server, Min: 0, Max: 1, Step: 0.05),
                new("xtc-threshold", "XTC 阈值（xtc-threshold）", "XTC 触发概率阈值（0–0.5）。",
                    BasaltParameterControlKind.Decimal, BasaltParameterScope.Server, Min: 0, Max: 0.5, Step: 0.05),
                new("xtc-probability", "XTC 概率（xtc-probability）", "XTC 随机剔除高概率候选的概率（0–1）。",
                    BasaltParameterControlKind.Decimal, BasaltParameterScope.Server, Min: 0, Max: 1, Step: 0.05),
                new("dynatemp-min", "动态温度下限（dynatemp-min）", "动态温度下限（与上限相等时关闭）。",
                    BasaltParameterControlKind.Decimal, BasaltParameterScope.Server, Min: 0, Step: 0.05),
                new("dynatemp-max", "动态温度上限（dynatemp-max）", "动态温度上限。",
                    BasaltParameterControlKind.Decimal, BasaltParameterScope.Server, Min: 0, Step: 0.05),
                new("dynatemp-exponent", "动态温度指数（dynatemp-exponent）", "动态温度熵映射指数。",
                    BasaltParameterControlKind.Decimal, BasaltParameterScope.Server, Min: 0, Step: 0.1),
                new("smoothing-factor", "平滑因子（smoothing-factor）", "二次/三次平滑因子（0 关闭）。",
                    BasaltParameterControlKind.Decimal, BasaltParameterScope.Server, Min: 0, Step: 0.05),
                new("smoothing-curve", "平滑曲线（smoothing-curve）", "平滑曲线形状参数（默认 1）。",
                    BasaltParameterControlKind.Decimal, BasaltParameterScope.Server, Step: 0.1)
            ]),
        new(
            Id: "server-pricing-tokenizer",
            Title: "本地单价与分词器",
            Description: "仅供 Basalt 内部统计使用的单价参考以及自定义分词器目录。",
            Scope: BasaltParameterScope.Server,
            Parameters:
            [
                new("cost-in", "输入单价（cost-in）", "Basalt 内部统计用的输入单价（USD / 百万 Token，默认 0）。",
                    BasaltParameterControlKind.Decimal, BasaltParameterScope.Server, Min: 0, Step: 0.1),
                new("cost-out", "输出单价（cost-out）", "Basalt 内部统计用的输出单价（USD / 百万 Token，默认 0）。",
                    BasaltParameterControlKind.Decimal, BasaltParameterScope.Server, Min: 0, Step: 0.1),
                new("cost-cache-write", "缓存写入单价（cost-cache-write）", "缓存写入单价（USD / 百万 Token，默认跟随 cost-in）。",
                    BasaltParameterControlKind.Decimal, BasaltParameterScope.Server, Min: 0, Step: 0.1),
                new("cost-cache-hit", "缓存命中单价（cost-cache-hit）", "缓存命中单价（USD / 百万 Token，默认跟随 cost-in）。",
                    BasaltParameterControlKind.Decimal, BasaltParameterScope.Server, Min: 0, Step: 0.1),
                new("tokenizer", "分词器目录（tokenizer）", "分词器目录路径（默认 pack/full/tokenizer）。",
                    BasaltParameterControlKind.Text, BasaltParameterScope.Server, Placeholder: "默认 pack/full/tokenizer")
            ])
    ];
}

public static class BasaltParameterValueCodec
{
    public static string? FindPropertyKey(JsonObject obj, string key)
        => obj.Select(pair => pair.Key)
            .FirstOrDefault(existing => string.Equals(existing, key, StringComparison.OrdinalIgnoreCase));

    public static JsonNode? FindPropertyValue(JsonObject obj, string key)
        => FindPropertyKey(obj, key) is { } existing ? obj[existing] : null;

    public static void RemoveProperty(JsonObject obj, string key)
    {
        var keys = obj.Select(pair => pair.Key)
            .Where(existing => string.Equals(existing, key, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        foreach (var existing in keys) obj.Remove(existing);
    }

    public static void SetProperty(JsonObject obj, string canonicalKey, JsonNode value)
    {
        RemoveProperty(obj, canonicalKey);
        obj[canonicalKey] = value;
    }

    public static string FormatAsText(JsonNode? node)
    {
        if (node is null) return "";
        if (node is JsonValue value)
        {
            if (value.TryGetValue<string>(out var text)) return text;
            return value.ToJsonString();
        }
        return node.ToJsonString();
    }

    public static bool TryReadInt(JsonNode? node, out int value)
    {
        value = 0;
        if (node is not JsonValue scalar) return false;
        if (scalar.TryGetValue<int>(out value)) return true;
        return scalar.TryGetValue<string>(out var text) &&
            int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }

    public static bool TryReadDouble(JsonNode? node, out double value)
    {
        value = double.NaN;
        if (node is not JsonValue scalar) return false;
        if (scalar.TryGetValue<double>(out var number) && double.IsFinite(number))
        {
            value = number;
            return true;
        }
        if (scalar.TryGetValue<int>(out var integer))
        {
            value = integer;
            return true;
        }
        return scalar.TryGetValue<string>(out var text) &&
            double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value) &&
            double.IsFinite(value);
    }

    public static string FormatTriBool(JsonNode? node)
    {
        if (node is null) return "";
        if (node is JsonValue scalar)
        {
            if (scalar.TryGetValue<bool>(out var flag)) return flag ? "true" : "false";
            if (scalar.TryGetValue<string>(out var text))
            {
                var trimmed = text.Trim();
                if (trimmed.Equals("true", StringComparison.OrdinalIgnoreCase)) return "true";
                if (trimmed.Equals("false", StringComparison.OrdinalIgnoreCase)) return "false";
                return trimmed;
            }
            return scalar.ToJsonString();
        }
        return node.ToJsonString();
    }

    public static bool TryBuildJsonNode(
        BasaltParameterSpec spec,
        string sectionName,
        string? textValue,
        double numberValue,
        out JsonNode? result,
        out string? errorMessage)
    {
        result = null;
        errorMessage = null;

        switch (spec.Kind)
        {
            case BasaltParameterControlKind.Integer:
                if (double.IsNaN(numberValue)) return true;
                if (!double.IsInteger(numberValue) || numberValue < int.MinValue || numberValue > int.MaxValue)
                {
                    errorMessage = $"配置参数 {sectionName}.{spec.Key} 无效：应为整数。";
                    return false;
                }
                if ((spec.Min.HasValue && numberValue < spec.Min.Value) ||
                    (spec.Max.HasValue && numberValue > spec.Max.Value))
                {
                    errorMessage = RangeError(sectionName, spec, isInteger: true);
                    return false;
                }
                result = JsonValue.Create(checked((int)numberValue));
                return true;

            case BasaltParameterControlKind.Decimal:
                if (double.IsNaN(numberValue)) return true;
                if (!double.IsFinite(numberValue))
                {
                    errorMessage = $"配置参数 {sectionName}.{spec.Key} 无效：应为有限数字。";
                    return false;
                }
                if ((spec.Min.HasValue && numberValue < spec.Min.Value) ||
                    (spec.Max.HasValue && numberValue > spec.Max.Value))
                {
                    errorMessage = RangeError(sectionName, spec, isInteger: false);
                    return false;
                }
                result = JsonValue.Create(numberValue);
                return true;

            case BasaltParameterControlKind.Choice:
            {
                var trimmed = (textValue ?? "").Trim();
                if (trimmed.Length == 0) return true;
                if (IsFlagLike(trimmed))
                {
                    errorMessage = $"配置参数 {sectionName}.{spec.Key} 无效：不能以 -- 开头。";
                    return false;
                }
                result = JsonValue.Create(trimmed);
                return true;
            }

            case BasaltParameterControlKind.IntChoice:
            {
                var trimmed = (textValue ?? "").Trim();
                if (trimmed.Length == 0) return true;
                if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var intChoice))
                {
                    result = JsonValue.Create(intChoice);
                    return true;
                }
                if (IsFlagLike(trimmed))
                {
                    errorMessage = $"配置参数 {sectionName}.{spec.Key} 无效：不能以 -- 开头。";
                    return false;
                }
                result = JsonValue.Create(trimmed);
                return true;
            }

            case BasaltParameterControlKind.TriBool:
            {
                var trimmed = (textValue ?? "").Trim();
                if (trimmed.Length == 0) return true;
                if (trimmed.Equals("true", StringComparison.OrdinalIgnoreCase))
                {
                    result = JsonValue.Create(true);
                    return true;
                }
                if (trimmed.Equals("false", StringComparison.OrdinalIgnoreCase))
                {
                    result = JsonValue.Create(false);
                    return true;
                }
                errorMessage = $"配置参数 {sectionName}.{spec.Key} 无效：应为 true 或 false。";
                return false;
            }

            case BasaltParameterControlKind.Text:
            {
                var trimmed = (textValue ?? "").Trim();
                if (trimmed.Length == 0) return true;
                if (IsFlagLike(trimmed))
                {
                    errorMessage = $"配置参数 {sectionName}.{spec.Key} 无效：不能以 -- 开头。";
                    return false;
                }
                result = JsonValue.Create(trimmed);
                return true;
            }

            case BasaltParameterControlKind.AutoOrInt:
            {
                var trimmed = (textValue ?? "").Trim();
                if (trimmed.Length == 0) return true;
                if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
                {
                    if ((spec.Min.HasValue && parsed < spec.Min.Value) ||
                        (spec.Max.HasValue && parsed > spec.Max.Value))
                    {
                        errorMessage = RangeError(sectionName, spec, isInteger: true);
                        return false;
                    }
                    result = JsonValue.Create(parsed);
                    return true;
                }
                if (IsFlagLike(trimmed))
                {
                    errorMessage = $"配置参数 {sectionName}.{spec.Key} 无效：不能以 -- 开头。";
                    return false;
                }
                result = JsonValue.Create(trimmed);
                return true;
            }

            case BasaltParameterControlKind.BoolOrNumber:
            {
                var trimmed = (textValue ?? "").Trim();
                if (trimmed.Length == 0) return true;
                if (trimmed.Equals("true", StringComparison.OrdinalIgnoreCase))
                {
                    result = JsonValue.Create(true);
                    return true;
                }
                if (trimmed.Equals("false", StringComparison.OrdinalIgnoreCase))
                {
                    result = JsonValue.Create(false);
                    return true;
                }
                if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var intVal))
                {
                    if ((spec.Min.HasValue && intVal < spec.Min.Value) ||
                        (spec.Max.HasValue && intVal > spec.Max.Value))
                    {
                        errorMessage = RangeError(sectionName, spec, isInteger: false);
                        return false;
                    }
                    result = JsonValue.Create(intVal);
                    return true;
                }
                if (double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var doubleVal) &&
                    double.IsFinite(doubleVal))
                {
                    if ((spec.Min.HasValue && doubleVal < spec.Min.Value) ||
                        (spec.Max.HasValue && doubleVal > spec.Max.Value))
                    {
                        errorMessage = RangeError(sectionName, spec, isInteger: false);
                        return false;
                    }
                    result = JsonValue.Create(doubleVal);
                    return true;
                }
                if (IsFlagLike(trimmed))
                {
                    errorMessage = $"配置参数 {sectionName}.{spec.Key} 无效：不能以 -- 开头。";
                    return false;
                }
                result = JsonValue.Create(trimmed);
                return true;
            }

            case BasaltParameterControlKind.GpuShare:
            {
                var trimmed = (textValue ?? "").Trim();
                if (trimmed.Length == 0) return true;
                if (trimmed.StartsWith('['))
                {
                    try
                    {
                        if (JsonNode.Parse(trimmed) is JsonArray array)
                        {
                            result = array;
                            return true;
                        }
                    }
                    catch (JsonException) { }
                    errorMessage = $"配置参数 {sectionName}.{spec.Key} 无效：JSON 数组格式错误。";
                    return false;
                }
                if (IsFlagLike(trimmed))
                {
                    errorMessage = $"配置参数 {sectionName}.{spec.Key} 无效：不能以 -- 开头。";
                    return false;
                }
                result = JsonValue.Create(trimmed);
                return true;
            }

            default:
                errorMessage = $"配置参数 {sectionName}.{spec.Key} 类型不受支持。";
                return false;
        }
    }

    private static bool IsFlagLike(string text)
        => text.StartsWith("--", StringComparison.Ordinal);

    private static string RangeError(string sectionName, BasaltParameterSpec spec, bool isInteger)
    {
        var typeText = isInteger ? "整数" : "数字";
        if (spec.Min.HasValue && spec.Max.HasValue)
            return $"配置参数 {sectionName}.{spec.Key} 无效：应为 {spec.Min.Value.ToString(CultureInfo.InvariantCulture)}–{spec.Max.Value.ToString(CultureInfo.InvariantCulture)} 的{typeText}。";
        if (spec.Min.HasValue)
            return $"配置参数 {sectionName}.{spec.Key} 无效：应为不小于 {spec.Min.Value.ToString(CultureInfo.InvariantCulture)} 的{typeText}。";
        return $"配置参数 {sectionName}.{spec.Key} 无效：应为不大于 {spec.Max!.Value.ToString(CultureInfo.InvariantCulture)} 的{typeText}。";
    }
}
