using LLMGateway.Server.OAuth;

namespace LLMGateway.Tests;

public sealed class CodexCatalogScopeWitnessTests
{
    [Fact]
    public void Only_matching_registry_provider_and_first_result_can_complete_the_nonce()
    {
        var owner = new CodexCatalogScopeWitness();
        var other = new CodexCatalogScopeWitness();
        using var observation = Assert.IsType<CodexCatalogScopeWitness.Observation>(owner.Register("synthetic-provider", "synthetic-scope"));
        other.Record(observation.RequestId, "synthetic-provider", "synthetic-scope");
        owner.Record(observation.RequestId, "different-provider", "synthetic-scope");
        Assert.False(observation.Confirmed);
        Assert.False(observation.AccountRejected);

        owner.Record(observation.RequestId, "synthetic-provider", "different-scope");
        owner.Record(observation.RequestId, "synthetic-provider", "synthetic-scope");
        Assert.False(observation.Confirmed);
        Assert.True(observation.AccountRejected);
    }

    [Fact]
    public void Disposing_an_observation_drops_the_nonce_and_ignores_late_response()
    {
        var registry = new CodexCatalogScopeWitness();
        var observation = Assert.IsType<CodexCatalogScopeWitness.Observation>(registry.Register("synthetic-provider", "synthetic-scope"));
        observation.Dispose();

        registry.Record(observation.RequestId, "synthetic-provider", "synthetic-scope");
        Assert.False(observation.Confirmed);
        Assert.False(observation.AccountRejected);
    }
}
