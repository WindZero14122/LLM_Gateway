using System.Collections.Concurrent;
using LLMGateway.App;
using LLMGateway.Server;
using LLMGateway.Server.OAuth;

namespace LLMGateway.Tests;

public sealed class CodexQuotaProtectionCoordinatorTests
{
    private const string ProtectionKey = GatewayRuntimeConfiguration.QuotaProtectionSettingKey;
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
            set: (key, value, _) =>
            {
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
    public async Task SetEnabledAsync_DoesNotRequestReloadWhenWriteFails()
    {
        var reloadCount = 0;
        var coordinator = Create(
            set: (_, _, _) => Task.FromException(new IOException("write failed")),
            reload: _ =>
            {
                reloadCount++;
                return Task.CompletedTask;
            });

        await Assert.ThrowsAsync<IOException>(() => coordinator.SetEnabledAsync(false));

        Assert.Equal(0, reloadCount);
    }

    [Fact]
    public async Task SaveAllAsync_WritesAllSettingsTogetherAndRequestsReload()
    {
        IReadOnlyDictionary<string, string>? savedSettings = null;
        var saveCount = 0;
        var reloadCount = 0;
        var coordinator = Create(
            setAll: (settings, _) =>
            {
                saveCount++;
                savedSettings = settings.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
                return Task.CompletedTask;
            },
            reload: _ =>
            {
                reloadCount++;
                return Task.CompletedTask;
            });

        await coordinator.SaveAllAsync(true, 12.345m, 87.6m);

        Assert.Equal(1, saveCount);
        var actualSettings = Assert.IsAssignableFrom<IReadOnlyDictionary<string, string>>(savedSettings);
        Assert.Equal(3, actualSettings.Count);
        Assert.Equal("true", actualSettings[ProtectionKey]);
        Assert.Equal(CodexQuotaProtectionSettings.FormatThreshold(12.345m), actualSettings[FiveHourKey]);
        Assert.Equal(CodexQuotaProtectionSettings.FormatThreshold(87.6m), actualSettings[WeeklyKey]);
        Assert.Equal(1, reloadCount);
    }

    [Fact]
    public async Task ConcurrentSetEnabledAsync_CallsAreSerializedAndLastQueuedWriteWins()
    {
        var firstWriteEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writes = new ConcurrentQueue<string>();
        var reloads = new ConcurrentQueue<string>();
        var storedValue = string.Empty;
        var activeWrites = 0;
        var overlappingWrites = 0;
        var coordinator = Create(
            set: async (key, value, _) =>
            {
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
            },
            reload: _ =>
            {
                reloads.Enqueue(storedValue);
                return Task.CompletedTask;
            });

        var first = coordinator.SetEnabledAsync(false);
        await firstWriteEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = coordinator.SetEnabledAsync(true);
        releaseFirstWrite.TrySetResult();

        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(new[] { "false", "true" }, writes);
        Assert.Equal(new[] { "false", "true" }, reloads);
        Assert.Equal(0, overlappingWrites);
        Assert.Equal("true", storedValue);
    }

    private static CodexQuotaProtectionCoordinator Create(
        Func<string, CancellationToken, Task<string?>>? get = null,
        Func<string, string, CancellationToken, Task>? set = null,
        Func<IReadOnlyDictionary<string, string>, CancellationToken, Task>? setAll = null,
        Func<CancellationToken, Task>? reload = null)
        => new(
            get ?? ((_, _) => Task.FromResult<string?>(null)),
            set ?? ((_, _, _) => Task.CompletedTask),
            setAll ?? ((_, _) => Task.CompletedTask),
            reload ?? (_ => Task.CompletedTask));
}
