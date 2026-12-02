using System.ComponentModel;
using System.Runtime.CompilerServices;
using LLMGateway.Infrastructure.Persistence;
using Microsoft.UI.Xaml;

namespace LLMGateway.App;

public sealed class ProviderCredentialRow : INotifyPropertyChanged
{
    private bool _isEnabled;
    private bool _isPrimary;
    private bool _isTesting;
    private bool _isMigrationLocked;
    private bool _hasMultipleRows;
    private string _alias;
    private string _statusText;
    private string? _checkBlockedReason;

    public ProviderCredentialRow(
        StoredProviderCredential credential,
        string statusText,
        bool isPrimary,
        bool hasMultipleRows,
        bool isMigrationLocked,
        bool isTesting)
    {
        Credential = credential;
        _alias = credential.Alias;
        _statusText = statusText;
        _isEnabled = credential.Enabled;
        _isPrimary = isPrimary;
        _hasMultipleRows = hasMultipleRows;
        _isMigrationLocked = isMigrationLocked;
        _isTesting = isTesting;
    }

    public StoredProviderCredential Credential { get; private set; }
    public string CredentialId => Credential.Id;
    public string Alias
    {
        get => _alias;
        set => SetField(ref _alias, value, nameof(Alias), nameof(StatusAutomationName), nameof(EnabledAutomationName),
            nameof(PrimaryAutomationName), nameof(DragAutomationName), nameof(TestAutomationName),
            nameof(MoreAutomationName), nameof(RenameAutomationName), nameof(ReplaceAutomationName), nameof(DeleteAutomationName));
    }
    public string StatusText
    {
        get => _statusText;
        set => SetField(ref _statusText, value, nameof(StatusText), nameof(StatusAutomationName));
    }
    public bool IsEnabled
    {
        get => _isEnabled;
        set => SetField(ref _isEnabled, value, nameof(IsEnabled), nameof(ToggleText), nameof(EnabledAutomationName));
    }
    public bool IsPrimary
    {
        get => _isPrimary;
        set => SetField(ref _isPrimary, value, nameof(IsPrimary), nameof(PrimaryButtonText), nameof(CanSetPrimary), nameof(PrimaryAutomationName));
    }
    public bool CanReorder => ProviderCredentialOrderRules.CanReorder(_hasMultipleRows, _isMigrationLocked, _isTesting);
    public Visibility DragHandleVisibility => CanReorder ? Visibility.Visible : Visibility.Collapsed;
    public bool CanSetPrimary => !IsPrimary && !_isMigrationLocked && !_isTesting;
    public bool CanReplace => !_isMigrationLocked && !_isTesting;
    public bool CanDelete => !_isMigrationLocked && !_isTesting;
    public bool CanTest => !_isTesting && CheckBlockedReason is null;
    public string? CheckBlockedReason
    {
        get => _checkBlockedReason;
        set => SetField(ref _checkBlockedReason, value, nameof(CheckBlockedReason), nameof(CanTest), nameof(TestButtonText),
            nameof(TestHelpText), nameof(TestAutomationName));
    }
    public bool IsTesting
    {
        get => _isTesting;
        set => SetField(ref _isTesting, value, nameof(IsTesting), nameof(TestButtonText), nameof(DragHandleVisibility),
            nameof(CanSetPrimary), nameof(CanReplace), nameof(CanDelete), nameof(CanTest), nameof(TestAutomationName));
    }
    public bool IsMigrationLocked
    {
        get => _isMigrationLocked;
        set => SetField(ref _isMigrationLocked, value, nameof(IsMigrationLocked), nameof(DragHandleVisibility), nameof(CanSetPrimary), nameof(CanReplace), nameof(CanDelete));
    }
    public string ToggleText => IsEnabled ? "启用" : "停用";
    public string PrimaryButtonText => IsPrimary ? "主 Key" : "设为主";
    public string TestButtonText => IsTesting ? "检查中…" : CanTest ? "检查" : "待保存";
    public string TestHelpText => CheckBlockedReason ?? "检查模型列表";
    public string StatusAutomationName => $"{Alias} 检查状态：{StatusText}";
    public string EnabledAutomationName => $"{Alias} 启用状态";
    public string PrimaryAutomationName => IsPrimary ? $"{Alias} 是主 Key" : $"将 {Alias} 设为主 Key";
    public string DragAutomationName => $"拖动 {Alias} 调整顺序";
    public string TestAutomationName => IsTesting ? $"正在检查 {Alias} 的模型列表" : $"检查 {Alias} 能否读取模型列表";
    public string MoreAutomationName => $"更多 {Alias} 操作";
    public string RenameAutomationName => $"重命名 {Alias}";
    public string ReplaceAutomationName => $"替换 {Alias}";
    public string DeleteAutomationName => $"删除 {Alias}";
    public string MoreAutomationId => "ProviderCredentialMore_" + CredentialId;
    public string AliasAutomationId => "ProviderCredentialAlias_" + CredentialId;
    public string EnabledAutomationId => "ProviderCredentialEnabled_" + CredentialId;
    public string PrimaryAutomationId => "ProviderCredentialPrimary_" + CredentialId;
    public string DragAutomationId => "ProviderCredentialDrag_" + CredentialId;
    public string TestAutomationId => "ProviderCredentialTest_" + CredentialId;
    public string ReplaceAutomationId => "ProviderCredentialReplace_" + CredentialId;
    public string DeleteAutomationId => "ProviderCredentialDelete_" + CredentialId;

    public void Update(StoredProviderCredential credential, string statusText, bool isPrimary, bool hasMultipleRows, bool isMigrationLocked, bool isTesting)
    {
        Credential = credential;
        Alias = credential.Alias;
        StatusText = statusText;
        IsEnabled = credential.Enabled;
        IsPrimary = isPrimary;
        SetField(ref _hasMultipleRows, hasMultipleRows, nameof(DragHandleVisibility));
        IsMigrationLocked = isMigrationLocked;
        IsTesting = isTesting;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void SetField<T>(ref T field, T value, params string[] names)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        foreach (var name in names) Notify(name);
    }

    private void Notify([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
