using LLMGateway.Infrastructure;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;

namespace LLMGateway.App;

public sealed partial class SkillsPage
{
    private SkillLibrarySnapshot? _librarySnapshot;
    private SkillMappingCoordinator? _libraryCoordinator;
    private string? _libraryStateError;
    private bool _libraryOperation;
    private bool _refreshing;
    private bool _libraryFileAction;
    private bool InCustomMode => _librarySnapshot?.State.Root is not null;
    private bool LibraryRecoveryRequired => _librarySnapshot is { State: var state } &&
        (SkillMappingCoordinator.IsInProgress(state) || state.Pending is not null);
    private bool LibraryWritesBlocked => _libraryOperation || _refreshing || _libraryFileAction || LibraryRecoveryRequired || _libraryStateError is not null;

    private SkillMappingCoordinator LibraryCoordinator => _libraryCoordinator ??= new(
        new SkillLibrarySettingsStore(GatewayDataDirectories.Default), _legacySkillStore, _codexStore, _antigravityStore, _dshStore);

    private async Task ReadLibraryStateAsync(List<string> errors)
    {
        try
        {
            _librarySnapshot = await Task.Run(() => LibraryCoordinator.Read());
            _libraryStateError = null;
            _skillStore = _librarySnapshot.State.Root is { } root ? new LocalSkillStore(root) : _legacySkillStore;
            LibraryStateText.Text = LibraryRecoveryRequired
                ? "技能库操作未完成。打开技能库设置继续或回退。"
                : InCustomMode ? "自定义库 · 开关控制网关创建的入口" : "旧共享目录模式";
        }
        catch (Exception exception)
        {
            _libraryStateError = exception.Message;
            LibraryStateText.Text = "无法读取技能库设置，写入已暂停。";
            errors.Add($"技能库设置：{exception.Message}");
        }
        NewButton.IsEnabled = ImportButton.IsEnabled = !LibraryRecoveryRequired && _libraryStateError is null;
    }

    private async Task<T> EditLibraryFilesAsync<T>(Func<LocalSkillStore, Task<T>> edit)
    {
        if (LibraryWritesBlocked || _librarySnapshot is not { } snapshot)
            throw new InvalidOperationException("技能库操作进行中，请刷新后再试。");
        var store = _skillStore;
        _libraryFileAction = true;
        try { return await LibraryCoordinator.EditFilesAsync(snapshot.Revision, () => edit(store)); }
        finally { _libraryFileAction = false; }
    }

    private void LibrarySettingsButton_Click(object sender, RoutedEventArgs e) => _ = UiAsyncEventGuard.RunSafeAsync(async () =>
    {
        if (_libraryOperation || _refreshing || _libraryFileAction || _dialogOpen || _harnessToggleInFlight) return;
        _libraryOperation = true;
        LibrarySettingsButton.IsEnabled = false;
        try
        {
            var snapshot = await Task.Run(() => LibraryCoordinator.Read());
            if (snapshot.State.Transaction is { RollingBack: true })
            {
                var result = await ShowLibraryDialogAsync("继续回退技能库？", "网关会恢复旧共享目录，并保留已备份的技能文件。", "继续回退");
                if (result == ContentDialogResult.Primary) await LibraryCoordinator.ResumeAsync(snapshot.Revision);
            }
            else if (SkillMappingCoordinator.IsInProgress(snapshot.State) || snapshot.State.Pending is not null)
            {
                var secondary = snapshot.State.Transaction is null ? string.Empty : "回退到旧模式";
                var result = await ShowLibraryDialogAsync("有未完成的技能库操作", "网关保留了操作记录。继续前会核对文件和入口，遇到冲突时会停下。", "继续操作", secondary);
                if (result == ContentDialogResult.Primary) await LibraryCoordinator.ResumeAsync(snapshot.Revision);
                if (result == ContentDialogResult.Secondary) await LibraryCoordinator.RollbackAsync(snapshot.Revision);
            }
            else if (snapshot.State.Root is { } current)
            {
                var result = await ShowLibraryDialogAsync("自定义技能库", $"当前目录：{current}\n\n回退会解除网关创建的入口，并恢复原有旧共享文件。原迁移技能如果有修改，网关会停下并提示冲突。", "回退到旧模式");
                if (result == ContentDialogResult.Primary) await LibraryCoordinator.RollbackAsync(snapshot.Revision);
            }
            else
            {
                var picker = new FolderPicker();
                picker.FileTypeFilter.Add("*");
                WinRT.Interop.InitializeWithWindow.Initialize(picker, ((App)Application.Current).MainWindowHandle);
                var folder = await picker.PickSingleFolderAsync();
                if (folder is null) return;
                var plan = await LibraryCoordinator.PreviewAsync(folder.Path);
                var items = plan.Moves.Select(move =>
                {
                    var enabled = plan.Mappings.Where(mapping => SkillLibraryPath.Same(mapping.Source, move.LibraryPath)).Select(mapping => mapping.Harness.ToString());
                    var display = string.Join("、", enabled);
                    var stub = plan.Stubs.SingleOrDefault(stub => SkillLibraryPath.Same(Path.GetFileName(stub.Source), move.Name));
                    var stubBackup = stub is null ? string.Empty : $"\n  DSH 旧占位备份：{stub.Backup}";
                    return $"{move.Name}：{(display.Length == 0 ? "不创建入口" : display)}\n  旧副本备份：{move.BackupPath}{stubBackup}";
                });
                var details = plan.Moves.Length == 0 ? "旧共享目录没有需要迁移的技能。已有自定义库技能不会自动创建入口。"
                    : $"将复制并校验 {plan.Moves.Length} 个技能的全部文件，把旧副本移出共享扫描目录，并按原开关状态创建入口。其他来源仍可能被客户端加载。\n\n" + string.Join("\n", items);
                var result = await ShowLibraryDialogAsync("预览自定义技能库", $"技能本体目录：{plan.Root}\n旧共享目录：{plan.LegacyRoot}\n\n{details}", "启用自定义库");
                if (result == ContentDialogResult.Primary) await LibraryCoordinator.ApplyAsync(plan);
            }
            await RefreshAsync();
        }
        catch (Exception exception)
        {
            await RefreshAsync();
            ShowStatus($"技能库操作已停止：{exception.Message}", InfoBarSeverity.Error);
        }
        finally
        {
            _libraryOperation = false;
            LibrarySettingsButton.IsEnabled = true;
            if (_selectedSkill is not null) UpdateDetailHarnessControls(_selectedSkill);
        }
    }, nameof(LibrarySettingsButton_Click), _ => ShowStatus("操作未能完成，请重试。", InfoBarSeverity.Error));

    private async Task<ContentDialogResult> ShowLibraryDialogAsync(string title, string text, string primary, string secondary = "")
    {
        var dialog = new ContentDialog
        {
            Title = title,
            Content = new ScrollViewer
            {
                MaxHeight = 420,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true },
            },
            PrimaryButtonText = primary,
            SecondaryButtonText = secondary,
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot,
        };
        _dialogOpen = true;
        try { return await GatewayDialog.ShowAsync(dialog); }
        finally { _dialogOpen = false; }
    }
}
