namespace LLMGateway.App;

/// <summary>Device-local persistence coordinator for app-only typography settings.</summary>
internal sealed class UiTypographySettings(
    Func<IReadOnlyList<string>, Task<IReadOnlyDictionary<string, string?>>> readSettings,
    Func<IReadOnlyDictionary<string, string>, Task> writeSettings,
    Action<Exception>? reportError = null)
{
    private readonly Func<IReadOnlyList<string>, Task<IReadOnlyDictionary<string, string?>>> _readSettings =
        readSettings ?? throw new ArgumentNullException(nameof(readSettings));
    private readonly Func<IReadOnlyDictionary<string, string>, Task> _writeSettings =
        writeSettings ?? throw new ArgumentNullException(nameof(writeSettings));

    private bool _loading;
    private bool _hasStartupSnapshot;

    internal UiTypographyPreference Current { get; private set; } = UiTypographyPreference.Default;
    internal UiTypographyPreference StartupApplied { get; private set; } = UiTypographyPreference.Default;
    internal bool IsLoaded { get; private set; }
    internal bool IsSaving { get; private set; }
    internal bool LoadFailed { get; private set; }
    internal bool SaveFailed { get; private set; }
    internal string? StatusMessage { get; private set; }
    internal bool IsStatusError { get; private set; }

    internal bool RequiresRestartForGlobalEffect
        => UiTypographyPolicy.HasPendingRestartChange(Current, StartupApplied);

    internal event Action? Changed;

    internal void ApplyStartupSnapshot(IReadOnlyDictionary<string, string?> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        var preference = ParsePreference(values);
        Current = preference;
        StartupApplied = preference;
        _hasStartupSnapshot = true;
        IsLoaded = true;
        LoadFailed = false;
        SaveFailed = false;
        StatusMessage = null;
        IsStatusError = false;
        Changed?.Invoke();
    }

    internal void MarkStartupLoadFailed(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        Current = UiTypographyPreference.Default;
        StartupApplied = UiTypographyPreference.Default;
        _hasStartupSnapshot = false;
        IsLoaded = false;
        LoadFailed = true;
        SaveFailed = false;
        StatusMessage = UiTypographyPolicy.LoadFailedNotice;
        IsStatusError = true;
        reportError?.Invoke(exception);
        Changed?.Invoke();
    }

    internal async Task LoadAsync()
    {
        if (_loading || IsLoaded)
            return;

        _loading = true;
        LoadFailed = false;
        StatusMessage = null;
        IsStatusError = false;
        Changed?.Invoke();

        try
        {
            var values = await _readSettings(UiTypographyPolicy.AllSettingKeys);
            var preference = ParsePreference(values);
            Current = preference;
            if (!_hasStartupSnapshot)
            {
                // Keep StartupApplied at Default after a failed startup read so
                // any non-default recovered preference accurately reports restart needed.
                StartupApplied = UiTypographyPreference.Default;
                _hasStartupSnapshot = true;
            }

            IsLoaded = true;
            SaveFailed = false;
        }
        catch (Exception exception)
        {
            Current = UiTypographyPreference.Default;
            LoadFailed = true;
            StatusMessage = UiTypographyPolicy.LoadFailedNotice;
            IsStatusError = true;
            reportError?.Invoke(exception);
        }
        finally
        {
            _loading = false;
            Changed?.Invoke();
        }
    }

    internal Task<bool> SetFontAsync(UiFontSelection font)
    {
        var normalized = font.Kind == UiFontSelectionKind.InstalledFamily
            ? UiFontSelection.Installed(font.FamilyName ?? string.Empty)
            : font;
        if (normalized.Kind == UiFontSelectionKind.InstalledFamily &&
            string.IsNullOrWhiteSpace(normalized.FamilyName))
        {
            return Task.FromResult(false);
        }

        return SavePreferenceAsync(Current with { Font = normalized });
    }

    internal Task<bool> SetBaseTypographyAsync(int? size, int? weight)
        => SavePreferenceAsync(Current with
        {
            BaseFontSize = size is { } s ? UiTypographyPolicy.ClampBaseFontSize(s) : Current.BaseFontSize,
            BaseFontWeight = weight is { } w ? UiTypographyPolicy.NormalizeBaseFontWeight(w) : Current.BaseFontWeight
        });

    internal Task<bool> RestoreDefaultsAsync()
        => SavePreferenceAsync(UiTypographyPreference.Default);

    private async Task<bool> SavePreferenceAsync(UiTypographyPreference next)
    {
        if (!IsLoaded || IsSaving)
            return false;

        if (Current == next && !SaveFailed && !IsStatusError)
            return true;

        var previous = Current;
        var edits = new Dictionary<string, string>(StringComparer.Ordinal);
        if (previous.Font != next.Font || SaveFailed || IsStatusError)
            edits[UiTypographyPolicy.FontFamilySettingKey] = UiTypographyPolicy.SerializeFontSelection(next.Font);
        if (previous.BaseFontSize != next.BaseFontSize || SaveFailed || IsStatusError)
            edits[UiTypographyPolicy.FontSizeSettingKey] = UiTypographyPolicy.SerializeBaseFontSize(next.BaseFontSize);
        if (previous.BaseFontWeight != next.BaseFontWeight || SaveFailed || IsStatusError)
            edits[UiTypographyPolicy.FontWeightSettingKey] = UiTypographyPolicy.SerializeBaseFontWeight(next.BaseFontWeight);

        IsSaving = true;
        SaveFailed = false;
        StatusMessage = null;
        IsStatusError = false;
        Current = next;
        Changed?.Invoke();

        try
        {
            await _writeSettings(edits);
            return true;
        }
        catch (Exception exception)
        {
            Current = previous;
            SaveFailed = true;
            StatusMessage = UiTypographyPolicy.SaveFailedNotice;
            IsStatusError = true;
            reportError?.Invoke(exception);
            return false;
        }
        finally
        {
            IsSaving = false;
            Changed?.Invoke();
        }
    }

    private static UiTypographyPreference ParsePreference(IReadOnlyDictionary<string, string?> values)
    {
        values.TryGetValue(UiTypographyPolicy.FontFamilySettingKey, out var rawFamily);
        values.TryGetValue(UiTypographyPolicy.FontSizeSettingKey, out var rawSize);
        values.TryGetValue(UiTypographyPolicy.FontWeightSettingKey, out var rawWeight);
        return new UiTypographyPreference(
            Font: UiTypographyPolicy.ParseFontSelection(rawFamily),
            BaseFontSize: UiTypographyPolicy.ParseBaseFontSize(rawSize),
            BaseFontWeight: UiTypographyPolicy.ParseBaseFontWeight(rawWeight));
    }
}
