using System.Text.Json.Nodes;
using LLMGateway.Server.Basalt;
using LLMGateway.Infrastructure.Persistence;

namespace LLMGateway.App;

internal enum BasaltRuntimeAction { None, Deploy, Unload }

internal sealed record BasaltModelSaveResult(
    bool Succeeded,
    string? ErrorMessage = null,
    string? SavedAlias = null,
    int? SavedContextTokens = null,
    Func<Task>? RevertSaveAsync = null);

// Coordinates Basalt model-edit modal saves so deferral completion never waits on ReloadAsync or nested dialogs.
internal sealed class BasaltModelEditSaveFlow
{
    public bool IsSaving { get; private set; }
    public bool IsSaved { get; private set; }

    public async Task<bool> TrySaveAsync(
        Func<Task<BasaltModelSaveResult>> saveDraftAsync,
        Func<BasaltModelSaveResult, Task> upsertModelAsync,
        Action<string> setError,
        Action<bool> setPrimaryButtonEnabled,
        Action cancelClose,
        Action completeDeferral)
    {
        if (IsSaving || IsSaved)
        {
            cancelClose();
            return false;
        }

        IsSaving = true;
        setPrimaryButtonEnabled(false);
        setError("");
        try
        {
            var saveResult = await saveDraftAsync();
            if (!saveResult.Succeeded)
            {
                setError(saveResult.ErrorMessage ?? "模型配置未保存，请检查参数后重试。");
                cancelClose();
                return false;
            }

            try
            {
                await upsertModelAsync(saveResult);
            }
            catch
            {
                if (saveResult.RevertSaveAsync is not null)
                    await saveResult.RevertSaveAsync();
                throw;
            }

            IsSaved = true;
            return true;
        }
        catch (Exception)
        {
            setError("配置未保存，请重试。");
            cancelClose();
            return false;
        }
        finally
        {
            IsSaving = false;
            setPrimaryButtonEnabled(!IsSaved);
            completeDeferral();
        }
    }

    public async Task RunPostCloseRefreshAsync(
        Func<Task> reloadAsync,
        Func<Task> refreshCodexCatalogAsync,
        Action<Exception> onRefreshFailure)
    {
        if (!IsSaved)
        {
            return;
        }

        try
        {
            await reloadAsync();
            await refreshCodexCatalogAsync();
        }
        catch (Exception exception)
        {
            // The save already committed; do not roll back or report "not saved" on a refresh failure.
            onRefreshFailure(exception);
        }
    }
}

