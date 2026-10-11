using LLMGateway.App;
using LLMGateway.Core;
using LLMGateway.Core.Usage;
using LLMGateway.Infrastructure.Persistence;

namespace LLMGateway.Tests;

public sealed class RequestLogModelTextTests
{
    [Fact]
    public void Encoded_Codex_alias_displays_canonical_exposed_id()
    {
        var snapshot = Snapshot(exposed: [new StoredExposedModel("exposed", "商汤/日日新", "日日新", "Direct", "model", null, true, 0)]);
        var record = Record(CodexModelIdAlias.ToSlug("商汤/日日新"));

        Assert.Equal("商汤/日日新", RequestLogModelText.Resolve(record, snapshot));
    }

    [Fact]
    public void Existing_exposed_and_race_ids_remain_as_configured()
    {
        var snapshot = Snapshot(exposed: [
            new StoredExposedModel("exposed", "friendly-model", "友好名称", "Direct", "model", null, true, 0),
            new StoredExposedModel("race", "auto-fast-model", "竞争池", "Race", null, "{}", true, 1)
        ]);

        Assert.Equal("friendly-model", RequestLogModelText.Resolve(Record("friendly-model"), snapshot));
        Assert.Equal("无上游尝试", RequestLogModelText.Resolve(Record("auto-fast-model"), snapshot));
    }

    [Fact]
    public void Race_request_lists_all_upstream_models_and_marks_the_winner()
    {
        var snapshot = Snapshot(exposed:
        [
            new StoredExposedModel("race", "Review", "Review Pool", "Race", null, "{}", true, 0)
        ]);
        var record = new UsageRecord(
            "request",
            DateTimeOffset.UtcNow,
            "Review",
            false,
            200,
            10,
            [
                new UsageAttempt("provider-a", "model-a", "upstream-a", 200, false, true, UsageTokens.Unknown, null, 10, PoolStage: "Competition"),
                new UsageAttempt("provider-b", "model-b", "upstream-b", 200, true, false, UsageTokens.Unknown, null, 10, PoolStage: "Competition"),
                new UsageAttempt("provider-c", "model-c", "upstream-c", 503, false, false, UsageTokens.Unknown, null, 10, PoolStage: "Fallback")
            ]);

        Assert.Equal("upstream-a · upstream-b（胜出） · upstream-c", RequestLogModelText.Resolve(record, snapshot));
    }

    [Fact]
    public void Race_tooltip_includes_provider_stage_status_and_retry_round()
    {
        var snapshot = Snapshot(
            exposed:
            [
                new StoredExposedModel("race", "Review", "Review Pool", "Race", null, "{}", true, 0)
            ],
            providers:
            [
                new StoredProvider("provider-a", "Provider A", "https://a.example", string.Empty, true, 0),
                new StoredProvider("provider-b", "Provider B", "https://b.example", string.Empty, true, 1)
            ]);
        var record = new UsageRecord(
            "request",
            DateTimeOffset.UtcNow,
            "Review",
            false,
            200,
            10,
            [
                new UsageAttempt("provider-a", "model-a", "upstream-a", 502, false, false, UsageTokens.Unknown, null, 10, PoolStage: "Competition"),
                new UsageAttempt("provider-a", "model-a", "upstream-a", 200, true, false, UsageTokens.Unknown, null, 10, PoolStage: "Competition"),
                new UsageAttempt("provider-b", "model-b", "upstream-b", 200, false, true, UsageTokens.Unknown, null, 10, PoolStage: "Fallback")
            ]);

        var tooltip = RequestLogModelText.ResolveRaceTooltip(record, snapshot);
        Assert.Contains("Provider A · upstream-a · 竞争 · 502", tooltip, StringComparison.Ordinal);
        Assert.Contains("Provider A · upstream-a · 竞争 · 胜出 第2轮", tooltip, StringComparison.Ordinal);
        Assert.Contains("Provider B · upstream-b · 保底 · 已取消", tooltip, StringComparison.Ordinal);
    }

