using System.Collections.Concurrent;
using LLMGateway.App;

namespace LLMGateway.Tests;

public sealed class ProjectMemorySearchDebouncerTests
{
    [Fact]
    public async Task Rapid_inputs_only_query_the_latest_text_after_the_quiet_period()
    {
        var debouncer = new ProjectMemorySearchDebouncer();
        var queries = new ConcurrentQueue<string>();
        Task RunAsync(string query) => debouncer.DebounceAsync(query,
            (latestQuery, _, _) =>
            {
                queries.Enqueue(latestQuery);
                return Task.CompletedTask;
            });

        var first = RunAsync("pro");
        var second = RunAsync("project");
        var latest = RunAsync("project memory");

        await Task.WhenAll(first, second, latest);

        Assert.Equal(new[] { "project memory" }, queries);
    }

    [Fact]
    public async Task Cancel_prevents_a_pending_search_from_starting()
    {
        var debouncer = new ProjectMemorySearchDebouncer(TimeSpan.FromSeconds(5));
        var queryCount = 0;
        var pendingSearch = debouncer.DebounceAsync("pending", (_, _, _) =>
        {
            Interlocked.Increment(ref queryCount);
            return Task.CompletedTask;
        });

        debouncer.Cancel();
        await pendingSearch;

        Assert.Equal(0, queryCount);
        Assert.False(debouncer.IsCurrent(1));
    }

    [Fact]
    public async Task Superseded_in_flight_search_cannot_apply_its_late_result()
    {
        var debouncer = new ProjectMemorySearchDebouncer(TimeSpan.FromMilliseconds(20));
        var oldSearchStarted = new TaskCompletionSource<(int Version, CancellationToken Token)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseOldSearch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var oldResultApplied = 0;
        var latestResultApplied = 0;

        var oldSearch = debouncer.DebounceAsync("old", async (_, version, token) =>
        {
            oldSearchStarted.TrySetResult((version, token));
            await releaseOldSearch.Task;
            if (debouncer.IsCurrent(version))
                Interlocked.Increment(ref oldResultApplied);
        });

        var oldInvocation = await oldSearchStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var latestSearch = debouncer.DebounceAsync("latest", (_, version, _) =>
        {
            if (debouncer.IsCurrent(version))
                Interlocked.Increment(ref latestResultApplied);
            return Task.CompletedTask;
        });

        try
        {
            Assert.True(oldInvocation.Token.IsCancellationRequested);
        }
        finally
        {
            releaseOldSearch.TrySetResult();
        }

        await Task.WhenAll(oldSearch, latestSearch);

        Assert.Equal(0, oldResultApplied);
        Assert.Equal(1, latestResultApplied);
    }
}
