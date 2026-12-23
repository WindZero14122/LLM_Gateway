using System.Text.Json.Nodes;
using LLMGateway.App;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Server.Basalt;

namespace LLMGateway.Tests;

public sealed class BasaltDeploymentCoordinatorTests
{
    private readonly List<string> _events = [];
    private BasaltManagedConfiguration _saved = new(
        Path.GetFullPath("basalt.exe"),
        new JsonObject
        {
            ["version"] = 2,
            ["engine"] = new JsonObject { ["max-context"] = 32768 },
            ["models"] = new JsonArray(new JsonObject
            {
                ["alias"] = "model",
                ["model"] = Path.GetFullPath("test.basalt"),
                ["max-context"] = 262144
            })
        }.ToJsonString(), "model", false);
    private int? _input = 131072;
    private bool _dirty = true;
    private bool _writable = true;
    private bool _validFiles = true;
    private Func<Task>? _delayWrite;
    private readonly BasaltDeploymentCoordinator _flow;

    public BasaltDeploymentCoordinatorTests()
    {
        _flow = new(() => _saved, () => _dirty,
            () =>
            {
                _events.Add("stage");
                return _input is int context ? new JsonObject { ["max-context"] = context } : null;
            },
            () => { _dirty = false; _events.Add("mark"); },
            async candidate =>
            {
                _events.Add("persist");
                if (_delayWrite is not null) await _delayWrite();
                if (!_writable) return false;
                _saved = candidate;
                return true;
            },
            _ => _events.Add("invalid"));
    }

    private Task ToggleAsync(bool running = false) => _flow.ToggleAsync(running,
        () => { _events.Add("stop"); return Task.CompletedTask; },
        () => { _events.Add("preflight"); return Task.FromResult(_validFiles); },
        setup =>
        {
            Assert.Same(_saved, setup);
            Assert.Equal("model", setup.ActiveModelAlias);
            var launch = setup.CreateLaunchConfiguration(18082, checkFiles: false);
            _events.Add("start:" + (setup.UseModelConfiguration == true
                ? launch["models"]![0]!["max-context"]!.GetValue<int>()
                : launch["engine"]!["max-context"]!.GetValue<int>()));
            return Task.CompletedTask;
        });

    [Theory]
    [InlineData(0, false, "部署")]
    [InlineData(0, true, "卸载")]
    [InlineData(1, false, "部署中…")]
    [InlineData(1, true, "部署中…")]
    [InlineData(2, true, "卸载中…")]
    [InlineData(2, false, "卸载中…")]
    public void ButtonCaptionFollowsExplicitOperationNotChangingRuntimeState(int action, bool running, string expected)
    {
        Assert.Equal(expected, BasaltDeploymentCoordinator.GetToggleCaption((BasaltRuntimeAction)action, running));
    }

    [Fact]
    public async Task DirtySupplierPersistsBeforeStart()
    {
        await ToggleAsync();
        Assert.Equal(["preflight", "stage", "persist", "mark", "start:131072"], _events);
        Assert.False(_flow.HasPendingChanges);
    }

    [Fact]
    public async Task CleanSupplierPersistsResolvedSourceAndAlias()
    {
        _dirty = false;
        await ToggleAsync();
        Assert.Equal(["preflight", "persist", "start:32768"], _events);
    }

    [Fact]
    public async Task ModelUsesSavedProfileAndNeverStagesSupplier()
    {
        _saved = _saved with { UseModelConfiguration = true };
        _input = null;
        await ToggleAsync();
        Assert.Equal(["preflight", "persist", "start:262144"], _events);
        Assert.True(_flow.HasPendingChanges);
    }

    [Fact]
    public async Task RunningInstanceOnlyStops()
    {
        await ToggleAsync(running: true);
        Assert.Equal(["stop"], _events);
        Assert.True(_flow.HasPendingChanges);
    }

