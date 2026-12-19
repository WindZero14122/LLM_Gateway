using LLMGateway.App;
using LLMGateway.Core;
using LLMGateway.Core.Usage;
using LLMGateway.Infrastructure.Persistence;

namespace LLMGateway.Tests;

public sealed class RequestLogModelTextTests
{
    [Theory]
    [InlineData("default", "priority", "Standard", "Fast")]
    [InlineData("fast", null, "Fast", "未知")]
    [InlineData("auto", "flex", "auto", "flex")]
    [InlineData("scale", "default", "scale", "Standard")]
    [InlineData("not-a-tier", "priority", "未知", "Fast")]
    public void Service_tiers_preserve_independent_observations_without_provider_metadata(
        string requested, string? reported, string expectedRequest, string expectedReport)
    {
        var details = RequestLogModelText.ResolveServiceTierDetails(
            ServiceTierRecord(ServiceTierAttempt("deleted", requested, reported)), null);

        Assert.Contains($"请求档位：{expectedRequest}", details);
        Assert.Contains($"上游报告：{expectedReport}", details);
        Assert.DoesNotContain("not-a-tier", details);
    }

    [Fact]
    public void Service_tiers_preserve_attempt_identity_and_keep_unknown_legacy_OAuth_only()
    {
        var snapshot = Snapshot(providers:
        [
            new StoredProvider("oauth", "OAuth", "", "", true, 0, Kind: ProviderKind.CodexOAuth),
            new StoredProvider("other", "Other", "", "", true, 1)
        ]);
        var details = RequestLogModelText.ResolveServiceTierDetails(ServiceTierRecord(
            ServiceTierAttempt("other"),
            ServiceTierAttempt("OAUTH"),
            ServiceTierAttempt("oauth", "default", "fast")), snapshot);

        Assert.Equal(string.Join(Environment.NewLine,
            "尝试 2 · OAuth/upstream", "请求档位：未知", "上游报告：未知",
            "尝试 3 · OAuth/upstream", "请求档位：Standard", "上游报告：Fast"), details);
        Assert.Empty(RequestLogModelText.ResolveServiceTierDetails(ServiceTierRecord(
            ServiceTierAttempt("other"), ServiceTierAttempt("deleted")), snapshot));
        Assert.Empty(RequestLogModelText.ResolveServiceTierDetails(ServiceTierRecord(), snapshot));
    }

    private static UsageAttempt ServiceTierAttempt(string provider, string? requested = null, string? reported = null)
        => new(provider, "model", "upstream", 200, true, false, UsageTokens.Unknown, null, 10,
            RequestedServiceTier: requested, ReportedServiceTier: reported);

    private static UsageRecord ServiceTierRecord(params UsageAttempt[] attempts)
        => new("request", DateTimeOffset.UnixEpoch, "model", false, 200, 10, attempts);

    [Fact]
    public void Encoded_Codex_alias_displays_canonical_exposed_id()
    {
        var snapshot = Snapshot(exposed: [new StoredExposedModel("exposed", "商汤/日日新", "日日新", "Direct", "model", null, true, 0)]);
        var record = Record(CodexModelIdAlias.ToSlug("商汤/日日新"));

        Assert.Equal("商汤/日日新", RequestLogModelText.Resolve(record, snapshot));
    }

    [Fact]
    public void Direct_title_remains_unchanged_and_race_without_attempts_shows_pool_name()
    {
        var snapshot = Snapshot(
            exposed: [
                new StoredExposedModel("exposed", "friendly-model", "友好名称", "Direct", "model", null, true, 0),
                new StoredExposedModel("race", "auto-fast-model", "映射展示名", "Race", null, "{}", true, 1, "pool")
            ],
            racePools: [new StoredRacePool("pool", "代码评审", false, [])]);

        Assert.Equal("friendly-model", RequestLogModelText.Resolve(Record("friendly-model"), snapshot));
        Assert.Equal("(代码评审)未调用上游", RequestLogModelText.Resolve(Record("auto-fast-model"), snapshot));
    }

    [Fact]
    public void Race_request_lists_all_attempted_provider_models_without_winner_annotation()
    {
        var snapshot = Snapshot(exposed:
        [
            new StoredExposedModel("race", "Review", "映射展示名", "Race", null, "{}", true, 0, "pool")
        ],
            providers:
            [
                new StoredProvider("provider-a", "Provider A", "https://a.example", string.Empty, true, 0),
                new StoredProvider("provider-b", "Provider B", "https://b.example", string.Empty, true, 1),
                new StoredProvider("provider-c", "Provider C", "https://c.example", string.Empty, true, 2)
            ],
            providerModels:
            [
                new StoredProviderModel("model-a", "provider-a", "upstream-a", "GPT-6.1", "{}", true, 0),
                new StoredProviderModel("model-b", "provider-b", "upstream-b", "Claude", "{}", true, 0),
                new StoredProviderModel("model-c", "provider-c", "upstream-c", "Gemini", "{}", true, 0)
            ],
            racePools: [new StoredRacePool("pool", "代码评审", false, [])]);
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

        Assert.Equal("(代码评审)Provider A/GPT-6.1 · (代码评审)Provider B/Claude · (代码评审)Provider C/Gemini", RequestLogModelText.Resolve(record, snapshot));
    }

