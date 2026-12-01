using System.ComponentModel;
using System.Runtime.CompilerServices;
using LLMGateway.Infrastructure.Persistence;

namespace LLMGateway.App;

public sealed class ProviderCredentialRow : INotifyPropertyChanged
{
    private bool _isEnabled;
    private bool _isPrimary;
    private bool _isTesting;
    private bool _isMigrationLocked;
    private string _alias;
    private string _statusText;

    public ProviderCredentialRow(
        StoredProviderCredential credential,
        string statusText,
        bool isPrimary,
        bool isFirst,
        bool isLast,
        bool isMigrationLocked,
        bool isTesting)
    {
        Credential = credential;
        _alias = credential.Alias;
        _statusText = statusText;
        _isEnabled = credential.Enabled;
        _isPrimary = isPrimary;
        IsFirst = isFirst;
        IsLast = isLast;
        _isMigrationLocked = isMigrationLocked;
        _isTesting = isTesting;
    }

    public StoredProviderCredential Credential { get; private set; }
    public string CredentialId => Credential.Id;
    public string Alias
    {
        get => _alias;
        set => SetField(ref _alias, value);
    }
    public string StatusText
    {
        get => _statusText;
        set => SetField(ref _statusText, value);
    }
    public bool IsEnabled
    {
        get => _isEnabled;
        set => SetField(ref _isEnabled, value, nameof(IsEnabled), nameof(ToggleText));
    }
    public bool IsPrimary
    {
        get => _isPrimary;
        set => SetField(ref _isPrimary, value, nameof(IsPrimary), nameof(PrimaryButtonText), nameof(CanSetPrimary));
    }
    public bool IsFirst
    {
        get => _isFirst;
        private set => SetField(ref _isFirst, value, nameof(IsFirst), nameof(CanMoveUp));
    }
    public bool IsLast
    {
        get => _isLast;
        private set => SetField(ref _isLast, value, nameof(IsLast), nameof(CanMoveDown));
    }
    private bool _isFirst;
    private bool _isLast;
    public bool CanMoveUp => !IsFirst && !_isMigrationLocked && !_isTesting;
    public bool CanMoveDown => !IsLast && !_isMigrationLocked && !_isTesting;
    public bool CanSetPrimary => !IsPrimary && !_isMigrationLocked && !_isTesting;
    public bool CanReplace => !_isMigrationLocked && !_isTesting;
    public bool CanDelete => !_isMigrationLocked && !_isTesting;
    public bool CanTest => !_isTesting;
    public bool IsTesting
    {
        get => _isTesting;
        set => SetField(ref _isTesting, value, nameof(IsTesting), nameof(TestButtonText), nameof(CanMoveUp), nameof(CanMoveDown), nameof(CanSetPrimary), nameof(CanReplace), nameof(CanDelete), nameof(CanTest));
    }
    public bool IsMigrationLocked
    {
        get => _isMigrationLocked;
        set => SetField(ref _isMigrationLocked, value, nameof(IsMigrationLocked), nameof(CanMoveUp), nameof(CanMoveDown), nameof(CanSetPrimary), nameof(CanReplace), nameof(CanDelete), nameof(CanTest));
    }
    public string ToggleText => IsEnabled ? "启用" : "停用";
    public string PrimaryButtonText => IsPrimary ? "当前主 Key" : "设为主";
    public string TestButtonText => IsTesting ? "测试中…" : "测试";
    public string AliasAutomationId => "ProviderCredentialAlias_" + CredentialId;
    public string EnabledAutomationId => "ProviderCredentialEnabled_" + CredentialId;
    public string PrimaryAutomationId => "ProviderCredentialPrimary_" + CredentialId;
    public string UpAutomationId => "ProviderCredentialUp_" + CredentialId;
    public string DownAutomationId => "ProviderCredentialDown_" + CredentialId;
    public string TestAutomationId => "ProviderCredentialTest_" + CredentialId;
    public string ReplaceAutomationId => "ProviderCredentialReplace_" + CredentialId;
    public string DeleteAutomationId => "ProviderCredentialDelete_" + CredentialId;

    public void Update(StoredProviderCredential credential, string statusText, bool isPrimary, bool isFirst, bool isLast, bool isMigrationLocked, bool isTesting)
    {
        Credential = credential;
        Alias = credential.Alias;
        StatusText = statusText;
        IsEnabled = credential.Enabled;
        IsPrimary = isPrimary;
        IsFirst = isFirst;
        IsLast = isLast;
        IsMigrationLocked = isMigrationLocked;
        IsTesting = isTesting;
        Notify(nameof(CanMoveUp));
        Notify(nameof(CanMoveDown));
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
