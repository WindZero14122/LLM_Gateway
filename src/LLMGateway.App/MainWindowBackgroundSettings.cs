namespace LLMGateway.App;

/// <summary>Device-local appearance preference coordinator for the main window background.</summary>
internal sealed class MainWindowBackgroundSettings(
    Func<IReadOnlyList<string>, Task<IReadOnlyDictionary<string, string?>>> readSettings,
    Func<IReadOnlyDictionary<string, string>, Task> writeSettings,
    MainWindowBackgroundImageStore imageStore,
    Action<Exception>? reportError = null)
{
    private readonly Func<IReadOnlyList<string>, Task<IReadOnlyDictionary<string, string?>>> _readSettings =
        readSettings ?? throw new ArgumentNullException(nameof(readSettings));
    private readonly Func<IReadOnlyDictionary<string, string>, Task> _writeSettings =
        writeSettings ?? throw new ArgumentNullException(nameof(writeSettings));
    private readonly MainWindowBackgroundImageStore _imageStore =
        imageStore ?? throw new ArgumentNullException(nameof(imageStore));

    private bool _loading;
    private int _persistedBlurStrength = MainWindowBackgroundPolicy.DefaultBlurStrength;

    internal WindowThemeMode Theme { get; private set; } = WindowThemeMode.System;
    internal MainWindowBackgroundMode Mode { get; private set; } = MainWindowBackgroundMode.Default;
    internal WindowMaterialStyle MaterialStyle { get; private set; } = WindowMaterialStyle.Mica;
    internal int BlurStrength { get; private set; } = MainWindowBackgroundPolicy.DefaultBlurStrength;
    internal string? ImageFileName { get; private set; }
    internal string? ImageDisplayName { get; private set; }
    internal bool HasStoredImage { get; private set; }
    internal bool IsLoaded { get; private set; }
    internal bool IsSaving { get; private set; }
    internal bool LoadFailed { get; private set; }
    internal bool SaveFailed { get; private set; }
    internal bool RuntimeImageLoadFailed { get; private set; }
    internal string? StatusMessage { get; private set; }
    internal bool IsStatusError { get; private set; }
    internal long ImageRevision { get; private set; }

    internal event Action? Changed;

    // All calls originate on the UI dispatcher. Wait for an edit or an earlier load to
    // finish before re-reading; no cached appearance value is written by a refresh.
    internal async Task ReloadAfterSyncAsync()
    {
        while (_loading || IsSaving)
        {
            var idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnChange() { if (!_loading && !IsSaving) idle.TrySetResult(); }
            Changed += OnChange;
            try { OnChange(); await idle.Task; } finally { Changed -= OnChange; }
        }
        IsLoaded = false;
        await LoadAsync();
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
            var values = await _readSettings(MainWindowBackgroundPolicy.AllSettingKeys);
            values.TryGetValue(MainWindowBackgroundPolicy.ThemeSettingKey, out var rawTheme);
            values.TryGetValue(MainWindowBackgroundPolicy.ModeSettingKey, out var rawMode);
            values.TryGetValue(MainWindowBackgroundPolicy.MaterialStyleSettingKey, out var rawMaterialStyle);
            values.TryGetValue(MainWindowBackgroundPolicy.BlurStrengthSettingKey, out var rawBlurStrength);
            values.TryGetValue(MainWindowBackgroundPolicy.ImageFileSettingKey, out var rawFile);
            values.TryGetValue(MainWindowBackgroundPolicy.ImageDisplayNameSettingKey, out var rawDisplayName);

            Theme = MainWindowBackgroundPolicy.ParseTheme(rawTheme);
            Mode = MainWindowBackgroundPolicy.ParseMode(rawMode);
            MaterialStyle = MainWindowBackgroundPolicy.ParseMaterialStyle(rawMaterialStyle);
            BlurStrength = MainWindowBackgroundPolicy.ParseBlurStrength(rawBlurStrength);
            _persistedBlurStrength = BlurStrength;

            var trimmedFile = string.IsNullOrWhiteSpace(rawFile) ? null : rawFile.Trim();
            var resolvedPath = _imageStore.TryResolveStoredImagePath(trimmedFile);
            if (resolvedPath is not null)
            {
                ImageFileName = trimmedFile;
                ImageDisplayName = string.IsNullOrWhiteSpace(rawDisplayName)
                    ? MainWindowBackgroundImageStore.SanitizeDisplayName(trimmedFile)
                    : MainWindowBackgroundImageStore.SanitizeDisplayName(rawDisplayName);
                HasStoredImage = true;
            }
            else
            {
                ImageFileName = null;
                ImageDisplayName = null;
                HasStoredImage = false;
            }

            RuntimeImageLoadFailed = false;
            ImageRevision++;
            IsLoaded = true;
        }
        catch (Exception exception)
        {
            Theme = WindowThemeMode.System;
            Mode = MainWindowBackgroundMode.Default;
            MaterialStyle = WindowMaterialStyle.Mica;
            BlurStrength = MainWindowBackgroundPolicy.DefaultBlurStrength;
            _persistedBlurStrength = MainWindowBackgroundPolicy.DefaultBlurStrength;
            ImageFileName = null;
            ImageDisplayName = null;
            HasStoredImage = false;
            RuntimeImageLoadFailed = false;
            LoadFailed = true;
            StatusMessage = MainWindowBackgroundPolicy.LoadFailedNotice;
            IsStatusError = true;
            reportError?.Invoke(exception);
        }
        finally
        {
            _loading = false;
            Changed?.Invoke();
        }
    }

    internal async Task<bool> SetThemeAsync(WindowThemeMode theme)
    {
        if (!IsLoaded || IsSaving || !Enum.IsDefined(theme))
            return false;

        if (Theme == theme && !SaveFailed && !IsStatusError)
            return true;

        var previous = Theme;
        IsSaving = true;
        SaveFailed = false;
        StatusMessage = null;
        IsStatusError = false;
        Theme = theme;
        Changed?.Invoke();

        try
        {
            await _writeSettings(new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [MainWindowBackgroundPolicy.ThemeSettingKey] = MainWindowBackgroundPolicy.SerializeTheme(theme)
            });
            return true;
        }
        catch (Exception exception)
        {
            Theme = previous;
            SaveFailed = true;
            StatusMessage = MainWindowBackgroundPolicy.SaveFailedNotice;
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

    internal async Task<bool> SetModeAsync(MainWindowBackgroundMode mode)
    {
        if (!IsLoaded || IsSaving)
            return false;

        if (mode == MainWindowBackgroundMode.LocalImage && !HasStoredImage)
            return false;

        if (Mode == mode && !SaveFailed && !IsStatusError)
            return true;

        var previousMode = Mode;
        var previousStatus = StatusMessage;
        var previousStatusError = IsStatusError;

        IsSaving = true;
        SaveFailed = false;
        StatusMessage = null;
        IsStatusError = false;
        Mode = mode;
        Changed?.Invoke();

        try
        {
            await _writeSettings(new Dictionary<string,string> { [MainWindowBackgroundPolicy.ModeSettingKey] = MainWindowBackgroundPolicy.SerializeMode(mode) });
            return true;
        }
        catch (Exception exception)
        {
            Mode = previousMode;
            SaveFailed = true;
            StatusMessage = MainWindowBackgroundPolicy.SaveFailedNotice;
            IsStatusError = true;
            reportError?.Invoke(exception);
            return false;
        }
        finally
        {
            IsSaving = false;
            if (!SaveFailed && previousStatus is not null && previousStatusError && StatusMessage is null)
            {
                // Cleared transient validation error once mode switch succeeded.
            }
            Changed?.Invoke();
        }
    }

    internal async Task<bool> SetMaterialStyleAsync(WindowMaterialStyle materialStyle)
    {
        if (!IsLoaded || IsSaving)
            return false;

        if (MaterialStyle == materialStyle && !SaveFailed && !IsStatusError)
            return true;

        var previousStyle = MaterialStyle;

        IsSaving = true;
        SaveFailed = false;
        StatusMessage = null;
        IsStatusError = false;
        MaterialStyle = materialStyle;
        Changed?.Invoke();

        try
        {
            await _writeSettings(new Dictionary<string,string> { [MainWindowBackgroundPolicy.MaterialStyleSettingKey] = MainWindowBackgroundPolicy.SerializeMaterialStyle(materialStyle) });
            return true;
        }
        catch (Exception exception)
        {
            MaterialStyle = previousStyle;
            SaveFailed = true;
            StatusMessage = MainWindowBackgroundPolicy.SaveFailedNotice;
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

    internal void PreviewBlurStrength(int blurStrength)
    {
        if (!IsLoaded)
            return;

        var clamped = MainWindowBackgroundPolicy.ClampBlurStrength(blurStrength);
        if (BlurStrength == clamped)
            return;

        BlurStrength = clamped;
        Changed?.Invoke();
    }

    internal async Task<bool> SetBlurStrengthAsync(int blurStrength)
    {
        if (!IsLoaded || IsSaving)
            return false;

        var clamped = MainWindowBackgroundPolicy.ClampBlurStrength(blurStrength);
        if (clamped == _persistedBlurStrength && BlurStrength == clamped && !SaveFailed && !IsStatusError)
            return true;

        var previousPersisted = _persistedBlurStrength;
        IsSaving = true;
        SaveFailed = false;
        StatusMessage = null;
        IsStatusError = false;
        BlurStrength = clamped;
        Changed?.Invoke();

        try
        {
            await _writeSettings(new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [MainWindowBackgroundPolicy.BlurStrengthSettingKey] = MainWindowBackgroundPolicy.SerializeBlurStrength(clamped)
            });
            _persistedBlurStrength = clamped;
            return true;
        }
        catch (Exception exception)
        {
            BlurStrength = previousPersisted;
            SaveFailed = true;
            StatusMessage = MainWindowBackgroundPolicy.SaveFailedNotice;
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

    internal async Task<bool> ChooseLocalImageAsync(string sourcePath, CancellationToken cancellationToken = default)
    {
        if (!IsLoaded || IsSaving)
            return false;

        IsSaving = true;
        SaveFailed = false;
        StatusMessage = null;
        IsStatusError = false;
        Changed?.Invoke();

        MainWindowBackgroundImageImportResult imported;
        try
        {
            imported = await _imageStore.ImportAsync(sourcePath, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            IsSaving = false;
            Changed?.Invoke();
            return false;
        }
        catch (Exception exception)
        {
            IsSaving = false;
            StatusMessage = MainWindowBackgroundImageStore.FormatErrorMessage(MainWindowBackgroundImageError.CorruptOrUnreadableImage);
            IsStatusError = true;
            reportError?.Invoke(exception);
            Changed?.Invoke();
            return false;
        }

        if (!imported.Succeeded || string.IsNullOrEmpty(imported.FileName))
        {
            IsSaving = false;
            StatusMessage = imported.ErrorMessage ?? MainWindowBackgroundImageStore.FormatErrorMessage(imported.Error);
            IsStatusError = true;
            Changed?.Invoke();
            return false;
        }

        var previousMode = Mode;
        var previousFileName = ImageFileName;
        var previousDisplayName = ImageDisplayName;
        var previousHasStoredImage = HasStoredImage;
        var previousRuntimeFailed = RuntimeImageLoadFailed;

        Mode = MainWindowBackgroundMode.LocalImage;
        ImageFileName = imported.FileName;
        ImageDisplayName = imported.DisplayName;
        HasStoredImage = true;
        RuntimeImageLoadFailed = false;
        ImageRevision++;
        Changed?.Invoke();

        try
        {
            await _writeSettings(ImageEdits(Mode, ImageFileName, ImageDisplayName));
            try
            {
                await Task.Run(() => _imageStore.CleanupUnusedFiles(imported.FileName), CancellationToken.None);
            }
            catch (Exception)
            {
                // Best-effort cleanup; ignore non-fatal cleanup errors.
            }
            return true;
        }
        catch (Exception exception)
        {
            Mode = previousMode;
            ImageFileName = previousFileName;
            ImageDisplayName = previousDisplayName;
            HasStoredImage = previousHasStoredImage;
            RuntimeImageLoadFailed = previousRuntimeFailed;
            ImageRevision++;
            SaveFailed = true;
            StatusMessage = MainWindowBackgroundPolicy.SaveFailedNotice;
            IsStatusError = true;
            _imageStore.DeleteStoredFileBestEffort(imported.FileName);
            reportError?.Invoke(exception);
            return false;
        }
        finally
        {
            IsSaving = false;
            Changed?.Invoke();
        }
    }

    internal async Task<bool> ClearLocalImageAsync()
    {
        if (!IsLoaded || IsSaving)
            return false;

        var previousMode = Mode;
        var previousFileName = ImageFileName;
        var previousDisplayName = ImageDisplayName;
        var previousHasStoredImage = HasStoredImage;
        var previousRuntimeFailed = RuntimeImageLoadFailed;

        IsSaving = true;
        SaveFailed = false;
        StatusMessage = null;
        IsStatusError = false;
        Mode = MainWindowBackgroundMode.Default;
        ImageFileName = null;
        ImageDisplayName = null;
        HasStoredImage = false;
        RuntimeImageLoadFailed = false;
        ImageRevision++;
        Changed?.Invoke();

        try
        {
            await _writeSettings(ImageEdits(MainWindowBackgroundMode.Default, null, null));
            try
            {
                await Task.Run(() => _imageStore.CleanupUnusedFiles(null), CancellationToken.None);
            }
            catch (Exception)
            {
                // Best-effort cleanup.
            }
            return true;
        }
        catch (Exception exception)
        {
            Mode = previousMode;
            ImageFileName = previousFileName;
            ImageDisplayName = previousDisplayName;
            HasStoredImage = previousHasStoredImage;
            RuntimeImageLoadFailed = previousRuntimeFailed;
            ImageRevision++;
            SaveFailed = true;
            StatusMessage = MainWindowBackgroundPolicy.SaveFailedNotice;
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

    internal void ReportRuntimeImageLoadResult(long revision, bool succeeded)
    {
        if (revision != ImageRevision)
            return;

        var nextFailed = !succeeded;
        if (RuntimeImageLoadFailed == nextFailed)
            return;

        RuntimeImageLoadFailed = nextFailed;
        Changed?.Invoke();
    }

    internal void RefreshStoredImageAvailability()
    {
        if (!IsLoaded || IsSaving)
            return;

        var available = _imageStore.TryResolveStoredImagePath(ImageFileName) is not null;
        if (HasStoredImage == available)
            return;

        HasStoredImage = available;
        if (!available)
        {
            ImageFileName = null;
            ImageDisplayName = null;
            ImageRevision++;
        }

        Changed?.Invoke();
    }

    private static IReadOnlyDictionary<string, string> ImageEdits(
        MainWindowBackgroundMode mode,
        string? imageFileName,
        string? imageDisplayName)
    {
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [MainWindowBackgroundPolicy.ModeSettingKey] = MainWindowBackgroundPolicy.SerializeMode(mode),
            [MainWindowBackgroundPolicy.ImageFileSettingKey] = imageFileName ?? string.Empty,
            [MainWindowBackgroundPolicy.ImageDisplayNameSettingKey] = imageDisplayName ?? string.Empty
        };
    }
}
