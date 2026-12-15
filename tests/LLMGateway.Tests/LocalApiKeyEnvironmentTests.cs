using LLMGateway.App;

namespace LLMGateway.Tests;

public sealed class LocalApiKeyEnvironmentTests
{
    [Fact]
    public void SavesOnlyTheRequestedUserVariableAndIsIdempotent()
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var writes = 0;
        string? Read(string name) => values.GetValueOrDefault(name);
        void Write(string name, string value) { values.Add(name, value); writes++; }

        Assert.Equal(LocalApiKeyEnvironmentResult.Saved,
            LocalApiKeyEnvironment.Save(" llm_gateway_api_key ", "sk-local-test-one", Read, Write));
        Assert.Equal("sk-local-test-one", values["LLM_GATEWAY_API_KEY"]);
        Assert.Equal(LocalApiKeyEnvironmentResult.AlreadySaved,
            LocalApiKeyEnvironment.Save("LLM_GATEWAY_API_KEY", "sk-local-test-one", Read, Write));
        Assert.Equal(LocalApiKeyEnvironmentResult.NameOccupied,
            LocalApiKeyEnvironment.Save("LLM_GATEWAY_API_KEY", "sk-local-test-two", Read, Write));
        Assert.Equal(1, writes);
    }

    [Theory]
    [InlineData("PATH", "sk-local-test", (int)LocalApiKeyEnvironmentResult.InvalidVariableName)]
    [InlineData("X=Y_API_KEY", "sk-local-test", (int)LocalApiKeyEnvironmentResult.InvalidVariableName)]
    [InlineData("OPENAI_API_KEY", "sk-project-test", (int)LocalApiKeyEnvironmentResult.InvalidKey)]
    [InlineData("OPENAI_API_KEY", "sk-local-one two", (int)LocalApiKeyEnvironmentResult.InvalidKey)]
    public void InvalidInputsNeverReachTheEnvironment(string name, string key, int expected)
    {
        Assert.Equal((LocalApiKeyEnvironmentResult)expected, LocalApiKeyEnvironment.Save(name, key,
            _ => throw new InvalidOperationException("unexpected read"),
            (_, _) => throw new InvalidOperationException("unexpected write")));
    }

    [Fact]
    public void AWriteWithoutReadbackDoesNotReportSuccess()
    {
        Assert.Equal(LocalApiKeyEnvironmentResult.WriteNotVerified, LocalApiKeyEnvironment.Save(
            LocalApiKeyEnvironment.DefaultName, "sk-local-key", _ => null, (_, _) => { }));
    }
}