    [Fact]
    public void Race_title_deduplicates_retries_but_keeps_same_upstream_id_from_other_provider()
    {
        var snapshot = Snapshot(
            exposed: [new StoredExposedModel("race", "Review", "Review", "Race", null, "{}", true, 0, "pool")],
            providers:
            [
                new StoredProvider("provider-a", "Provider A", "https://a.example", string.Empty, true, 0),
                new StoredProvider("provider-b", "Provider B", "https://b.example", string.Empty, true, 1)
            ],
            providerModels:
            [
                new StoredProviderModel("model-a", "provider-a", "shared-upstream", "Shared", "{}", true, 0),
                new StoredProviderModel("model-b", "provider-b", "shared-upstream", "Shared", "{}", true, 0)
            ],
            racePools: [new StoredRacePool("pool", "代码评审", false, [])]);
        var record = new UsageRecord(
            "request",
            DateTimeOffset.UtcNow,
            "Review",
            false,
            200,
            10,
            [
                new UsageAttempt("provider-a", "model-a", "shared-upstream", 502, false, false, UsageTokens.Unknown, null, 10, PoolStage: "Competition"),
                new UsageAttempt("PROVIDER-A", "MODEL-A", "shared-upstream", 200, true, false, UsageTokens.Unknown, null, 10, PoolStage: "Competition"),
                new UsageAttempt("provider-b", "model-b", "shared-upstream", 503, false, false, UsageTokens.Unknown, null, 10, PoolStage: "Fallback")
            ]);

        Assert.Equal("(代码评审)Provider A/Shared · (代码评审)Provider B/Shared", RequestLogModelText.Resolve(record, snapshot));
    }

    [Fact]
    public void Race_title_uses_unknown_labels_when_attempt_configuration_is_missing_or_mismatched()
    {
        var snapshot = Snapshot(
            exposed: [new StoredExposedModel("race", "Review", "Review", "Race", null, "{}", true, 0, "pool")],
            providers: [new StoredProvider("provider", "Provider", "https://a.example", string.Empty, true, 0)],
            providerModels: [new StoredProviderModel("model", "another-provider", "upstream-configured", "Wrong owner", "{}", true, 0)],
            racePools: [new StoredRacePool("pool", "代码评审", false, [])]);
        var record = new UsageRecord(
            "request",
            DateTimeOffset.UtcNow,
            "Review",
            false,
            502,
            10,
            [
                new UsageAttempt("provider", "model", "actual-upstream", 502, false, false, UsageTokens.Unknown, null, 10, PoolStage: "Competition"),
                new UsageAttempt("deleted-provider", "deleted-model", "", 503, false, false, UsageTokens.Unknown, null, 10, PoolStage: "Fallback")
            ]);

        Assert.Equal("(代码评审)Provider/actual-upstream · (代码评审)未知供应商/未知模型", RequestLogModelText.Resolve(record, snapshot));
    }

    [Fact]
    public void Race_title_uses_unknown_pool_name_when_mapping_or_pool_is_unavailable()
    {
        var snapshot = Snapshot(
            exposed: [new StoredExposedModel("race", "Review", "Review", "Race", null, "{}", true, 0, "missing-pool")]);
        var record = new UsageRecord(
            "request",
            DateTimeOffset.UtcNow,
            "Review",
            false,
            502,
            10,
            [new UsageAttempt("provider", "model", "upstream", 502, false, false, UsageTokens.Unknown, null, 10, PoolStage: "Competition")]);

        Assert.Equal("(未知竞争池)商汤日日新/Max", RequestLogModelText.Resolve(record, snapshot));
        Assert.Equal("(未知竞争池)未知供应商/upstream", RequestLogModelText.Resolve(record, null));
    }

    [Fact]
    public void Race_tooltip_includes_provider_stage_status_and_retry_round()
    {
        var snapshot = Snapshot(
            exposed:
            [
                new StoredExposedModel("race", "Review", "Review Pool", "Race", null, "{}", true, 0, "pool")
            ],
            racePools: [new StoredRacePool("pool", "代码评审", false, [])],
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
    public void Race_request_without_attempts_uses_pool_name_instead_of_mapping_label()
    {
        var snapshot = Snapshot(exposed:
        [
            new StoredExposedModel("race", "Review", "映射展示名", "Race", null, "{}", true, 0, "pool")
        ], racePools: [new StoredRacePool("pool", "代码评审", false, [])]);

        Assert.Equal("(代码评审)未调用上游", RequestLogModelText.Resolve(Record("Review"), snapshot));
    }

    [Fact]
    public void Race_identity_is_recognized_through_exposed_alias()
    {
        var snapshot = Snapshot(exposed:
        [
            new StoredExposedModel("race", "Review", "Review Pool", "Race", null, "{}", true, 0, "pool")
        ], racePools: [new StoredRacePool("pool", "代码评审", false, [])]);
        var record = new UsageRecord(
            "request",
            DateTimeOffset.UtcNow,
            CodexModelIdAlias.ToSlug("Review"),
            false,
            200,
            10,
            [new UsageAttempt("provider", "model", "upstream", 200, true, false, UsageTokens.Unknown, null, 10, PoolStage: "Competition")]);

        Assert.Equal("(代码评审)商汤日日新/Max", RequestLogModelText.Resolve(record, snapshot));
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
        IReadOnlyList<StoredProvider>? providers = null,
        IReadOnlyList<StoredProviderModel>? providerModels = null,
        IReadOnlyList<StoredRacePool>? racePools = null)
        => new(
            providers ?? [new StoredProvider("provider", providerName, "https://example.test", string.Empty, true, 0)],
            providerModels ?? [new StoredProviderModel("model", "provider", "upstream", displayName, "{}", true, 0)],
            exposed ?? [],
            [],
            racePools ?? []);
}
