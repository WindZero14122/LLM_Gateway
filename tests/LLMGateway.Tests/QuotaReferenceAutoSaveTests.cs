using LLMGateway.App;
using LLMGateway.Core.Quota;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;

namespace LLMGateway.Tests;

public sealed class QuotaReferenceAutoSaveTests
{
    [Fact]
    public async Task Failed_persistence_keeps_draft_and_retry_persists_value_for_reopen()
    {
        using var temporaryDirectory = new TemporaryDirectory();
        var directories = new LocalAppDataDirectoryProvider("GatewayData", temporaryDirectory.Path);
        var repository = new SqliteGatewayConfigurationRepository(directories);
        await repository.InitializeAsync();
        const string providerId = "quota-save-provider";
        await repository.UpsertProviderAsync(new StoredProvider(
            providerId, "Quota Save Fixture", "https://quota-save.example/v1", "dpapi:v1:a2V5", true, 0));

        var autoSave = new QuotaReferenceAutoSave();
        var draft = new ProviderQuotaReference(
            ProviderQuotaReference.CurrentVersion,
            true,
            ProviderQuotaPlanSet.Default with
            {
                Weekly = new ProviderQuotaPlan(true, 123.45m, null)
            });
        var writeCount = 0;
        autoSave.MarkPending();

        var failed = await autoSave.SaveAsync(() =>
        {
            writeCount++;
            throw new IOException("Simulated first-write failure.");
        });

        Assert.Equal(QuotaReferenceSaveResult.Failed, failed);
        Assert.True(autoSave.HasPendingChanges);

        var retried = await autoSave.SaveAsync(() =>
        {
            writeCount++;
            return repository.UpdateProviderQuotaReferenceAsync(
                providerId,
                GatewayConfigurationJson.SerializeQuotaReference(draft));
        });

        Assert.Equal(QuotaReferenceSaveResult.Saved, retried);
        Assert.False(autoSave.HasPendingChanges);
        Assert.Equal(2, writeCount);

        var reopened = new SqliteGatewayConfigurationRepository(directories);
        var savedProvider = Assert.Single((await reopened.LoadAsync()).Providers);
        Assert.Equal(123.45m,
            GatewayConfigurationJson.DeserializeQuotaReference(savedProvider.QuotaReferenceJson).Plans.Weekly.LimitCny);
    }

    [Fact]
    public async Task Save_waits_for_in_flight_write_and_persists_edits_made_while_it_runs()
    {
        var autoSave = new QuotaReferenceAutoSave();
        var firstWriteStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishFirstWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writeCount = 0;
        autoSave.MarkPending();

        var leaving = autoSave.SaveAsync(async () =>
        {
            if (Interlocked.Increment(ref writeCount) == 1)
            {
                firstWriteStarted.SetResult();
                await finishFirstWrite.Task;
            }
        });
        await firstWriteStarted.Task;

        autoSave.MarkPending();
        var secondLeave = autoSave.SaveAsync(() =>
        {
            Interlocked.Increment(ref writeCount);
            return Task.CompletedTask;
        });

        Assert.False(leaving.IsCompleted);
        Assert.False(secondLeave.IsCompleted);
        finishFirstWrite.SetResult();

        Assert.Equal(QuotaReferenceSaveResult.Saved, await leaving);
        Assert.Equal(QuotaReferenceSaveResult.Saved, await secondLeave);
        Assert.Equal(2, writeCount);
        Assert.False(autoSave.HasPendingChanges);
    }

    [Fact]
    public async Task Save_without_changes_reports_no_changes_without_writing()
    {
        var autoSave = new QuotaReferenceAutoSave();
        var result = await autoSave.SaveAsync(() => throw new Xunit.Sdk.XunitException("Unexpected write."));

        Assert.Equal(QuotaReferenceSaveResult.NoChanges, result);
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), "LLMGateway.Tests", Guid.NewGuid().ToString("N"));

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(Path)) Directory.Delete(Path, recursive: true);
        }
    }
}