    [Fact]
    public async Task InvalidOrFailedSaveNeverStartsAndCanRetry()
    {
        _validFiles = false;
        await ToggleAsync();
        Assert.Equal(["preflight"], _events);
        _validFiles = true;
        _events.Clear();
        _input = null;
        await ToggleAsync();
        Assert.Equal(["preflight", "stage"], _events);
        _events.Clear();
        _input = 65536;
        _writable = false;
        await ToggleAsync();
        Assert.Equal(["preflight", "stage", "persist"], _events);
        Assert.True(_flow.HasPendingChanges);
        _writable = true;
        Assert.True(await _flow.FlushAsync());
        Assert.False(_flow.HasPendingChanges);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailedLeaveFlushCannotBeRetriedByPendingTimerBeforeDiscard(bool timerAlreadyQueued)
    {
        var write = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var timer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var timerObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _delayWrite = () => write.Task;
        _writable = false;
        var pending = _flow.AfterEditAsync(() => { timerObserved.TrySetResult(); return true; }, () => timer.Task);
        var leaving = _flow.FlushAsync();
        if (timerAlreadyQueued)
        {
            timer.SetResult();
            await timerObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        write.SetResult();
        Assert.False(await leaving);
        _writable = true;
        timer.TrySetResult();
        await pending;
        Assert.Equal(["stage", "persist"], _events);
        Assert.True(_flow.HasPendingChanges);
        _flow.DiscardPendingChanges(json =>
        {
            _input = JsonNode.Parse(json)!["engine"]!["max-context"]!.GetValue<int>();
            _dirty = false;
        });
        Assert.Equal(32768, _input);
        Assert.False(_flow.HasPendingChanges);
        Assert.Equal(32768, SavedSupplierContext());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExplicitDeployOrNewRevisionCanRetryFailedSave(bool deploy)
    {
        _writable = false;
        await _flow.AfterEditAsync(() => true, () => Task.CompletedTask);
        Assert.True(_flow.HasPendingChanges);
        _writable = true;
        _events.Clear();
        if (deploy)
        {
            await ToggleAsync();
            Assert.Equal(["preflight", "stage", "persist", "mark", "start:131072"], _events);
        }
        else
        {
            _input = 65536;
            await _flow.AfterEditAsync(() => true, () => Task.CompletedTask);
            Assert.Equal(["stage", "persist", "mark"], _events);
            Assert.Equal(65536, SavedSupplierContext());
        }
        Assert.False(_flow.HasPendingChanges);
    }

    [Fact]
    public async Task LateTimerCannotDuplicateLeavePageFlush()
    {
        var delay = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = _flow.AfterEditAsync(() => true, () => delay.Task);
        _input = 65536;
        var second = _flow.AfterEditAsync(() => true, () => delay.Task);
        Assert.True(await _flow.FlushAsync());
        delay.SetResult();
        await Task.WhenAll(first, second);
        Assert.Equal(["stage", "persist", "mark"], _events);
        Assert.Equal(65536, SavedSupplierContext());
    }

    [Theory]
    [InlineData(65536)]
    [InlineData(32768)]
    public async Task EditsDuringSlowWriteAreSavedInOrderWithoutMarkingStaleForm(int latest)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _delayWrite = () => gate.Task;
        var first = _flow.AfterEditAsync(() => true, () => Task.CompletedTask);
        Assert.Equal(["stage", "persist"], _events);
        _input = latest;
        _dirty = latest != 32768;
        var second = _flow.AfterEditAsync(() => true, () => Task.CompletedTask);
        var leave = _flow.FlushAsync();
        Assert.False(leave.IsCompleted);
        gate.SetResult();
        await Task.WhenAll(first, second, leave);
        Assert.True(await leave);
        Assert.Equal(["stage", "persist", "stage", "persist", "mark"], _events);
        Assert.Equal(latest, SavedSupplierContext());
        Assert.False(_flow.HasPendingChanges);
    }

    [Fact]
    public async Task DeferredEditNeverStartsOrRestartsAndKeepsIndependentModel()
    {
        _saved = _saved with { UseModelConfiguration = true };
        await _flow.AfterEditAsync(() => false, () => Task.CompletedTask);
        Assert.Empty(_events);
        Assert.True(_flow.HasPendingChanges);
        Assert.True(await _flow.FlushAsync());
        Assert.Equal(["stage", "persist", "mark"], _events);
        Assert.Equal(131072, SavedSupplierContext());
        _events.Clear();
        await ToggleAsync();
        Assert.Equal(["preflight", "persist", "start:262144"], _events);
    }

    [Fact]
    public async Task InvalidLastEditDuringSaveCannotStartOlderSupplierConfig()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _delayWrite = () => gate.Task;
        var first = _flow.AfterEditAsync(() => true, () => Task.CompletedTask);
        _input = null;
        await _flow.AfterEditAsync(() => false, () => Task.CompletedTask);
        gate.SetResult();
        await first;
        Assert.True(_flow.HasPendingChanges);
        Assert.Equal(["stage", "persist", "stage"], _events);
        _events.Clear();
        await ToggleAsync();
        Assert.Equal(["preflight", "stage"], _events);
        Assert.True(_flow.HasPendingChanges);
    }

    [Fact]
    public async Task DiscardAfterInvalidFollowupShowsAndLaunchesLastPersistedRevision()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _delayWrite = () => gate.Task;
        var first = _flow.AfterEditAsync(() => true, () => Task.CompletedTask);
        _input = null;
        await _flow.AfterEditAsync(() => false, () => Task.CompletedTask);
        gate.SetResult();
        await first;
        Assert.True(_flow.HasPendingChanges);
        Assert.False(await _flow.FlushAsync());
        _flow.DiscardPendingChanges(json =>
        {
            _input = JsonNode.Parse(json)!["engine"]!["max-context"]!.GetValue<int>();
            _dirty = false;
        });
        Assert.Equal(131072, _input);
        Assert.False(_flow.HasPendingChanges);
        _events.Clear();
        await ToggleAsync();
        Assert.Equal(["preflight", "persist", "start:131072"], _events);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BusyActionDoesNotFlushSupplierOnUnloadOrModelDeploy(bool unloading)
    {
        _saved = _saved with { UseModelConfiguration = true };
        var actionGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var retryGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var timer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var retryStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var count = 0;
        var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = _flow.AfterEditAsync(() => { observed.TrySetResult(); return true; }, () =>
        {
            if (++count == 1) return timer.Task;
            retryStarted.TrySetResult();
            return retryGate.Task;
        });
        var action = _flow.RunEditorActionAsync(() => _flow.ToggleAsync(unloading,
            () => actionGate.Task, () => Task.FromResult(true), _ => actionGate.Task));
        timer.SetResult();
        await observed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        actionGate.SetException(new InvalidOperationException("action failed"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => action);
        await retryStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(unloading ? Array.Empty<string>() : ["persist"], _events);
        Assert.True(_flow.HasPendingChanges);
        _events.Clear();
        retryGate.SetResult();
        await pending;
        Assert.Equal(["stage", "persist", "mark"], _events);
    }

    [Fact]
    public async Task ExpiredUnloadIntentIsNotConvertedToStartAfterWaitingForSave()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _delayWrite = () => gate.Task;
        var pending = _flow.AfterEditAsync(() => true, () => Task.CompletedTask);
        var running = true;
        var unloadRequested = running;
        var operation = _flow.RunEditorActionAsync(() => _flow.ToggleAsync(unloadRequested,
            () => throw new InvalidOperationException("already stopped"),
            () => throw new InvalidOperationException("unexpected deployment"),
            _ => throw new InvalidOperationException("unexpected start"), () => running));
        running = false;
        gate.SetResult();
        await Task.WhenAll(pending, operation);
        Assert.Equal(["stage", "persist", "mark"], _events);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SelectionHoldsEditorAndRestoresDatabaseOnFailure(bool failDatabase)
    {
        StoredProviderModel[] rows = [
            new("a", "p", "A", "A", "{}", true, 1),
            new("b", "p", "B", "B", "{}", false, 2)
        ];
        var db = rows.ToDictionary(row => row.Id);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var action = _flow.RunEditorActionAsync(async () =>
        {
            var saved = await BasaltDeploymentCoordinator.TrySaveSelectionAsync(rows,
                async row =>
                {
                    await gate.Task;
                    if (failDatabase && row.Id == "b" && row.Enabled) throw new IOException();
                    db[row.Id] = row;
                }, () => Task.FromResult(false));
            Assert.False(saved);
        });
        await _flow.RunEditorActionAsync(() => ToggleAsync());
        Assert.Empty(_events);
        gate.SetResult();
        if (failDatabase)
            await Assert.ThrowsAsync<IOException>(() => action);
        else
            await action;
        Assert.Equal(rows[0], db["a"]);
        Assert.Equal(rows[1], db["b"]);
    }

    [Fact]
    public async Task ServerEditsSaveWithModelProfileEvenWhenSupplierDraftIsInvalid()
    {
        var serverDirty = true;
        var serverSaved = false;
        var serverValue = "on";
        var saved = _saved with { UseModelConfiguration = true };
        var flow = new BasaltDeploymentCoordinator(
            () => saved,
            hasSupplierEdits: () => true,
            stageSupplier: () => throw new InvalidOperationException("Should not stage unused invalid engine draft"),
            markSupplierSaved: () => throw new InvalidOperationException("Should not mark supplier saved"),
            persist: candidate =>
            {
                saved = candidate;
                return Task.FromResult(true);
            },
            reportError: _ => _events.Add("invalid"),
            hasServerEdits: () => serverDirty,
            stageServer: () => new JsonObject { ["more-samplers"] = serverValue },
            markServerSaved: () =>
            {
                serverDirty = false;
                serverSaved = true;
            });

        await flow.ToggleAsync(
            running: false,
            unload: () => Task.CompletedTask,
            preflight: () => Task.FromResult(true),
            apply: setup =>
            {
                var launch = setup.CreateLaunchConfiguration(18082, checkFiles: false);
                Assert.Equal("on", launch["server"]!["more-samplers"]!.GetValue<string>());
                Assert.Equal(262144, launch["models"]![0]!["max-context"]!.GetValue<int>());
                return Task.CompletedTask;
            });

        Assert.True(serverSaved);
        Assert.False(serverDirty);
        Assert.True(flow.HasPendingChanges); // Unused engine draft remains dirty.
    }

    [Fact]
    public async Task ServerAndSupplierEditsFlushTogetherAndDoNotOverwriteEachOther()
    {
        var supplierDirty = true;
        var serverDirty = true;
        var saved = _saved;
        var flow = new BasaltDeploymentCoordinator(
            () => saved,
            hasSupplierEdits: () => supplierDirty,
            stageSupplier: () => new JsonObject { ["max-context"] = 65536 },
            markSupplierSaved: () => supplierDirty = false,
            persist: candidate =>
            {
                saved = candidate;
                return Task.FromResult(true);
            },
            reportError: _ => _events.Add("invalid"),
            hasServerEdits: () => serverDirty,
            stageServer: () => new JsonObject { ["lazy"] = true },
            markServerSaved: () => serverDirty = false);

        Assert.True(await flow.FlushAsync());
        Assert.False(supplierDirty);
        Assert.False(serverDirty);
        Assert.False(flow.HasPendingChanges);
        var root = JsonNode.Parse(saved.ConfigurationJson)!;
        Assert.Equal(65536, root["engine"]!["max-context"]!.GetValue<int>());
        Assert.True(root["server"]!["lazy"]!.GetValue<bool>());
    }

    private int SavedSupplierContext() =>
        JsonNode.Parse(_saved.ConfigurationJson)!["engine"]!["max-context"]!.GetValue<int>();

    [Fact]
    public async Task BasaltModelEditClosesAndReleasesDialogGateBeforePostSaveRefreshShowsDialog()
    {
        var gate = new DialogSerialGateCoordinator();
        var xamlRootKey = new object();
        var flow = new BasaltModelEditSaveFlow();
        var events = new List<string>();
        var primaryButtonEnabled = true;
        var cancelRequested = false;
        var editDialogClosed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var nestedDialogShown = false;

        // Simulate GatewayDialog.ShowWorkAsync holding the per-XamlRoot serial gate while the modal is open.
        var editDialogTask = gate.RunAsync(xamlRootKey, async () =>
        {
            // Simulate PrimaryButtonClick running in a fresh UI event context (no AsyncLocal HeldGate).
            var clickTask = Task.Run(() => flow.TrySaveAsync(
                saveDraftAsync: () =>
                {
                    events.Add("saveDraft");
                    return Task.FromResult(new BasaltModelSaveResult(true, SavedAlias: "qwen", SavedContextTokens: 65536));
                },
                upsertModelAsync: _ =>
                {
                    events.Add("upsertModel");
                    return Task.CompletedTask;
                },
                setError: message =>
                {
                    if (!string.IsNullOrEmpty(message)) events.Add("error:" + message);
                },
                setPrimaryButtonEnabled: enabled => primaryButtonEnabled = enabled,
                cancelClose: () => cancelRequested = true,
                completeDeferral: () =>
                {
                    events.Add("completeDeferral");
                    editDialogClosed.SetResult(true);
                }));

            var saved = await clickTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(saved);
            await editDialogClosed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(cancelRequested);
            Assert.False(flow.IsSaving);
            Assert.True(flow.IsSaved);
            Assert.False(primaryButtonEnabled);
            return "closed";
        });

        Assert.Equal("closed", await editDialogTask.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(gate.HasActive(xamlRootKey));

        // Now run post-close refresh after the edit dialog has fully closed and released the gate.
        Exception? reportedRefreshFailure = null;
        await flow.RunPostCloseRefreshAsync(
            reloadAsync: () =>
            {
                events.Add("reload");
                return Task.CompletedTask;
            },
            refreshCodexCatalogAsync: async () =>
            {
                events.Add("refreshCodex");
                // Simulates SynchronizeCodexIntegrationAsync triggering ShowMessageAsync via GatewayDialog.
                nestedDialogShown = await gate.RunAsync(xamlRootKey, () =>
                {
                    events.Add("nestedDialog");
                    return Task.FromResult(true);
                });
            },
            onRefreshFailure: ex => reportedRefreshFailure = ex).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(nestedDialogShown);
        Assert.Null(reportedRefreshFailure);
        Assert.False(gate.HasActive(xamlRootKey));
        Assert.Equal(["saveDraft", "upsertModel", "completeDeferral", "reload", "refreshCodex", "nestedDialog"], events);
    }

    [Fact]
    public async Task BasaltModelEditPostCloseRefreshFailureDoesNotRollbackOrThrow()
    {
        var flow = new BasaltModelEditSaveFlow();
        var reverted = false;
        Exception? reported = null;

        var saved = await flow.TrySaveAsync(
            saveDraftAsync: () => Task.FromResult(new BasaltModelSaveResult(
                true,
                RevertSaveAsync: () =>
                {
                    reverted = true;
                    return Task.CompletedTask;
                })),
            upsertModelAsync: _ => Task.CompletedTask,
            setError: _ => { },
            setPrimaryButtonEnabled: _ => { },
            cancelClose: () => { },
            completeDeferral: () => { });

        Assert.True(saved);
        await flow.RunPostCloseRefreshAsync(
            reloadAsync: () => Task.CompletedTask,
            refreshCodexCatalogAsync: () => Task.FromException(new InvalidOperationException("refresh boom")),
            onRefreshFailure: ex => reported = ex);

        Assert.False(reverted);
        Assert.True(flow.IsSaved);
        Assert.IsType<InvalidOperationException>(reported);
    }

    [Fact]
    public async Task BasaltModelEditDraftFailureKeepsDialogOpenRestoresButtonAndAllowsCancel()
    {
        var flow = new BasaltModelEditSaveFlow();
        var events = new List<string>();
        var buttonStates = new List<bool>();
        string? lastError = null;
        var upsertCalled = false;

        var saved = await flow.TrySaveAsync(
            saveDraftAsync: () => Task.FromResult(new BasaltModelSaveResult(false, "别名重复。")),
            upsertModelAsync: _ =>
            {
                upsertCalled = true;
                return Task.CompletedTask;
            },
            setError: message =>
            {
                if (!string.IsNullOrEmpty(message)) lastError = message;
            },
            setPrimaryButtonEnabled: enabled => buttonStates.Add(enabled),
            cancelClose: () => events.Add("cancelClose"),
            completeDeferral: () => events.Add("completeDeferral"));

        Assert.False(saved);
        Assert.False(upsertCalled);
        Assert.False(flow.IsSaved);
        Assert.False(flow.IsSaving); // Closing handler allows clicking Cancel.
        Assert.Equal("别名重复。", lastError);
        Assert.Equal([false, true], buttonStates);
        Assert.Equal(["cancelClose", "completeDeferral"], events);
    }

    [Fact]
    public async Task BasaltModelEditUpsertExceptionRevertsDraftRestoresButtonAndAllowsCancel()
    {
        var flow = new BasaltModelEditSaveFlow();
        var events = new List<string>();
        var buttonStates = new List<bool>();
        string? lastError = null;

        var saved = await flow.TrySaveAsync(
            saveDraftAsync: () => Task.FromResult(new BasaltModelSaveResult(
                true,
                RevertSaveAsync: () =>
                {
                    events.Add("revertDraft");
                    return Task.CompletedTask;
                })),
            upsertModelAsync: _ =>
            {
                events.Add("upsertThrow");
                return Task.FromException(new IOException("db locked"));
            },
            setError: message =>
            {
                if (!string.IsNullOrEmpty(message)) lastError = message;
            },
            setPrimaryButtonEnabled: enabled => buttonStates.Add(enabled),
            cancelClose: () => events.Add("cancelClose"),
            completeDeferral: () => events.Add("completeDeferral"));

        Assert.False(saved);
        Assert.False(flow.IsSaved);
        Assert.False(flow.IsSaving); // Closing handler allows clicking Cancel.
        Assert.Equal("配置未保存，请重试。", lastError);
        Assert.Equal([false, true], buttonStates);
        Assert.Equal(["upsertThrow", "revertDraft", "cancelClose", "completeDeferral"], events);
    }

    [Fact]
    public void DialogDeferralsDoNotInvokeReloadOrModalHelpers()
    {
        var repoRoot = FindRepositoryRoot();
        var mainPage = File.ReadAllText(Path.Combine(repoRoot, "src", "LLMGateway.App", "MainPage.xaml.cs"));
        var codexIntegration = File.ReadAllText(Path.Combine(repoRoot, "src", "LLMGateway.App", "MainPage.CodexIntegration.cs"));

        var basaltHandlerStart = mainPage.IndexOf("var basaltSaveFlow = new BasaltModelEditSaveFlow();", StringComparison.Ordinal);
        Assert.True(basaltHandlerStart >= 0);
        var basaltShowDialog = mainPage.IndexOf("var dialogResult = await GatewayDialog.ShowWorkAsync(dialog, XamlRoot);", basaltHandlerStart, StringComparison.Ordinal);
        Assert.True(basaltShowDialog > basaltHandlerStart);
        var basaltDeferralBlock = mainPage[basaltHandlerStart..basaltShowDialog];

        Assert.DoesNotContain("ReloadAsync(", basaltDeferralBlock, StringComparison.Ordinal);
        Assert.DoesNotContain("RefreshCodexCatalogAfterModelSaveAsync(", basaltDeferralBlock, StringComparison.Ordinal);
        Assert.DoesNotContain("AfterSaveAsync(", basaltDeferralBlock, StringComparison.Ordinal);
        Assert.DoesNotContain("ShowMessageAsync(", basaltDeferralBlock, StringComparison.Ordinal);
        Assert.DoesNotContain("GatewayDialog.Show", basaltDeferralBlock, StringComparison.Ordinal);

        var importHandlerStart = mainPage.IndexOf("dialog.Closed += (_, _) => dialogClosed = true;", StringComparison.Ordinal);
        Assert.True(importHandlerStart >= 0);
        var importShowDialog = mainPage.IndexOf("var showTask = GatewayDialog.ShowWorkAsync(dialog, XamlRoot);", importHandlerStart, StringComparison.Ordinal);
        Assert.True(importShowDialog > importHandlerStart);
        var importDeferralBlock = mainPage[importHandlerStart..importShowDialog];

        Assert.DoesNotContain("AfterSaveAsync(", importDeferralBlock, StringComparison.Ordinal);
        Assert.DoesNotContain("ReloadAsync(", importDeferralBlock, StringComparison.Ordinal);
        Assert.DoesNotContain("ShowMessageAsync(", importDeferralBlock, StringComparison.Ordinal);

        Assert.Contains("interactiveDialogs: origin != CodexCatalogSyncOrigin.Normal", codexIntegration, StringComparison.Ordinal);
        Assert.Contains("if (origin == CodexCatalogSyncOrigin.Normal && !SubagentConfiguration.IsLoaded)", codexIntegration, StringComparison.Ordinal);
    }

    private static string FindRepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "LLMGateway.slnx")))
        {
            dir = dir.Parent;
        }
        return dir?.FullName ?? throw new DirectoryNotFoundException("Could not locate repository root.");
    }
}
