using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using LLMGateway.Server.Media;
using LLMGateway.Server.Media.Compatible;

namespace LLMGateway.Tests;

public sealed class CompatibleVideoWireTests
{
    private const string ProviderKey = "sk-provider-secret";

    [Fact]
    public void Projects_job_and_rewrites_only_gateway_identity_fields()
    {
        const string json = """{"id":"upstream-123","object":"video","created_at":1730000000,"status":"in_progress","completed_at":null,"expires_at":1730001000,"progress":42,"seconds":"8","size":"1280x720","model":"provider-model"}""";

        Assert.True(CompatibleVideoWire.TryProjectJob(Encoding.UTF8.GetBytes(json), null,
            "gateway-456", "public-model", ProviderKey, out var projection));
        Assert.NotNull(projection);
        Assert.Equal("upstream-123", projection!.UpstreamId);
        Assert.Equal("in_progress", projection.Status);

        using var result = JsonDocument.Parse(projection.ResponseBody);
        var root = result.RootElement;
        Assert.Equal("gateway-456", root.GetProperty("id").GetString());
        Assert.Equal("public-model", root.GetProperty("model").GetString());
        Assert.Equal("video", root.GetProperty("object").GetString());
        Assert.Equal("in_progress", root.GetProperty("status").GetString());
        Assert.Equal(42, root.GetProperty("progress").GetInt32());
        Assert.Equal("8", root.GetProperty("seconds").GetString());
        Assert.Equal("1280x720", root.GetProperty("size").GetString());
        Assert.DoesNotContain(ProviderKey, Encoding.UTF8.GetString(projection.ResponseBody), StringComparison.Ordinal);
    }

    [Fact]
    public void Does_not_add_model_when_upstream_omits_it()
    {
        const string json = """{"id":"upstream-123","status":"queued"}""";

        Assert.True(CompatibleVideoWire.TryProjectJob(Encoding.UTF8.GetBytes(json), null,
            "gateway-456", "public-model", ProviderKey, out var projection));
        using var result = JsonDocument.Parse(projection!.ResponseBody);
        Assert.False(result.RootElement.TryGetProperty("model", out _));
    }

    [Fact]
    public void Poll_rejects_a_different_upstream_id()
    {
        const string json = """{"id":"other-id","status":"completed"}""";

        Assert.False(CompatibleVideoWire.TryProjectJob(Encoding.UTF8.GetBytes(json), "expected-id",
            "gateway-id", "public-model", ProviderKey, out _));
    }

    [Theory]
    [InlineData("../escape")]
    [InlineData("id/child")]
    [InlineData("id\\child")]
    [InlineData("id?query")]
    [InlineData("id.ending")]
    [InlineData("模型")]
    public void Rejects_unsafe_upstream_ids(string id)
    {
        var json = JsonSerializer.Serialize(new { id, status = "queued" });

        Assert.False(CompatibleVideoWire.TryProjectJob(Encoding.UTF8.GetBytes(json), null,
            "gateway-id", "public-model", ProviderKey, out _));
    }

    [Theory]
    [InlineData("cancelled")]
    [InlineData("running")]
    [InlineData("COMPLETED")]
    public void Rejects_statuses_outside_the_supported_wire_set(string status)
    {
        var json = JsonSerializer.Serialize(new { id = "upstream-id", status });

        Assert.False(CompatibleVideoWire.TryProjectJob(Encoding.UTF8.GetBytes(json), null,
            "gateway-id", "public-model", ProviderKey, out _));
    }

    [Fact]
    public void Rejects_duplicate_properties_even_when_the_second_name_is_escaped()
    {
        const string json = """{"id":"upstream-id","\u0069d":"other-id","status":"queued"}""";

        Assert.False(CompatibleVideoWire.TryProjectJob(Encoding.UTF8.GetBytes(json), null,
            "gateway-id", "public-model", ProviderKey, out _));
    }

    [Fact]
    public void Rejects_duplicates_nested_inside_error_payload()
    {
        const string json = """{"id":"upstream-id","status":"failed","error":{"detail":1,"detail":2}}""";

        Assert.False(CompatibleVideoWire.TryProjectJob(Encoding.UTF8.GetBytes(json), null,
            "gateway-id", "public-model", ProviderKey, out _));
    }

    [Fact]
    public void Redacts_upstream_error_payload_with_fixed_code_and_message()
    {
        const string json = """{"id":"upstream-id","status":"failed","error":{"code":"private-code","message":"provider detail"}}""";

        Assert.True(CompatibleVideoWire.TryProjectJob(Encoding.UTF8.GetBytes(json), null,
            "gateway-id", "public-model", ProviderKey, out var projection));
        using var result = JsonDocument.Parse(projection!.ResponseBody);
        var error = result.RootElement.GetProperty("error");
        Assert.Equal(CompatibleVideoWire.SanitizedErrorCode, error.GetProperty("code").GetString());
        Assert.Equal(CompatibleVideoWire.SanitizedErrorMessage, error.GetProperty("message").GetString());
        Assert.DoesNotContain("private-code", Encoding.UTF8.GetString(projection.ResponseBody), StringComparison.Ordinal);
        Assert.DoesNotContain("provider detail", Encoding.UTF8.GetString(projection.ResponseBody), StringComparison.Ordinal);
    }

