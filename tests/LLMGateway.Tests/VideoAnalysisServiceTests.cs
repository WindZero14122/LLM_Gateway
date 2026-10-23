using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Server;
using LLMGateway.Server.Mcp;
using LLMGateway.Server.Testing;

namespace LLMGateway.Tests;

public sealed class VideoAnalysisServiceTests
{
    [Fact]
    public void VideoMediaInput_AcceptsBoundedDataUrlAndKeepsExactMime()
    {
        var bytes = new byte[] { 0, 1, 2, 3, 254, 255 };
        var input = VideoMediaInput.Parse("data:video/mp4;base64," + Convert.ToBase64String(bytes));

        Assert.Equal("video/mp4", input.MimeType);
        Assert.Equal(bytes.Length, input.InlineBytes);
        Assert.StartsWith("data:video/mp4;base64,", input.Url, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("http://example.com/video.mp4", null)]
    [InlineData("https://localhost/video.mp4", null)]
    [InlineData("https://127.0.0.1/video.mp4", null)]
    [InlineData("https://192.168.1.10/video.mp4", null)]
    [InlineData("https://video.example.com/no-extension", null)]
    [InlineData("https://video.example.com/video.mp4", "application/octet-stream")]
    [InlineData("https://user:password@video.example.com/video.mp4", null)]
    public void VideoMediaInput_RejectsUnsafeOrUnspecifiedRemoteInputs(string url, string? mimeType)
        => Assert.Throws<ArgumentException>(() => VideoMediaInput.Parse(url, mimeType));

    [Fact]
    public void VideoMediaInput_AcceptsHttpsWithExplicitAllowedMime()
    {
        var input = VideoMediaInput.Parse("https://media.example.com/download?id=12", "video/webm");

        Assert.Equal("https://media.example.com/download?id=12", input.Url);
        Assert.Equal("video/webm", input.MimeType);
        Assert.Null(input.InlineBytes);
    }

    [Fact]
    public void VideoMediaInput_RejectsMimeMismatchAndMalformedDataUrls()
    {
        Assert.Throws<ArgumentException>(() => VideoMediaInput.Parse("data:video/mp4;base64,AQID", "video/webm"));
        Assert.Throws<ArgumentException>(() => VideoMediaInput.Parse("data:video/mp4;base64,not base64"));
        Assert.Throws<ArgumentException>(() => VideoMediaInput.Parse("data:video/mp4;base64,"));
        Assert.Throws<ArgumentException>(() => VideoMediaInput.Parse("data:video/mp4,AQID"));
    }

    [Fact]
    public void VideoMediaInput_EnforcesInlineByteLimit()
    {
        var bytes = new byte[VideoMediaInput.MaxInlineBytes + 1];
        var dataUrl = "data:video/mp4;base64," + Convert.ToBase64String(bytes);

        var exception = Assert.Throws<ArgumentException>(() => VideoMediaInput.Parse(dataUrl));
        Assert.Equal("video_too_large", exception.Message);
    }

    [Fact]
    public void DetailedBodyLogger_RedactsInlineVideoPayloads()
    {
        const string payload = "AQIDBA==";
        var input = "{\"video_url\":{\"url\":\"data:video/mp4;base64," + payload + "\"}}";

        var redacted = DetailedBodyLogger.RedactVideoDataUrls(input);

        Assert.Contains("[redacted video data URL]", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain(payload, redacted, StringComparison.Ordinal);
        Assert.Contains("[redacted video data URL]", DetailedBodyLogger.RedactVideoDataUrls("{\"video_url\":{\"url\":\"data:;base64," + payload + "\"}}"), StringComparison.Ordinal);
        Assert.Contains("data:image/png;base64,", DetailedBodyLogger.RedactVideoDataUrls("{\"url\":\"data:image/png;base64," + payload + "\"}"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData((int)VideoAnalysisProtocolProfile.Generic, false, false)]
    [InlineData((int)VideoAnalysisProtocolProfile.Gemini, true, false)]
    [InlineData((int)VideoAnalysisProtocolProfile.QwenOmni, true, true)]
    public void RequestBuilder_UsesOnlySelectedProtocolProfileFields(
        int profileValue,
        bool hasJsonFormat,
        bool hasQwenFields)
    {
        var profile = (VideoAnalysisProtocolProfile)profileValue;
        var input = VideoMediaInput.Parse("https://media.example.com/video.mp4");
        var json = VideoAnalysisRequestBuilder.Build("public-model", input, "Focus on scene changes.", profile);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        Assert.Equal("public-model", root.GetProperty("model").GetString());
        Assert.False(root.GetProperty("stream").GetBoolean());
        Assert.Equal(hasJsonFormat, root.TryGetProperty("response_format", out _));
        Assert.Equal(hasQwenFields, root.TryGetProperty("modalities", out _));
        Assert.Equal(hasQwenFields, root.TryGetProperty("reasoning_effort", out _));
        var content = root.GetProperty("messages")[0].GetProperty("content");
        Assert.Contains(content.EnumerateArray(), part => part.GetProperty("type").GetString() == "video_url");
        Assert.Contains("Focus on scene changes.", content[0].GetProperty("text").GetString());
    }

    [Fact]
    public void ResolveProfile_UsesProviderKindAndExactUpstreamModelId()
    {
        var catalog = new GatewayCatalog();
        var gemini = new Provider("gemini", "Gemini OAuth", "", ProviderKind.AntigravityOAuth);
        var qwen = new Provider("qwen", "Aliyun", "https://dashscope.aliyuncs.com/compatible-mode/v1");
        var other = new Provider("other", "Other", "https://api.example.com/v1");
        catalog.ReplaceAll(
            [gemini, qwen, other],
            [
                new ProviderModel("gemini-model", gemini.Id, "gemini-3.8-flash"),
                new ProviderModel("qwen-model", qwen.Id, "qwen3.8-omni-flash"),
                new ProviderModel("other-model", other.Id, "qwen3.8-omni-flash"),
                new ProviderModel("claude-model", gemini.Id, "claude-sonnet-4-6")
            ],
            [
                ExposedModel.Direct("gemini-public", "Gemini", new DirectModelMapping("gemini-model")),
                ExposedModel.Direct("qwen-public", "Qwen", new DirectModelMapping("qwen-model")),
                ExposedModel.Direct("other-public", "Other", new DirectModelMapping("other-model")),
                ExposedModel.Direct("claude-public", "Claude", new DirectModelMapping("claude-model")),
                ExposedModel.Race("race", "Race", new RaceModelConfig(new RaceModelMember("qwen-model")))
            ]);

        Assert.Equal(VideoAnalysisProtocolProfile.Gemini,
            VideoAnalysisRequestBuilder.ResolveProfile(catalog.FindEnabledByPublicModelId("gemini-public")!, catalog));
        Assert.Equal(VideoAnalysisProtocolProfile.QwenOmni,
            VideoAnalysisRequestBuilder.ResolveProfile(catalog.FindEnabledByPublicModelId("qwen-public")!, catalog));
        Assert.Equal(VideoAnalysisProtocolProfile.Generic,
            VideoAnalysisRequestBuilder.ResolveProfile(catalog.FindEnabledByPublicModelId("other-public")!, catalog));
        Assert.Throws<InvalidOperationException>(() =>
            VideoAnalysisRequestBuilder.ResolveProfile(catalog.FindEnabledByPublicModelId("claude-public")!, catalog));
        Assert.Throws<InvalidOperationException>(() =>
            VideoAnalysisRequestBuilder.ResolveProfile(catalog.FindEnabledByPublicModelId("race")!, catalog));
    }

    [Fact]
    public void QwenRequestBuilder_UsesDocumentedVideoDataUriAndOmniTextOutput()
    {
        var media = VideoMediaInput.Parse("data:video/mp4;base64,AQID");
        using var document = JsonDocument.Parse(VideoAnalysisRequestBuilder.Build(
            "qwen-public", media, null, VideoAnalysisProtocolProfile.QwenOmni));
        var root = document.RootElement;
        var videoUrl = root.GetProperty("messages")[0].GetProperty("content")[1]
            .GetProperty("video_url").GetProperty("url").GetString();

        Assert.Equal("data:;base64,AQID", videoUrl);
        Assert.Equal("none", root.GetProperty("reasoning_effort").GetString());
        Assert.Equal("text", root.GetProperty("modalities")[0].GetString());
        Assert.Equal("json_object", root.GetProperty("response_format").GetProperty("type").GetString());
    }

    [Fact]
    public void ModelVideoProbe_UsesQwenOmniDataUriAndTextOutputProfile()
    {
        var provider = new Provider("qwen", "Aliyun", "https://dashscope.aliyuncs.com/compatible-mode/v1");
        var model = new ProviderModel("qwen-model", provider.Id, "qwen3.8-omni-flash");
        using var document = JsonDocument.Parse(ModelTestService.BuildVideoTestRequest(provider, model));
        var root = document.RootElement;
        var videoUrl = root.GetProperty("messages")[0].GetProperty("content")[1]
            .GetProperty("video_url").GetProperty("url").GetString();

        Assert.StartsWith("data:;base64,", videoUrl, StringComparison.Ordinal);
        Assert.Equal("none", root.GetProperty("reasoning_effort").GetString());
        Assert.Equal("text", root.GetProperty("modalities")[0].GetString());
    }

    [Fact]
    public void ModelVideoProbe_DoesNotApplyQwenProfileToUnrelatedOpenAiCompatibleEndpoint()
    {
        var provider = new Provider("other", "Other", "https://api.example.com/v1");
        var model = new ProviderModel("other-qwen-name", provider.Id, "qwen3.8-omni-flash");
        using var document = JsonDocument.Parse(ModelTestService.BuildVideoTestRequest(provider, model));
        var root = document.RootElement;
        var videoUrl = root.GetProperty("messages")[0].GetProperty("content")[1]
            .GetProperty("video_url").GetProperty("url").GetString();

        Assert.StartsWith("data:video/mp4;base64,", videoUrl, StringComparison.Ordinal);
        Assert.False(root.TryGetProperty("modalities", out _));
        Assert.False(root.TryGetProperty("reasoning_effort", out _));
    }

    [Fact]
    public void ResponseParser_ValidatesAndReturnsChronologicalSegments()
    {
        var analysis = JsonSerializer.Serialize(new
        {
            schema_version = 1,
            summary = "A short clip",
            segments = new[]
            {
                new
                {
                    start_ms = 0,
                    end_ms = 1000,
                    visual_description = "A red car turns",
                    audio_description = (string?)null,
                    transcript = (string?)null,
                    on_screen_text = Array.Empty<string>(),
                    clip_reason = "clear action"
                }
            },
            warnings = Array.Empty<string>()
        });
        var content = "```json\n" + analysis + "\n```";
        var body = JsonSerializer.Serialize(new { choices = new[] { new { finish_reason = "stop", message = new { content } } } });

        var result = VideoAnalysisResponseParser.Parse(body, "gemini-public");

        Assert.Equal(1, result.SchemaVersion);
        Assert.Equal("gemini-public", result.ModelPublicId);
        Assert.Equal(1_000, result.Segments[0].EndMilliseconds);
        Assert.Contains("source_duration_not_verified", result.Warnings);
    }

    [Theory]
    [InlineData("{\"schema_version\":1,\"summary\":\"missing segments\"}", "invalid_video_analysis_response")]
    [InlineData("{\"schema_version\":1,\"summary\":\"x\",\"warnings\":[],\"segments\":[{\"start_ms\":1000,\"end_ms\":900,\"visual_description\":\"x\"}]}", "invalid_video_analysis_timeline")]
    [InlineData("{\"schema_version\":1,\"summary\":\"x\",\"warnings\":[],\"segments\":[{\"start_ms\":0,\"end_ms\":7200001,\"visual_description\":\"x\"}]}", "invalid_video_analysis_timeline")]
    public void ResponseParser_RejectsMalformedOrOutOfRangeTimelines(string analysis, string errorCode)
    {
        var body = JsonSerializer.Serialize(new { choices = new[] { new { finish_reason = "stop", message = new { content = analysis } } } });

        var exception = Assert.Throws<InvalidOperationException>(() => VideoAnalysisResponseParser.Parse(body, "model"));
        Assert.Equal(errorCode, exception.Message);
    }

    [Fact]
    public void ResponseParser_RejectsTooManySegments()
    {
        var segments = Enumerable.Range(0, 129).Select(index => new
        {
            start_ms = (long)index * 100,
            end_ms = (long)index * 100 + 50,
            visual_description = "frame"
        });
        var analysis = JsonSerializer.Serialize(new { schema_version = 1, summary = "many", segments, warnings = Array.Empty<string>() });
        var body = JsonSerializer.Serialize(new { choices = new[] { new { finish_reason = "stop", message = new { content = analysis } } } });

        var exception = Assert.Throws<InvalidOperationException>(() => VideoAnalysisResponseParser.Parse(body, "model"));
        Assert.Equal("invalid_video_analysis_response", exception.Message);
    }

    [Theory]
    [InlineData("{\"input\":[{\"role\":\"user\",\"content\":[{\"type\":\"input_video\",\"video_url\":\"https://example.com/v.mp4\"}]}]}", true)]
    [InlineData("{\"input\":[{\"role\":\"user\",\"content\":[{\"type\":\"input_image\",\"image_url\":\"https://example.com/i.png\"}]}]}", false)]
    [InlineData("{\"input\":\"summarize this\"}", false)]
    public void ResponsesCapabilityDetector_RecognizesOnlyInputVideoParts(string json, bool expected)
    {
        using var document = JsonDocument.Parse(json);

        Assert.Equal(expected, ResponsesEndpoint.ContainsResponsesVideoInput(document.RootElement));
    }

    [Theory]
    [InlineData("length", null, 1, "incomplete_video_analysis_response")]
    [InlineData("content_filter", null, 1, "incomplete_video_analysis_response")]
    [InlineData(null, null, 1, "incomplete_video_analysis_response")]
    [InlineData("stop", "refused", 1, "video_analysis_refused")]
    [InlineData("stop", null, 99, "invalid_video_analysis_response")]
    public void Parser_rejects_untrusted_completion_refusal_and_wrong_schema(string? finish, string? refusal, int version, string code)
    {
        var content = JsonSerializer.Serialize(new { schema_version = version, summary = "x", segments = Array.Empty<object>() });
        var body = JsonSerializer.Serialize(new { choices = new[] { new { finish_reason = finish, message = new { content, refusal } } } });
        var exception = Assert.Throws<InvalidOperationException>(() => VideoAnalysisResponseParser.Parse(body, "model"));
        Assert.Equal(code, exception.Message);
    }

    [Fact]
    public void Parser_requires_schema_version_instead_of_inventing_one()
    {
        var content = "{\"summary\":\"x\",\"segments\":[]}";
        var body = JsonSerializer.Serialize(new { choices = new[] { new { finish_reason = "stop", message = new { content } } } });
        Assert.Throws<InvalidOperationException>(() => VideoAnalysisResponseParser.Parse(body, "model"));
    }

    [Fact]
    public void Parser_does_not_discard_refusal_content_blocks()
    {
        var body = JsonSerializer.Serialize(new { choices = new[] { new { finish_reason = "stop", message = new { content = new object[] {
            new { type = "refusal", refusal = "denied" },
            new { type = "text", text = "{\"schema_version\":1,\"summary\":\"x\",\"segments\":[],\"warnings\":[]}" }
        } } } } });
        var exception = Assert.Throws<InvalidOperationException>(() => VideoAnalysisResponseParser.Parse(body, "model"));
        Assert.Equal("video_analysis_refused", exception.Message);
    }
}
