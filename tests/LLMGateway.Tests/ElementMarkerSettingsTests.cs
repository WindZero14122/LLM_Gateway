using LLMGateway.App;
using LLMGateway.Core.Sync;
using Xunit;

namespace LLMGateway.Tests;

public sealed class ElementMarkerSettingsTests
{
    [Theory]
    [InlineData(null, true)]
    [InlineData("true", true)]
    [InlineData("False", false)]
    [InlineData("unknown", true)]
    public async Task LoadsLocalPreferenceWithDefaultOn(string? stored, bool expected)
    {
        var settings = new ElementMarkerSettings(
            key => key == ElementMarkerSettings.SettingKey ? Task.FromResult(stored) : throw new InvalidOperationException(key),
            (_, _) => throw new InvalidOperationException("Loading should not write the database."));

        Assert.False(settings.IsEnabled);
        await settings.LoadAsync();

        Assert.True(settings.IsLoaded);
        Assert.Equal(expected, settings.IsEnabled);
        Assert.False(SyncScopePolicy.IsAllowedSetting(ElementMarkerSettings.SettingKey));
    }

    [Fact]
    public async Task LoadCannotOverwriteAnEditAndOnlyReadsOnce()
    {
        var read = new TaskCompletionSource<string?>();
        var reads = 0;
        var writes = new List<string>();
        var settings = new ElementMarkerSettings(_ => { reads++; return read.Task; },
            (_, value) => { writes.Add(value); return Task.CompletedTask; });

        var loading = settings.LoadAsync();
        await settings.LoadAsync();
        await settings.SetEnabledAsync(true);
        Assert.False(settings.IsEnabled);
        Assert.Empty(writes);
        read.SetResult("false");
        await loading;
        await settings.SetEnabledAsync(true);
        await settings.LoadAsync();

        Assert.Equal(1, reads);
        Assert.Equal(new[] { "true" }, writes);
        Assert.True(settings.IsEnabled);
    }

    [Fact]
    public async Task DisableIsImmediateAcrossObserversAndSaveFailureRollsBack()
    {
        var write = new TaskCompletionSource();
        var writes = 0;
        var errors = new List<Exception>();
        var settings = new ElementMarkerSettings(_ => Task.FromResult<string?>(null),
            (_, _) => { writes++; return write.Task; }, errors.Add);
        await settings.LoadAsync();

        var snapshots = new List<bool>();
        settings.Changed += () => snapshots.Add(settings.IsEnabled);
        var saving = settings.SetEnabledAsync(false);

        Assert.False(settings.IsEnabled);
        Assert.True(settings.IsSaving);
        await settings.SetEnabledAsync(true);
        Assert.Equal(1, writes);

        write.SetException(new IOException("fixture write failure"));
        await saving;
        Assert.Equal(new[] { false, true }, snapshots);
        Assert.Single(errors);
        Assert.True(settings.IsEnabled);
        Assert.False(settings.IsSaving);
        Assert.True(settings.SaveFailed);
    }

    [Fact]
    public async Task FailedLoadLeavesShortcutsInertAndCanBeRetried()
    {
        var reads = 0;
        var settings = new ElementMarkerSettings(
            _ => ++reads == 1 ? Task.FromException<string?>(new IOException()) : Task.FromResult<string?>("false"),
            (_, _) => Task.CompletedTask);

        await settings.LoadAsync();
        Assert.True(settings.LoadFailed);
        Assert.False(settings.IsEnabled);
        await settings.LoadAsync();
        Assert.False(settings.LoadFailed);
        Assert.True(settings.IsLoaded);
        Assert.False(settings.IsEnabled);
    }
}
