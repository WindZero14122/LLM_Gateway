using LLMGateway.App;

namespace LLMGateway.Tests;

public sealed class InterfaceLanguageTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("unknown")]
    public async Task MissingOrUnknownPreferenceUsesChineseWithoutRewritingIt(string? stored)
    {
        var preference = new InterfaceLanguagePreference(() => Task.FromResult(stored),
            _ => throw new InvalidOperationException("A fallback must not write."));

        await preference.LoadAsync();
        await preference.SaveAsync("unknown");

        Assert.True(preference.IsLoaded);
        Assert.Equal("首页", preference.Text.Home);
    }

    [Fact]
    public async Task SavingEachPackRefreshesBindingsAndReloadsTheSamePack()
    {
        string? stored = null;
        Task Save(string id) { stored = id; return Task.CompletedTask; }
        var preference = new InterfaceLanguagePreference(() => Task.FromResult(stored), Save);
        var changed = new List<string?>();
        preference.PropertyChanged += (_, args) => changed.Add(args.PropertyName);
        await preference.LoadAsync();

        foreach (var pack in new[] { InterfaceLanguage.Classical, InterfaceLanguage.Dragon, InterfaceLanguage.Chinese })
        {
            await preference.SaveAsync(pack.Id);
            var reopened = new InterfaceLanguagePreference(() => Task.FromResult(stored), Save);
            await reopened.LoadAsync();
            Assert.Same(pack.Text, preference.Text);
            Assert.Same(pack.Text, reopened.Text);
        }

        Assert.Equal(new[] { "Text", "Text", "Text" }, changed);
    }

    [Fact]
    public async Task FailedWriteKeepsPreviousTextAndConcurrentWriteDoesNotOvertakeIt()
    {
        var write = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var written = new List<string>();
        var preference = new InterfaceLanguagePreference(() => Task.FromResult<string?>(null), id =>
        {
            written.Add(id);
            return write.Task;
        });
        await preference.LoadAsync();
        var pending = preference.SaveAsync(InterfaceLanguage.Dragon.Id);
        Assert.True(preference.IsBusy);
        await preference.SaveAsync(InterfaceLanguage.Classical.Id);
        write.SetException(new IOException());

        await Assert.ThrowsAsync<IOException>(() => pending);
        Assert.False(preference.IsBusy);
        Assert.Equal(new[] { InterfaceLanguage.Dragon.Id }, written);
        Assert.Equal("首页", preference.Text.Home);
    }

    [Fact]
    public async Task FailedReadCanBeRetried()
    {
        var reads = 0;
        var preference = new InterfaceLanguagePreference(() => ++reads == 1
            ? Task.FromException<string?>(new IOException())
            : Task.FromResult<string?>(InterfaceLanguage.Dragon.Id), _ => Task.CompletedTask);

        await Assert.ThrowsAsync<IOException>(preference.LoadAsync);
        Assert.False(preference.IsLoaded);
        Assert.False(preference.IsBusy);
        await preference.LoadAsync();
        Assert.Equal("首页（仅概览）", preference.Text.Home);
    }
}
