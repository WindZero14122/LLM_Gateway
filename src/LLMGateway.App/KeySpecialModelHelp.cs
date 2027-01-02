namespace LLMGateway.App;

internal static class KeySpecialModelHelp
{
    internal static string TextRequests(string apiBaseUrl) => $$$$$"""
        Base URL: {{{{{apiBaseUrl.TrimEnd('/')}}}}}
        Authorization: Bearer <LOCAL_API_KEY>
        对有 JSON 请求体的 POST 加：Content-Type: application/json
        路径相对于 Base URL。将 <MODEL_ID> 替换为供应商模型卡片中“复制ID”提供的客户端调用 ID。模型必须已添加、开启并对下游开放。可用任意已启用的 Local API Key；请选择模型支持的协议。

        已公开、可用的模型：GET /models（无请求体）
        Codex 专用模型目录：GET /models/codex（无请求体）

        OpenAI Chat Completions：POST /chat/completions
        {"model":"<MODEL_ID>","messages":[{"role":"user","content":"你好"}]}

        OpenAI Responses：POST /responses
        {"model":"<MODEL_ID>","input":"你好"}

        Anthropic Messages：POST /messages
        {"model":"<MODEL_ID>","max_tokens":256,"messages":[{"role":"user","content":"你好"}]}
        两个 Anthropic 接口也可用 x-api-key: <LOCAL_API_KEY> 代替 Authorization；SDK 可发送 anthropic-version: 2023-06-01。若 SDK 会自行添加 /v1，请将上方 Base URL 的末尾 /v1 去掉。

        Anthropic 预估输入 token 数：POST /messages/count_tokens
        {"model":"<MODEL_ID>","messages":[{"role":"user","content":"你好"}]}

        System One 判断／决策：POST /systemone
        {"model":"<MODEL_ID>","state":{"data":"示例文本"},"questions":{"relevant":{"type":"choice","criteria":{"yes":"相关","no":"不相关"}}}}

        普通 API Key 供应商（先在模型编辑页选对应专用协议）：
        向量嵌入：POST /embeddings
        {"model":"<MODEL_ID>","input":["文本示例"]}
        重排：POST /rerank
        {"model":"<MODEL_ID>","query":"查询","documents":["文档甲","文档乙"],"top_n":1}
        """;

    internal static string SearchAndUsageRequests(string apiBaseUrl) => $$"""
        Base URL: {{apiBaseUrl.TrimEnd('/')}}
        Authorization: Bearer <LOCAL_API_KEY>
        路径相对于 Base URL。搜索前请开启搜索中转并配置至少一个可用搜索源。
        只有下方 /search/messages 也可用 x-api-key: <LOCAL_API_KEY> 代替 Authorization。
        对有 JSON 请求体的 POST 加：Content-Type: application/json

        关键词搜索（无请求体）：GET /search?q=WinUI%20layout&count=5
        关键词搜索（JSON）：POST /search
        {"query":"WinUI layout","max_results":5}

        Anthropic Messages 形状的搜索：POST /search/messages
        {"model":"llm-gateway-search","messages":[{"role":"user","content":"Perform a web search for the query: WinUI layout"}]}

        网关汇总用量：GET /usage/summary（无请求体）
        按天统计用量：GET /usage/groups?groupBy=day（无请求体）
        也可按 provider、providerModel 或 exposedModel 分组。用量是网关汇总，不是当前 Key 单独的账单。
        """;

    internal static string BailianWireRequests(string apiBaseUrl)
    {
        var root = apiBaseUrl.TrimEnd('/');
        if (root.EndsWith("/v1", StringComparison.Ordinal)) root = root[..^3];
        return $"网关服务地址（不含 /v1）：{root}\n" + """
            将原百炼请求的地址换成上面的网关地址，使用网关生成的 Local API Key，保留以下明确支持的百炼接口和报文格式。这些不是 /v1/media 包装接口，不做协议转换。
            Authorization: Bearer <LOCAL_API_KEY>
            Content-Type: application/json
            可用任意已启用的 Local API Key，无需按 Key 单独配置。
            文本向量和重排使用网关显式暴露的模型 ID，并确认对应模型已启用；原协议媒体填写供应商下已添加并启用的百炼原生模型 ID。不要用模型显示名称；示例不代表已开通。

            OpenAI 兼容文本向量（已配置对应兼容模型）：POST /v1/embeddings
            {"model":"<EXACT_MODEL_ID>","input":["文本示例"]}

            百炼兼容文本向量（百炼原路径）：POST /compatible-mode/v1/embeddings
            {"model":"<EXACT_MODEL_ID>","input":"文本示例","encoding_format":"float"}

            百炼兼容文本重排（百炼原路径）：POST /compatible-api/v1/reranks
            {"model":"<EXACT_MODEL_ID>","query":"查询","documents":["文档甲","文档乙"],"top_n":1}

            以下百炼媒体示例的 model 要与已配置并开启的百炼原生模型 ID 一致。以下 POST 还需包含 X-LLMGateway-Allow-Cloud-Processing: true。
            该请求头表示允许将素材发给供应商。调用可能产生费用，不要给不受信任的客户端提供 Key。

            ASR：POST /api/v1/services/aigc/multimodal-generation/generation
            {"model":"qwen-audio-3.0-asr-flash","input":{"messages":[{"role":"user","content":[{"type":"input_audio","input_audio":{"data":"data:audio/wav;base64,<WAV_BASE64>"}}]}]},"parameters":{"format":"wav","sample_rate":16000}}
            只支持内联 WAV，16 kHz、单声道、16 位 PCM，最长 5 分钟且不超过 10 MiB。

            TTS：POST /api/v1/services/audio/tts/SpeechSynthesizer
            {"model":"qwen-audio-3.0-tts-plus","input":{"text":"你好","voice":"<VOICE>","format":"wav"}}
            保留百炼原始 JSON 和音频链接，不返回音频文件本体。

            生成图片：POST /api/v1/services/aigc/multimodal-generation/generation
            {"model":"wan2.7-image","input":{"messages":[{"role":"user","content":[{"text":"一片星空"}]}]},"parameters":{"size":"1024*1024","n":1}}

            提交视频：POST /api/v1/services/aigc/video-generation/video-synthesis
            另加请求头 X-DashScope-Async: enable
            {"model":"wan3.0-video","input":{"prompt":"星空缓慢移动"},"parameters":{"resolution":"720P","ratio":"16:9","duration":5}}

            查询视频：GET /api/v1/tasks/<TASK_ID_FROM_SUBMIT>
            用同一个 Local API Key 查询任务。提交超时或没收到任务 ID 时，不要自动重试，避免重复提交。网关重启后可能无法再查询旧任务。
            """;
    }

