namespace LLMGateway.App;

// WinRT settings getters and individual notifications may be unavailable independently
// (for example ERROR_NOT_FOUND on a private desktop). Never wrap dialog logic in these guards.
internal sealed class AppearanceSettingsSubscriptions(Action refresh) : IDisposable
{
    private Action? _refresh = refresh;
    private readonly List<Action> _detach = [];

    internal static T Read<T>(Func<T> read, T fallback)
    {
        try { return read(); }
        catch (Exception error) when (Unavailable(error)) { return fallback; }
    }

    internal void Listen(Action attach, Action detach)
    {
        if (_refresh is null) return;
        try { attach(); }
        catch (Exception error) when (Unavailable(error)) { return; }
        _detach.Add(detach);
    }

    // Bind WinRT delegates to this object, not to the dialog/window. Even when
    // an OS event cannot be removed, disposal releases its reference to the UI.
    internal void Changed<TSender, TArgs>(TSender sender, TArgs args)
        => Volatile.Read(ref _refresh)?.Invoke();

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _refresh, null) is null) return;
        foreach (var detach in _detach)
        {
            try { detach(); }
            catch (Exception error) when (Unavailable(error)) { }
        }
        _detach.Clear();
    }

    private static bool Unavailable(Exception error) =>
        error.HResult == unchecked((int)0x80070490) ||
        error is System.Runtime.InteropServices.COMException or InvalidOperationException or
            UnauthorizedAccessException or NotSupportedException or TypeLoadException or MissingMemberException;
}
