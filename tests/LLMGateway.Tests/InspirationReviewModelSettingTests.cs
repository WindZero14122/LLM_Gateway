using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;

namespace LLMGateway.Tests;

public sealed class InspirationReviewModelSettingTests : IDisposable
{
    private readonly string _temporaryRoot;

    public InspirationReviewModelSettingTests()
    {
        _temporaryRoot = Path.Combine(Path.GetTempPath(), "LLMGatewayTests", "InspirationReviewModel", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_temporaryRoot);
    }

    public void Dispose()
    {
        try { Directory.Delete(_temporaryRoot, true); } catch { }
    }

    [Fact]
    public async Task InspirationReviewModel_CanBeSavedAndRetrieved()
    {
        var repository = new SqliteGatewayConfigurationRepository(new LocalAppDataDirectoryProvider("GatewayData", _temporaryRoot));
        await repository.InitializeAsync();

        var initial = await repository.GetAppSettingAsync("Inspiration.ReviewModel");
        Assert.Null(initial);

        await repository.SetAppSettingAsync("Inspiration.ReviewModel", "my-review-model-slug");
        var saved = await repository.GetAppSettingAsync("Inspiration.ReviewModel");
        Assert.Equal("my-review-model-slug", saved);

        await repository.SetAppSettingAsync("Inspiration.ReviewModel", "another-model");
        var updated = await repository.GetAppSettingAsync("Inspiration.ReviewModel");
        Assert.Equal("another-model", updated);
    }

    [Theory]
    [InlineData("deepseek-v4.1-flash", "DeepSeek-V4.1-Flash", true)]
    [InlineData("GPT-4O", "gpt-4o", true)]
    [InlineData("model-a", "model-b", false)]
    public void ModelId_Matching_IsCaseInsensitive(string id1, string id2, bool shouldMatch)
    {
        Assert.Equal(shouldMatch, string.Equals(id1, id2, StringComparison.OrdinalIgnoreCase));
    }
}