    internal static string NativeMediaRequests(string apiBaseUrl) => $$"""
        Base URL: {{apiBaseUrl.TrimEnd('/')}}
        每次请求都包含：
        Authorization: Bearer <LOCAL_API_KEY>
        Content-Type: application/json
        以下路径相对于 Base URL；请勿再拼接 /v1。
        将 <PROVIDER_ID> 替换为已配置并启用的百炼 Token Plan 供应商 ID；不要用显示名称。转写需要已启用的转写模型。语音合成、图像和视频未添加对应模型时，仍可用该供应商的内置默认模型；已有对应配置时按其状态处理。
        allow_cloud_processing 表示同意发送素材给供应商，调用可能产生费用。

        ASR 转写：POST /media/transcriptions
        {"provider_id":"<PROVIDER_ID>","audio_wav_base64":"<WAV_BASE64>","allow_cloud_processing":true}

        TTS 合成：POST /media/speech
        {"provider_id":"<PROVIDER_ID>","text":"你好","voice":"<VOICE>","format":"wav","allow_cloud_processing":true}

        图片：POST /media/images
        {"provider_id":"<PROVIDER_ID>","prompt":"一片星空","aspect_ratio":"1:1","allow_cloud_processing":true}

        视频提交：POST /media/videos
        {"provider_id":"<PROVIDER_ID>","prompt":"星空缓慢移动","aspect_ratio":"16:9","allow_cloud_processing":true}
        取得返回的 job_id 后，用同一个 Local API Key 查询，不要重复提交。
        视频查询：POST /media/videos/status
        {"job_id":"<JOB_ID_FROM_SUBMIT>"}

        普通 API Key 供应商（模型编辑页先选专用协议；使用模型卡片中的调用 ID）：
        图片：POST /images/generations
        {"model":"<MODEL_ID>","prompt":"一片星空"}
        语音合成：POST /audio/speech
        {"model":"<MODEL_ID>","input":"你好","voice":"<VOICE>","response_format":"wav"}
        语音识别：POST /audio/transcriptions，发送 multipart/form-data 的 model 和 file，不要使用 JSON。
        兼容视频提交：POST /videos
        {"model":"<MODEL_ID>","prompt":"星空缓缓移动"}
        查询：GET /videos/<ID>；完成后取回：GET /videos/<ID>/content。用同一个 Local API Key。
        普通媒体接口会将请求发送到所选供应商，可能产生费用。视频不自动重试；网关重启后旧任务不可继续查询。

        另可在模型编辑页选择百炼按量、小米 MiMo 的专用协议：
        百炼原生图片：POST /bailian/images
        百炼原生 TTS（Qwen3-TTS 系列）：POST /bailian/audio/speech
        百炼原生 TTS（Qwen-Audio-3.0-TTS 系列）：POST /bailian/audio3/speech
        百炼原生 TTS（Qwen-Audio-4-TTS 系列）：POST /bailian/audio4/speech
        百炼原生 ASR（Qwen3-ASR 系列）：POST /bailian/audio/transcriptions
        百炼原生 ASR（Qwen-Audio-3.0-ASR 系列）：POST /bailian/audio3/transcriptions
        百炼原生 ASR（Qwen-Audio-4-ASR 系列）：POST /bailian/audio4/transcriptions
        百炼原生视频：POST /bailian/videos；查询 GET /bailian/videos/<ID>。
        百炼原生媒体 POST 加 X-LLMGateway-Allow-Cloud-Processing: true；提交视频还须加 X-DashScope-Async: enable。
        小米 MiMo TTS：POST /mimo/audio/speech
        小米 MiMo ASR：POST /mimo/audio/transcriptions
        小米 MiMo 语音 POST 也须加 X-LLMGateway-Allow-Cloud-Processing: true。
        以上入口使用供应商原生 JSON 格式，只把 model 替换为模型卡片中的调用 ID。
        """;
}
