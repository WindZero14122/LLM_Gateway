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
        Assert.Equal("auto-fast-model", RequestLogModelText.Resolve(Record("auto-fast-model"), snapshot));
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
        string displayName = "Max")
        => new(
            [new StoredProvider("provider", providerName, "https://example.test", string.Empty, true, 0)],
            [new StoredProviderModel("model", "provider", "upstream", displayName, "{}", true, 0)],
            exposed ?? [],
            [],
            []);
}