// Called on the UI thread. Never hold the editor's busy flag while the user is typing.
internal sealed class BasaltDeploymentCoordinator(
    Func<BasaltManagedConfiguration> currentSetup,
    Func<bool> hasSupplierEdits,
    Func<JsonObject?> stageSupplier,
    Action markSupplierSaved,
    Func<BasaltManagedConfiguration, Task<bool>> persist,
    Action<string> reportError,
    Func<bool>? hasServerEdits = null,
    Func<JsonObject?>? stageServer = null,
    Action? markServerSaved = null)
{
    private readonly SemaphoreSlim _writer = new(1, 1);
    private long _revision;
    private long _savedRevision;
    private long? _failedRevision;

    public bool HasPendingChanges => _revision != _savedRevision || hasSupplierEdits() || hasServerEdits?.Invoke() == true;

    private TaskCompletionSource? _actionFinished;

    internal static string GetToggleCaption(BasaltRuntimeAction action, bool isRunning) => action switch
    {
        BasaltRuntimeAction.Deploy => "部署中…",
        BasaltRuntimeAction.Unload => "卸载中…",
        _ => isRunning ? "卸载" : "部署"
    };

    public void DiscardPendingChanges(Action<string> loadPersistedProfile)
    {
        // An older revision may have reached disk before a newer invalid edit.
        // The form baseline is not the source of truth in that case.
        loadPersistedProfile(currentSetup().ConfigurationJson);
        _savedRevision = ++_revision;
    }

    public async Task AfterEditAsync(Func<bool> isCurrent, Func<Task> delay)
    {
        var revision = ++_revision;
        await delay();
        while (revision == _revision && isCurrent() && HasPendingChanges)
        {
            if (_actionFinished is not { } busy)
            {
                await FlushAsync(revision);
                return;
            }

            // A busy action must finish independently, even if unloading failed.
            // Resume the original edit's debounce rather than saving in the action's finally.
            await busy.Task;
            await delay();
        }
    }

    public async Task RunEditorActionAsync(Func<Task> action)
    {
        if (_actionFinished is not null) return;
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _actionFinished = finished;
        try
        {
            await _writer.WaitAsync();
            _writer.Release();
            await action();
        }
        finally
        {
            _actionFinished = null;
            finished.SetResult();
        }
    }

    public Task<bool> FlushAsync() => FlushAsync(scheduledRevision: null);

    private async Task<bool> FlushAsync(long? scheduledRevision)
    {
        await _writer.WaitAsync();
        try
        {
            // Recheck under the writer: a leave-page save may have failed while this
            // timer waited. Only a new edit or an explicit retry may write after that.
            if (scheduledRevision is long scheduled &&
                (scheduled != _revision || scheduled == _failedRevision)) return false;

            while (HasPendingChanges)
            {
                var revision = _revision;
                var outcome = await TrySaveSupplierSetupAsync(currentSetup(), serverOnly: false);
                // Never overwrite a later edit, even one reverting to the original value.
                if (revision != _revision) continue;
                if (outcome is null)
                {
                    _failedRevision = revision;
                    return false;
                }
                _failedRevision = null;
                if (outcome.SavedSupplier) markSupplierSaved();
                if (outcome.SavedServer) markServerSaved?.Invoke();
                _savedRevision = revision;
            }
            return true;
        }
        finally
        {
            _writer.Release();
        }
    }

    private async Task<bool> FlushServerOnlyAsync()
    {
        await _writer.WaitAsync();
        try
        {
            if (stageServer is null || hasServerEdits?.Invoke() != true) return true;
            var revision = _revision;
            var outcome = await TrySaveSupplierSetupAsync(currentSetup(), serverOnly: true);
            if (outcome is null)
            {
                _failedRevision = revision;
                return false;
            }
            if (outcome.SavedServer) markServerSaved?.Invoke();
            if (!hasSupplierEdits() && hasServerEdits?.Invoke() != true && revision == _revision)
            {
                _failedRevision = null;
                _savedRevision = revision;
            }
            return true;
        }
        finally
        {
            _writer.Release();
        }
    }

    private sealed record SaveOutcome(bool SavedSupplier, bool SavedServer);

    private async Task<SaveOutcome?> TrySaveSupplierSetupAsync(BasaltManagedConfiguration setup, bool serverOnly)
    {
        var saveSupplier = !serverOnly && (stageServer is null || hasSupplierEdits());
        var saveServer = stageServer is not null && hasServerEdits?.Invoke() == true;
        if (!saveSupplier && !saveServer)
        {
            return new SaveOutcome(SavedSupplier: false, SavedServer: false);
        }

        JsonObject? engine = null;
        if (saveSupplier)
        {
            engine = stageSupplier();
            if (engine is null) return null;
        }

        JsonObject? server = null;
        if (saveServer)
        {
            server = stageServer!();
            if (server is null) return null;
        }

        if (!BasaltManagedConfiguration.TryReadDraft(setup.ConfigurationJson, out var root))
        {
            reportError("无法读取现有配置结构，供应商配置未保存。");
            return null;
        }

        if (engine is not null) root["engine"] = engine;
        if (server is not null) root["server"] = server;
        var candidate = setup with { ConfigurationJson = root.ToJsonString() };
        return await persist(candidate) ? new SaveOutcome(saveSupplier, saveServer) : null;
    }

    // Do not publish optimistic card/snapshot changes before both stores accept the selection.
    public static async Task<bool> TrySaveSelectionAsync(
        IReadOnlyList<StoredProviderModel> changedRows,
        Func<StoredProviderModel, Task> upsert,
        Func<Task<bool>> persistAlias)
    {
        var saved = false;
        var written = 0;
        try
        {
            foreach (var original in changedRows)
            {
                await upsert(original with { Enabled = !original.Enabled });
                written++;
            }
            saved = await persistAlias();
            return saved;
        }
        finally
        {
            if (!saved)
            {
                List<Exception>? failures = null;
                for (var i = written - 1; i >= 0; i--)
                {
                    try { await upsert(changedRows[i]); }
                    catch (Exception error) { (failures ??= []).Add(error); }
                }
                if (failures is not null)
                    throw new AggregateException("模型状态恢复失败，请重新打开供应商检查。", failures);
            }
        }
    }

    public async Task ToggleAsync(
        bool running,
        Func<Task> unload,
        Func<Task<bool>> preflight,
        Func<BasaltManagedConfiguration, Task> apply,
        Func<bool>? isRunning = null)
    {
        // The click's intent was captured before waiting for an in-flight save.
        if (isRunning is not null && isRunning() != running) return;
        if (running)
        {
            await unload();
            return;
        }

        if (!await preflight()) return;
        var setup = currentSetup();
        // Even without form edits, persist the resolved model alias and source before launching.
        if (setup.UseModelConfiguration != true && HasPendingChanges)
        {
            if (!await FlushAsync()) return;
            setup = currentSetup();
        }
        else if (setup.UseModelConfiguration == true && hasServerEdits?.Invoke() == true)
        {
            if (!await FlushServerOnlyAsync()) return;
            setup = currentSetup();
        }
        else if (!await persist(setup))
            return;

        if (isRunning?.Invoke() != true) await apply(setup);
    }
}
