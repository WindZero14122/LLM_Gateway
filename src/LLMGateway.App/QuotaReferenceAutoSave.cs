namespace LLMGateway.App;

internal enum QuotaReferenceSaveResult
{
    NoChanges,
    Saved,
    Failed
}

internal sealed class QuotaReferenceAutoSave
{
    private readonly object _sync = new();
    private bool _hasPendingChanges;
    private TaskCompletionSource<QuotaReferenceSaveResult>? _inFlightSave;

    public bool HasPendingChanges
    {
        get { lock (_sync) return _hasPendingChanges; }
    }

    public bool IsSaving
    {
        get { lock (_sync) return _inFlightSave is not null; }
    }

    public void MarkPending()
    {
        lock (_sync) _hasPendingChanges = true;
    }

    public void MarkPersisted()
    {
        lock (_sync) _hasPendingChanges = false;
    }

    public async Task<QuotaReferenceSaveResult> SaveAsync(Func<Task> persistAsync)
    {
        ArgumentNullException.ThrowIfNull(persistAsync);

        var saved = false;
        while (true)
        {
            Task<QuotaReferenceSaveResult>? waitForSave = null;
            TaskCompletionSource<QuotaReferenceSaveResult>? owner = null;
            lock (_sync)
            {
                if (_inFlightSave is not null)
                {
                    waitForSave = _inFlightSave.Task;
                }
                else if (!_hasPendingChanges)
                {
                    return saved ? QuotaReferenceSaveResult.Saved : QuotaReferenceSaveResult.NoChanges;
                }
                else
                {
                    owner = new TaskCompletionSource<QuotaReferenceSaveResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                    _inFlightSave = owner;
                    _hasPendingChanges = false;
                }
            }

            if (waitForSave is not null)
            {
                var inFlightResult = await waitForSave;
                if (inFlightResult == QuotaReferenceSaveResult.Failed)
                {
                    return QuotaReferenceSaveResult.Failed;
                }

                saved |= inFlightResult == QuotaReferenceSaveResult.Saved;
                continue;
            }

            QuotaReferenceSaveResult result;
            try
            {
                await persistAsync();
                result = QuotaReferenceSaveResult.Saved;
            }
            catch
            {
                result = QuotaReferenceSaveResult.Failed;
            }

            lock (_sync)
            {
                if (result == QuotaReferenceSaveResult.Failed)
                {
                    _hasPendingChanges = true;
                }

                owner!.TrySetResult(result);
                _inFlightSave = null;
            }

            if (result == QuotaReferenceSaveResult.Failed)
            {
                return result;
            }

            saved = true;
        }
    }
}
