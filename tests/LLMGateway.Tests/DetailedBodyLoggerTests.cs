using System.Text.Json;
using LLMGateway.Infrastructure;
using LLMGateway.Server;

namespace LLMGateway.Tests;

public sealed class DetailedBodyLoggerTests
{
    [Theory]
    [InlineData("{\"type\":\"video_url\",\"video_url\":{\"url\":\"data:video/mp4;base64,secret\\u002Bpayload/==\"}}")]
    [InlineData("{\"type\":\"input_video\",\"video_url\":\"data:video\\/mp4;base64,secret+payload\\/==\"}")]
    [InlineData("{\"type\":\"input_video\",\"video_url\":\"data:;base64,secret+payload/==\"}")]
    [InlineData("{\"parts\":[{\"inlineData\":{\"mimeType\":\"video/mp4\",\"data\":\"secret+payload/==\"}}]}")]
    [InlineData("{\"parts\":[{\"inline_data\":{\"mime_type\":\"video/mp4\",\"data\":\"secret+payload/==\"}}]}")]
    public void Structured_redaction_decodes_json_escapes_before_removing_media(string json)
    {
        var result = DetailedBodyLogger.RedactVideoDataUrls(json);

        Assert.DoesNotContain("secret", result, StringComparison.Ordinal);
        Assert.DoesNotContain("payload", result, StringComparison.Ordinal);
        Assert.Contains("redacted", result, StringComparison.Ordinal);
        using var parsed = JsonDocument.Parse(result);
    }

    [Fact]
    public void Default_json_serializer_escaped_base64_is_redacted_without_changing_original()
    {
        var request = JsonSerializer.Serialize(new { video_url = new { url = "data:video/mp4;base64,+/secret==" } });
        Assert.Contains("\\u002B", request, StringComparison.Ordinal);

        var result = DetailedBodyLogger.RedactVideoDataUrls(request);

        Assert.DoesNotContain("secret", result, StringComparison.Ordinal);
        Assert.Contains("secret", request, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{\"video_url\":{\"url\":\"https://example.test/clip.mp4?X-Amz-Signature=secret\\u0026X-Amz-Credential=credential\"}}")]
    [InlineData("{\"fileData\":{\"mimeType\":\"video/mp4\",\"fileUri\":\"https:\\/\\/example.test/clip.mp4?X-Goog-Signature=secret&key=credential\"}}")]
    [InlineData("{\"type\":\"input_video\",\"video_url\":\"https://credential:secret@example.test/clip.mp4#secret\"}")]
    public void Remote_media_credentials_are_removed_from_log_copy(string json)
    {
        var result = DetailedBodyLogger.RedactVideoDataUrls(json);

        Assert.DoesNotContain("secret", result, StringComparison.Ordinal);
        Assert.DoesNotContain("credential:", result, StringComparison.Ordinal);
        Assert.DoesNotContain("Signature=", result, StringComparison.Ordinal);
        Assert.Contains("example.test/clip.mp4", result, StringComparison.Ordinal);
        using var parsed = JsonDocument.Parse(result);
    }

    [Theory]
    [InlineData("{\"video_url\":\"data:video/mp4;base64,secret")]
    [InlineData("data:video/mp4;base64,secret")]
    [InlineData("{\"url\":\"https://example.test/clip.mp4?token=secret\",}")]
    public void Malformed_bodies_are_omitted_instead_of_logged_raw(string json)
    {
        Assert.Equal("[body omitted: invalid JSON]", DetailedBodyLogger.RedactVideoDataUrls(json));
    }

    [Fact]
    public void Ordinary_json_fields_and_existing_image_url_logging_are_preserved()
    {
        const string json = """{"model":"sample","messages":[{"role":"user","content":"hello"}],"image_url":{"url":"data:image/png;base64,AQID"},"stream":false,"temperature":0.2}""";

        var result = DetailedBodyLogger.RedactVideoDataUrls(json);

        Assert.Equal(json, result);
    }

    [Fact]
    public void Explicit_opt_in_preserves_ordinary_fields_but_redacts_structured_credentials()
    {
        const string json = """{"data":[{"authoriZation":"secret_A","API_KEY":"secret_B","cookie":["secret_C"],"refresh-token":"secret_D","clientSecret":{"value":"secret_E"}}],"model":"sample"}""";
        var result = DetailedBodyLogger.RedactVideoDataUrls(json);

        Assert.DoesNotContain("secret_", result, StringComparison.Ordinal);
        using var parsed = JsonDocument.Parse(result);
        Assert.Equal("sample", parsed.RootElement.GetProperty("model").GetString());
        Assert.Equal("[redacted credential field]", parsed.RootElement.GetProperty("data")[0].GetProperty("API_KEY").GetString());
    }

    [Fact]
    public async Task Detailed_body_log_uses_the_injected_gateway_data_directory()
    {
        var temporaryRoot = Path.Combine(Path.GetTempPath(), "llmgw-body-log-tests", Guid.NewGuid().ToString("N"));
        var directories = new LocalAppDataDirectoryProvider("LLMGateway", temporaryRoot);
        try
        {
            await DetailedBodyLogger.WriteAsync(
                "public-model",
                "provider",
                "upstream-model",
                "{\"request\":true}",
                200,
                false,
                "{\"response\":true}",
                CancellationToken.None,
                directories);

            var path = Path.Combine(directories.DirectoryPath, "request-bodies.log");
            Assert.True(File.Exists(path));
            var line = await File.ReadAllTextAsync(path);
            Assert.Contains("public-model", line, StringComparison.Ordinal);
            Assert.Contains("response", line, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(temporaryRoot))
            {
                Directory.Delete(temporaryRoot, recursive: true);
            }
        }
    }
}