    [Fact]
    public void Rejects_provider_key_echo_after_json_escape_decoding()
    {
        const string json = """{"id":"upstream-id","status":"failed","error":{"message":"sk-provider-\u0073ecret"}}""";

        Assert.False(CompatibleVideoWire.TryProjectJob(Encoding.UTF8.GetBytes(json), null,
            "gateway-id", "public-model", ProviderKey, out _));

        const string nestedJson = """{"id":"upstream-id","status":"failed","error":{"message":"{\"api_key\":\"sk-provider-\\u0073ecret\"}"}}""";
        Assert.False(CompatibleVideoWire.TryProjectJob(Encoding.UTF8.GetBytes(nestedJson), null,
            "gateway-id", "public-model", ProviderKey, out _));
    }

    [Fact]
    public void Rejects_arbitrary_url_fields()
    {
        const string json = """{"id":"upstream-id","status":"completed","url":"https://provider.invalid/video.mp4"}""";

        Assert.False(CompatibleVideoWire.TryProjectJob(Encoding.UTF8.GetBytes(json), null,
            "gateway-id", "public-model", ProviderKey, out _));
    }

    [Fact]
    public void Job_lifecycle_uses_bounded_store_with_owner_and_poll_interval()
    {
        var wire = new CompatibleVideoWire();
        var start = DateTimeOffset.Parse("2026-12-27T00:00:00Z");
        var binding = new BailianVideoJobs.Binding("provider", "credential", 1, "fingerprint");
        var jobId = wire.Reserve("owner", binding, start);
        Assert.NotNull(jobId);
        Assert.True(wire.Publish(jobId!, "upstream-id", start));

        Assert.Equal(404, wire.BeginPoll(jobId!, "another-owner", start).Status);
        var firstPoll = wire.BeginPoll(jobId!, "owner", start);
        Assert.Equal(200, firstPoll.Status);
        Assert.Equal("upstream-id", firstPoll.Job!.UpstreamId);
        Assert.Equal(binding, firstPoll.Job.Binding);
        Assert.Equal(429, wire.BeginPoll(jobId!, "owner", start, content: true).Status);
        wire.EndPoll(jobId!, start);

        Assert.Equal(200, wire.BeginPoll(jobId!, "owner", start, content: true).Status);
        wire.EndPoll(jobId!, start, content: true);
        Assert.Equal(429, wire.BeginPoll(jobId!, "owner", start).Status);
        Assert.Equal(429, wire.BeginPoll(jobId!, "owner", start, content: true).Status);
        Assert.Equal(429, wire.BeginPoll(jobId!, "owner", start + BailianVideoJobs.PollInterval - TimeSpan.FromMilliseconds(1)).Status);
        var nextInterval = start + BailianVideoJobs.PollInterval;
        Assert.Equal(200, wire.BeginPoll(jobId!, "owner", nextInterval).Status);
        wire.EndPoll(jobId!, nextInterval);
        Assert.Equal(200, wire.BeginPoll(jobId!, "owner", nextInterval, content: true).Status);
        wire.EndPoll(jobId!, nextInterval, content: true);
        Assert.Equal(429, wire.BeginPoll(jobId!, "owner", nextInterval + TimeSpan.FromSeconds(1)).Status);
        Assert.Equal(429, wire.BeginPoll(jobId!, "owner", nextInterval + TimeSpan.FromSeconds(1), content: true).Status);
    }

    [Fact]
    public void Publish_rejects_path_like_upstream_ids()
    {
        var wire = new CompatibleVideoWire();
        var start = DateTimeOffset.UtcNow;
        var jobId = wire.Reserve("owner", new BailianVideoJobs.Binding("provider", "credential", 1, "fingerprint"), start);
        Assert.NotNull(jobId);

        Assert.False(wire.Publish(jobId!, "../other", start));
        Assert.Equal(404, wire.BeginPoll(jobId!, "owner", start).Status);
    }

    [Fact]
    public void Job_stores_are_independent_per_wire_instance()
    {
        var first = new CompatibleVideoWire();
        var second = new CompatibleVideoWire();
        var now = DateTimeOffset.UtcNow;
        var jobId = first.Reserve("owner", new BailianVideoJobs.Binding("provider", "credential", 1, "fingerprint"), now);
        Assert.NotNull(jobId);
        Assert.True(first.Publish(jobId!, "upstream-id", now));

        Assert.Equal(404, second.BeginPoll(jobId!, "owner", now).Status);
    }

    [Fact]
    public void Validates_mp4_content_type_and_ftyp_box_bytes()
    {
        var bytes = new byte[20];
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(0, 4), 20);
        "ftyp"u8.CopyTo(bytes.AsSpan(4, 4));
        "isom"u8.CopyTo(bytes.AsSpan(8, 4));

        Assert.True(CompatibleVideoWire.IsValidMp4Content("video/mp4; charset=binary", bytes));
        Assert.False(CompatibleVideoWire.IsValidMp4Content("application/octet-stream", bytes));
        Assert.False(CompatibleVideoWire.IsValidMp4Content("video/mp4", bytes.AsSpan(0, 12)));

        bytes[4] = (byte)'m';
        Assert.False(CompatibleVideoWire.IsValidMp4Content("video/mp4", bytes));
    }

    [Fact]
    public void Validates_extended_size_mp4_ftyp_header()
    {
        var bytes = new byte[28];
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(0, 4), 1);
        "ftyp"u8.CopyTo(bytes.AsSpan(4, 4));
        BinaryPrimitives.WriteUInt64BigEndian(bytes.AsSpan(8, 8), 28);
        "isom"u8.CopyTo(bytes.AsSpan(16, 4));

        Assert.True(CompatibleVideoWire.IsValidMp4Content("video/mp4", bytes));

        BinaryPrimitives.WriteUInt64BigEndian(bytes.AsSpan(8, 8), 29);
        Assert.False(CompatibleVideoWire.IsValidMp4Content("video/mp4", bytes));
    }
}