    [Fact]
    public void Race_request_without_attempts_does_not_fall_back_to_nonexistent_pool_id()
    {
        var snapshot = Snapshot(exposed:
        [
            new StoredExposedModel("race", "Review", "Review Pool", "Race", null, "{}", true, 0)
        ]);

        Assert.Equal("无上游尝试", RequestLogModelText.Resolve(Record("Review"), snapshot));
    }

    [Fact]
    public void Race_identity_is_recognized_through_exposed_alias()
    {
        var snapshot = Snapshot(exposed:
        [
            new StoredExposedModel("race", "Review", "Review Pool", "Race", null, "{}", true, 0)
        ]);
        var record = new UsageRecord(
            "request",
            DateTimeOffset.UtcNow,
            CodexModelIdAlias.ToSlug("Review"),
            false,
            200,
            10,
            [new UsageAttempt("provider", "model", "upstream", 200, true, false, UsageTokens.Unknown, null, 10, PoolStage: "Competition")]);

        Assert.Equal("upstream（胜出）", RequestLogModelText.Resolve(record, snapshot));
    }

    [Fact]
    public void Hashed_alias_uses_saved_attempt_to_render_friendly_provider_model_name()
    {
        var longPublicId = "供应商/" + "模型名称".PadRight(100, '模');
        var alias = CodexModelIdAlias.ToSlug(longPublicId);
        Assert.True(CodexModelIdAlias.IsHashedSlug(alias));
        var snapshot = Snapshot();

        Assert.Equal("商汤日日新/Max", RequestLogModelText.Resolve(Record(alias, "model"), snapshot));
    }

    [Fact]
    public void Hashed_alias_prefers_explicit_exposed_name_over_attempt_name()
    {
        var publicId = "自定义映射/" + new string('模', 100);
        var snapshot = Snapshot(exposed: [new StoredExposedModel("exposed", publicId, "配置名称", "Direct", "model", null, true, 0)]);

        Assert.Equal(publicId, RequestLogModelText.Resolve(Record(CodexModelIdAlias.ToSlug(publicId), "model"), snapshot));
    }

    [Fact]
    public void Hashed_implicit_alias_uses_current_provider_and_model_names_without_attempt()
    {
        var providerName = new string('商', 90);
        var displayName = new string('模', 90);
        var snapshot = Snapshot(providerName: providerName, displayName: displayName);
        var implicitPublicId = $"{providerName}/{displayName}";

        Assert.Equal(implicitPublicId, RequestLogModelText.Resolve(Record(CodexModelIdAlias.ToSlug(implicitPublicId)), snapshot));
    }

    [Fact]
    public void Unknown_alias_or_missing_snapshot_keeps_original_fallback()
    {
        var unknown = CodexModelIdAlias.ToSlug("unknown model");
        var decoded = CodexModelIdAlias.ToSlug("已删除 友好模型");

        Assert.Equal("unknown model", RequestLogModelText.Resolve(Record(unknown), Snapshot()));
        Assert.Equal(unknown, RequestLogModelText.Resolve(Record(unknown), null));
        Assert.Equal("已删除 友好模型", RequestLogModelText.Resolve(Record(decoded), Snapshot()));
    }

    private static UsageRecord Record(string publicModelId, string? providerModelId = null)
        => new(
            "request",
            DateTimeOffset.UtcNow,
            publicModelId,
            false,
            200,
            10,
            providerModelId is null
                ? Array.Empty<UsageAttempt>()
                : [new UsageAttempt("provider", providerModelId, "upstream", 200, true, false, UsageTokens.Unknown, null, 10)]);

    private static StoredGatewaySnapshot Snapshot(
        IReadOnlyList<StoredExposedModel>? exposed = null,
        string providerName = "商汤日日新",
        string displayName = "Max",
        IReadOnlyList<StoredProvider>? providers = null)
        => new(
            providers ?? [new StoredProvider("provider", providerName, "https://example.test", string.Empty, true, 0)],
            [new StoredProviderModel("model", "provider", "upstream", displayName, "{}", true, 0)],
            exposed ?? [],
            [],
            []);
}
