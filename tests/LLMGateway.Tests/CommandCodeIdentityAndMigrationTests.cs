using LLMGateway.Core;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;

namespace LLMGateway.Tests;

public sealed class CommandCodeIdentityAndMigrationTests : IDisposable
{
    private readonly string _temporaryRoot = Path.Combine(Path.GetTempPath(), "LLMGateway.Tests", Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData("https://api.commandcode.ai/provider", true)]
    [InlineData("https://api.commandcode.ai/provider/", true)]
    [InlineData("https://API.COMMANDCODE.AI/provider/v1", true)]
    [InlineData("https://api.commandcode.ai/provider/v1/", true)]
    [InlineData("https://api.commandcode.ai:443/provider/v1", true)]
    [InlineData("http://api.commandcode.ai/provider/v1", false)]
    [InlineData("https://api.commandcode.ai:444/provider/v1", false)]
    [InlineData("https://sub.api.commandcode.ai/provider/v1", false)]
    [InlineData("https://notapi.commandcode.ai/provider/v1", false)]
    [InlineData("https://api.commandcode.ai/other", false)]
    [InlineData("https://api.commandcode.ai/provider/v1/models", false)]
    [InlineData("https://api.commandcode.ai/provider?x=1", false)]
    [InlineData("https://api.commandcode.ai/provider#fragment", false)]
    [InlineData("https://user@api.commandcode.ai/provider", false)]
    [InlineData(" https://api.commandcode.ai/provider ", false)]
    [InlineData("not a url", false)]
    [InlineData(null, false)]
    public void IsCanonicalEndpoint_validates_exact_scheme_host_port_path_and_uri_components(string? baseUrl, bool expected)
    {
        Assert.Equal(expected, CommandCodeProviderIdentity.IsCanonicalEndpoint(baseUrl));
    }

    [Fact]
    public void IsCanonicalEndpoint_uri_overload_checks_absolute_uri()
    {
        Assert.True(CommandCodeProviderIdentity.IsCanonicalEndpoint(new Uri("https://api.commandcode.ai/provider/v1")));
        Assert.False(CommandCodeProviderIdentity.IsCanonicalEndpoint(new Uri("http://api.commandcode.ai/provider/v1")));
        Assert.False(CommandCodeProviderIdentity.IsCanonicalEndpoint(new Uri("https://api.commandcode.ai/provider/v1?x=1")));
        Assert.False(CommandCodeProviderIdentity.IsCanonicalEndpoint(new Uri("https://api.commandcode.ai:444/provider/v1")));
        Assert.False(CommandCodeProviderIdentity.IsCanonicalEndpoint((Uri?)null));
    }

    [Fact]
    public void IsCommandCode_prefers_explicit_kind_and_only_canonicalizes_generic_api_keys()
    {
        Assert.True(CommandCodeProviderIdentity.IsCommandCode(ProviderKind.CommandCodeApiKey, "https://custom.example/v1"));
        Assert.True(CommandCodeProviderIdentity.IsCommandCode(ProviderKind.OpenAiCompatibleApiKey, "https://api.commandcode.ai/provider/v1"));
        Assert.False(CommandCodeProviderIdentity.IsCommandCode(ProviderKind.OpenAiCompatibleApiKey, "https://proxy.example/provider/v1"));
        Assert.False(CommandCodeProviderIdentity.IsCommandCode(ProviderKind.CodexOAuth, "https://api.commandcode.ai/provider/v1"));

        var provider = new Provider("commandcode", "CommandCode", "https://api.commandcode.ai/provider/v1");
        Assert.True(CommandCodeProviderIdentity.IsCommandCode(provider));
    }

