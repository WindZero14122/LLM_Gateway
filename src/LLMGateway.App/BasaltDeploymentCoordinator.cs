using System.Text.Json.Nodes;
using LLMGateway.Server.Basalt;
using LLMGateway.Infrastructure.Persistence;

namespace LLMGateway.App;

internal enum BasaltRuntimeAction { None, Deploy, Unload }

// Called on the UI thread. Never hold the editor's busy flag while the user is typing.
internal sealed class BasaltDeploymentCoordinator(
    Func<BasaltManagedConfiguration> currentSetup,
    Func<bool> hasSupplierEdits,
    Func<JsonObject?> stageSupplier,
    Action markSupplierSaved,
    Func<BasaltManagedConfiguration, Task<bool>> persist,
    Action<string> reportError)
{
    private readonly SemaphoreSlim _writer = new(1, 1);
    private long _revision;
    private long _savedRevision;
    private long? _failedRevision;

    public bool HasPendingChanges => _revision != _savedRevision || hasSupplierEdits();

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
                var saved = await TrySaveSupplierSetupAsync(currentSetup());
                // Never overwrite a later edit, even one reverting to the original value.
                if (revision != _revision) continue;
                if (saved is null)
                {
                    _failedRevision = revision;
                    return false;
                }
                _failedRevision = null;
                markSupplierSaved();
                _savedRevision = revision;
            }
            return true;
        }
        finally
        {
            _writer.Release();
        }
    }

    private async Task<BasaltManagedConfiguration?> TrySaveSupplierSetupAsync(BasaltManagedConfiguration setup)
    {
        var engine = stageSupplier();
        if (engine is null) return null;
        if (!BasaltManagedConfiguration.TryReadDraft(setup.ConfigurationJson, out var root))
        {
            reportError("无法读取现有配置结构，供应商配置未保存。");
            return null;
        }

        root["engine"] = engine;
        var candidate = setup with { ConfigurationJson = root.ToJsonString() };
        return await persist(candidate) ? candidate : null;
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
        else if (!await persist(setup))
            return;

        if (isRunning?.Invoke() != true) await apply(setup);
    }
}
