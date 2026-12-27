using System.Collections.Concurrent;
using LLMGateway.App;
using LLMGateway.Server;
using LLMGateway.Server.OAuth;

namespace LLMGateway.Tests;

public sealed class CodexQuotaProtectionCoordinatorTests
{
    private const string ProtectionKey = GatewayRuntimeConfiguration.QuotaProtectionSettingKey;
    private const string SmartKey = GatewayRuntimeConfiguration.QuotaProtectionSmartEnabledSettingKey;
    private const string FiveHourKey = GatewayRuntimeConfiguration.QuotaProtectionFiveHourThresholdSettingKey;
    private const string WeeklyKey = GatewayRuntimeConfiguration.QuotaProtectionWeeklyThresholdSettingKey;

    [Fact]
    public async Task LoadEnabledAsync_ReturnsTrueWhenSettingIsMissing()
    {
        var requestedKeys = new List<string>();
        var coordinator = Create(
            get: (key, _) =>
            {
                requestedKeys.Add(key);
                return Task.FromResult<string?>(null);
            });

        Assert.True(await coordinator.LoadEnabledAsync());
        Assert.Equal(new[] { ProtectionKey }, requestedKeys);
    }

    [Theory]
    [InlineData("false", false)]
    [InlineData("FALSE", false)]
    [InlineData("FaLsE", false)]
    [InlineData("true", true)]
    [InlineData("0", true)]
    [InlineData(" false ", true)]
    public async Task LoadEnabledAsync_OnlyTreatsLiteralFalseAsDisabled(string? value, bool expected)
    {
        var coordinator = Create(get: (_, _) => Task.FromResult(value));

        Assert.Equal(expected, await coordinator.LoadEnabledAsync());
    }

    [Fact]
    public async Task SetEnabledAsync_DoesNotOverwriteThresholdSettings()
    {
        var storedSettings = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [ProtectionKey] = "true",
            [FiveHourKey] = "11.25",
            [WeeklyKey] = "72.5"
        };
        var writes = new List<KeyValuePair<string, string>>();
        var coordinator = Create(
            setAll: (settings, _) =>
            {
                var (key, value) = Assert.Single(settings);
                writes.Add(new KeyValuePair<string, string>(key, value));
                storedSettings[key] = value;
                return Task.CompletedTask;
            });

        await coordinator.SetEnabledAsync(false);

        Assert.Equal(new[] { new KeyValuePair<string, string>(ProtectionKey, "false") }, writes);
        Assert.Equal("11.25", storedSettings[FiveHourKey]);
        Assert.Equal("72.5", storedSettings[WeeklyKey]);
    }

    [Fact]
    public async Task SetEnabledAsync_PropagatesWriteFailure()
    {
        var coordinator = Create(
            setAll: (_, _) => Task.FromException(new IOException("write failed")));

        await Assert.ThrowsAsync<IOException>(() => coordinator.SetEnabledAsync(false));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("false", false)]
    [InlineData("FALSE", false)]
    [InlineData("true", true)]
    [InlineData("0", true)]
    public async Task LoadSmartEnabledAsync_DefaultsToTrueAndOnlyTreatsLiteralFalseAsDisabled(string? value, bool expected)
    {
        var coordinator = Create(get: (key, _) =>
        {
            Assert.Equal(SmartKey, key);
            return Task.FromResult(value);
        });

        Assert.Equal(expected, await coordinator.LoadSmartEnabledAsync());
    }

    [Fact]
    public async Task LoadStateAsync_ReadsManualAndSmartSettings()
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [ProtectionKey] = "false",
            [SmartKey] = "true"
        };
        var coordinator = Create(get: (key, _) => Task.FromResult(values.GetValueOrDefault(key)));

        var state = await coordinator.LoadStateAsync();

        Assert.False(state.ManualEnabled);
        Assert.True(state.SmartEnabled);
        Assert.True(state.IsEffectivelyEnabled);
    }

    [Fact]
    public async Task SetManualOverrideAsync_AtomicallyWritesManualAndDisablesSmart()
    {
        IReadOnlyDictionary<string, string>? savedSettings = null;
        var saveCount = 0;
        var coordinator = Create(
            setAll: (settings, _) =>
            {
                saveCount++;
                savedSettings = settings.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
                return Task.CompletedTask;
            });

        await coordinator.SetManualOverrideAsync(false);

        Assert.Equal(1, saveCount);
        var actual = Assert.IsAssignableFrom<IReadOnlyDictionary<string, string>>(savedSettings);
        Assert.Equal(2, actual.Count);
        Assert.Equal("false", actual[ProtectionKey]);
        Assert.Equal("false", actual[SmartKey]);
    }

    [Fact]
    public async Task SaveAllAsync_WritesAllSettingsTogether()
    {
        IReadOnlyDictionary<string, string>? savedSettings = null;
        var saveCount = 0;
        var coordinator = Create(
            setAll: (settings, _) =>
            {
                saveCount++;
                savedSettings = settings.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
                return Task.CompletedTask;
            });

        await coordinator.SaveAllAsync(true, false, 12.345m, 87.6m);

        Assert.Equal(1, saveCount);
        var actualSettings = Assert.IsAssignableFrom<IReadOnlyDictionary<string, string>>(savedSettings);
        Assert.Equal(4, actualSettings.Count);
        Assert.Equal("true", actualSettings[ProtectionKey]);
        Assert.Equal("false", actualSettings[SmartKey]);
        Assert.Equal(CodexQuotaProtectionSettings.FormatThreshold(12.345m), actualSettings[FiveHourKey]);
        Assert.Equal(CodexQuotaProtectionSettings.FormatThreshold(87.6m), actualSettings[WeeklyKey]);
    }

    [Fact]
    public async Task ConcurrentSetEnabledAsync_CallsAreSerializedAndLastQueuedWriteWins()
    {
        var firstWriteEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writes = new ConcurrentQueue<string>();
        var storedValue = string.Empty;
        var activeWrites = 0;
        var overlappingWrites = 0;
        var coordinator = Create(
            setAll: async (settings, _) =>
            {
                var (key, value) = Assert.Single(settings);
                Assert.Equal(ProtectionKey, key);
                if (Interlocked.Increment(ref activeWrites) != 1)
                {
                    Interlocked.Exchange(ref overlappingWrites, 1);
                }

                try
                {
                    if (value == "false")
                    {
                        firstWriteEntered.TrySetResult();
                        await releaseFirstWrite.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    }

                    storedValue = value;
                    writes.Enqueue(value);
                }
                finally
                {
                    Interlocked.Decrement(ref activeWrites);
                }
            });

        var first = coordinator.SetEnabledAsync(false);
        await firstWriteEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = coordinator.SetEnabledAsync(true);
        releaseFirstWrite.TrySetResult();

        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(new[] { "false", "true" }, writes);
        Assert.Equal(0, overlappingWrites);
        Assert.Equal("true", storedValue);
    }

    private static CodexQuotaProtectionCoordinator Create(
        Func<string, CancellationToken, Task<string?>>? get = null,
        Func<IReadOnlyDictionary<string, string>, CancellationToken, Task>? setAll = null)
        => new(
            get ?? ((_, _) => Task.FromResult<string?>(null)),
            setAll ?? ((_, _) => Task.CompletedTask));
}