    [Fact]
    public async Task Initialize_promotes_matching_legacy_providers_in_place_and_is_idempotent()
    {
        var repository = new SqliteGatewayConfigurationRepository(new LocalAppDataDirectoryProvider("GatewayData", _temporaryRoot));
        await repository.InitializeAsync();

        const string protectedKey = "dpapi:v1:c2VjcmV0";
        const string quotaReference = "{\"preserved\":true}";
        await repository.UpsertProviderAsync(new StoredProvider(
            "legacy-commandcode", "My CommandCode", "https://api.commandcode.ai/provider/v1/", protectedKey,
            true, 37, TestConcurrency: 9, TimeoutSeconds: 123, Kind: ProviderKind.OpenAiCompatibleApiKey,
            QuotaReferenceJson: quotaReference, Protocol: UpstreamProtocol.Responses));
        await repository.UpsertProviderAsync(new StoredProvider(
            "generic-proxy", "Proxy", "https://proxy.example/provider/v1", "dpapi:v1:cHJveHk=",
            false, 42, Kind: ProviderKind.OpenAiCompatibleApiKey));
        await repository.UpsertProviderAsync(new StoredProvider(
            "already-commandcode", "Explicit", "https://proxy.example/v1", "dpapi:v1:ZXhwaWNpdA==",
            true, 51, Kind: ProviderKind.CommandCodeApiKey));
        await repository.UpsertProviderModelAsync(new StoredProviderModel(
            "legacy-model", "legacy-commandcode", "deepseek/deepseek-v4.1-flash", "DeepSeek V4.1 Flash",
            "{\"text_generation\":\"Supported\"}", true, 3,
            PricingJson: "{\"price\":\"unknown\"}", PublicModelId: "deepseek-flash", TestResultsJson: "{\"ok\":true}",
            ReasoningEffortsJson: "[\"High\"]", ReasoningHandlingJson: "{\"mode\":\"preserve\"}",
            Protocol: UpstreamProtocol.Responses, UseFastMode: true, ContextWindowTokens: 512_000));
        await repository.UpsertExposedModelAsync(new StoredExposedModel(
            "legacy-exposed", "legacy-commandcode-model", "DeepSeek", "Direct", "legacy-model", null, true, 8));

        await repository.InitializeAsync();

        var snapshot = await repository.LoadAsync();
        var promoted = Assert.Single(snapshot.Providers, provider => provider.Id == "legacy-commandcode");
        Assert.Equal(ProviderKind.CommandCodeApiKey, promoted.Kind);
        Assert.Equal("My CommandCode", promoted.Name);
        Assert.Equal("https://api.commandcode.ai/provider/v1/", promoted.BaseUrl);
        Assert.Equal(protectedKey, promoted.ProtectedApiKey);
        Assert.True(promoted.Enabled);
        Assert.Equal(37, promoted.SortOrder);
        Assert.Equal(9, promoted.TestConcurrency);
        Assert.Equal(123, promoted.TimeoutSeconds);
        Assert.Equal(quotaReference, promoted.QuotaReferenceJson);
        Assert.Equal(UpstreamProtocol.Responses, promoted.Protocol);

        Assert.Equal(ProviderKind.OpenAiCompatibleApiKey, Assert.Single(snapshot.Providers, provider => provider.Id == "generic-proxy").Kind);
        Assert.Equal(ProviderKind.CommandCodeApiKey, Assert.Single(snapshot.Providers, provider => provider.Id == "already-commandcode").Kind);

        var model = Assert.Single(snapshot.ProviderModels);
        Assert.Equal("legacy-commandcode", model.ProviderId);
        Assert.Equal("deepseek/deepseek-v4.1-flash", model.UpstreamModelId);
        Assert.Equal("DeepSeek V4.1 Flash", model.DisplayName);
        Assert.Equal("{\"text_generation\":\"Supported\"}", model.CapabilitiesJson);
        Assert.Equal("{\"price\":\"unknown\"}", model.PricingJson);
        Assert.Equal("deepseek-flash", model.PublicModelId);
        Assert.Equal("{\"ok\":true}", model.TestResultsJson);
        Assert.Equal("[\"High\"]", model.ReasoningEffortsJson);
        Assert.Equal("{\"mode\":\"preserve\"}", model.ReasoningHandlingJson);
        Assert.True(model.Enabled);
        Assert.Equal(3, model.SortOrder);
        Assert.Equal(UpstreamProtocol.Responses, model.Protocol);
        Assert.True(model.UseFastMode);
        Assert.Equal(512_000, model.ContextWindowTokens);
        var exposed = Assert.Single(snapshot.ExposedModels);
        Assert.Equal("legacy-model", exposed.DirectProviderModelId);
        Assert.Equal("legacy-commandcode-model", exposed.PublicModelId);

        await repository.InitializeAsync();
        var secondSnapshot = await repository.LoadAsync();
        Assert.Equal(snapshot.Providers, secondSnapshot.Providers);
        Assert.Equal(snapshot.ProviderModels, secondSnapshot.ProviderModels);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temporaryRoot))
        {
            Directory.Delete(_temporaryRoot, recursive: true);
        }
    }
}
