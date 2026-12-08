namespace LLMGateway.App;

/// <summary>The shared state for all native windows, accessed from the app UI thread.</summary>
internal sealed class ElementMarkerSettings(
    Func<string, Task<string?>> readSetting,
    Func<string, string, Task> writeSetting,
    Action<Exception>? reportError = null)
{
    internal const string SettingKey = "ElementMarker.Enabled";

    private bool _enabled;
    private bool _loading;

    // Don't allow the shortcut until we know it wasn't disabled on this device.
    internal bool IsEnabled => IsLoaded && _enabled;
    internal bool IsLoaded { get; private set; }
    internal bool IsSaving { get; private set; }
    internal bool LoadFailed { get; private set; }
    internal bool SaveFailed { get; private set; }

    internal event Action? Changed;

    internal async Task LoadAsync()
    {
        if (_loading || IsLoaded) return;
        _loading = true;
        LoadFailed = false;
        Changed?.Invoke();

        try
        {
            var value = await readSetting(SettingKey);
            _enabled = !bool.TryParse(value, out var enabled) || enabled;
            IsLoaded = true;
        }
        catch (Exception exception)
        {
            LoadFailed = true;
            reportError?.Invoke(exception);
        }
        finally
        {
            _loading = false;
            Changed?.Invoke();
        }
    }

    internal async Task SetEnabledAsync(bool isEnabled)
    {
        // The switch only accepts edits after the first read and one at a time.
        // A slow startup read cannot overwrite an edit, nor can writes complete out of order.
        if (!IsLoaded || IsSaving || _enabled == isEnabled) return;
        var previous = _enabled;
        IsSaving = true;
        SaveFailed = false;
        _enabled = isEnabled;
        Changed?.Invoke();

        try
        {
            await writeSetting(SettingKey, isEnabled ? "true" : "false");
        }
        catch (Exception exception)
        {
            _enabled = previous;
            SaveFailed = true;
            reportError?.Invoke(exception);
        }
        finally
        {
            IsSaving = false;
            Changed?.Invoke();
        }
    }
}
