using LLMGateway.Server;
using Microsoft.Extensions.Logging.Abstractions;

namespace LLMGateway.Tests;

public sealed class LocalApiKeyUsageTelemetryServiceTests
{
    [Fact]
    public async Task Transient_write_failure_is_retried_until_recorded()
    {
        var attempts = 0;
        var service = new LocalApiKeyUsageTelemetryService(
            (_, _, _) =>
            {
                var attempt = Interlocked.Increment(ref attempts);
                return attempt < 3
                    ? Task.FromException<bool>(new IOException("temporary test failure"))
                    : Task.FromResult(true);
            },
            NullLogger<LocalApiKeyUsageTelemetryService>.Instance);
        var completed = new TaskCompletionSource<LocalApiKeyUsageWriteResult>(TaskCreationOptions.RunContinuationsAsynchronously);

        await service.StartAsync(CancellationToken.None);
        try
        {
            Assert.True(service.TryQueue("test-key", DateTime.UtcNow, completed.SetResult));
            Assert.Equal(
                LocalApiKeyUsageWriteResult.Recorded,
                await completed.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }

        Assert.Equal(3, attempts);
    }

    [Fact]
    public async Task Exhausted_write_retries_report_failure()
    {
        var attempts = 0;
        var service = new LocalApiKeyUsageTelemetryService(
            (_, _, _) =>
            {
                Interlocked.Increment(ref attempts);
                return Task.FromException<bool>(new IOException("persistent test failure"));
            },
            NullLogger<LocalApiKeyUsageTelemetryService>.Instance);
        var completed = new TaskCompletionSource<LocalApiKeyUsageWriteResult>(TaskCreationOptions.RunContinuationsAsynchronously);

        await service.StartAsync(CancellationToken.None);
        try
        {
            Assert.True(service.TryQueue("test-key", DateTime.UtcNow, completed.SetResult));
            Assert.Equal(
                LocalApiKeyUsageWriteResult.Failed,
                await completed.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }

        Assert.Equal(3, attempts);
    }

    [Fact]
    public async Task Permanent_write_failure_is_not_retried()
    {
        var attempts = 0;
        var service = new LocalApiKeyUsageTelemetryService(
            (_, _, _) =>
            {
                Interlocked.Increment(ref attempts);
                return Task.FromException<bool>(new InvalidOperationException("permanent test failure"));
            },
            NullLogger<LocalApiKeyUsageTelemetryService>.Instance);
        var completed = new TaskCompletionSource<LocalApiKeyUsageWriteResult>(TaskCreationOptions.RunContinuationsAsynchronously);

        await service.StartAsync(CancellationToken.None);
        try
        {
            Assert.True(service.TryQueue("test-key", DateTime.UtcNow, completed.SetResult));
            Assert.Equal(
                LocalApiKeyUsageWriteResult.Failed,
                await completed.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }

        Assert.Equal(1, attempts);
    }

    [Fact]
    public async Task Shutdown_drains_an_enqueued_usage_write()
    {
        var writeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowWriteToFinish = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new LocalApiKeyUsageTelemetryService(
            async (_, _, cancellationToken) =>
            {
                writeStarted.TrySetResult();
                return await allowWriteToFinish.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            },
            NullLogger<LocalApiKeyUsageTelemetryService>.Instance);
        var completed = new TaskCompletionSource<LocalApiKeyUsageWriteResult>(TaskCreationOptions.RunContinuationsAsynchronously);

        await service.StartAsync(CancellationToken.None);
        Assert.True(service.TryQueue("test-key", DateTime.UtcNow, completed.SetResult));
        await writeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var stopping = service.StopAsync(CancellationToken.None);
        allowWriteToFinish.SetResult(true);

        await stopping.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(LocalApiKeyUsageWriteResult.Recorded, await completed.Task);
    }
}
