namespace LLMGateway.App;

internal enum ProviderAddType
{
    OpenAiCompatible = 0,
    Bailian = 1,
    Basalt = 2,
    AntigravityAcp = 3
}

internal enum ProviderAddDialogOutcome
{
    Canceled = 0,
    SavedGeneric = 1,
    DelegateToAcpSetup = 2
}

internal readonly record struct ProviderAddFieldVisibility(
    bool ShowModeBox,
    bool ShowNameBox,
    bool ShowUrlBox,
    bool ShowKeyBox,
    bool ShowHint,
    bool DelegatesToAcpSetup);

internal static class ProviderAddFlow
{
    internal static ProviderAddType ResolveType(int selectedIndex)
        => selectedIndex switch
        {
            (int)ProviderAddType.Bailian => ProviderAddType.Bailian,
            (int)ProviderAddType.Basalt => ProviderAddType.Basalt,
            (int)ProviderAddType.AntigravityAcp => ProviderAddType.AntigravityAcp,
            _ => ProviderAddType.OpenAiCompatible
        };

    internal static bool DelegatesToAcpSetup(ProviderAddType type)
        => type == ProviderAddType.AntigravityAcp;

    internal static ProviderAddFieldVisibility GetFieldVisibility(ProviderAddType type)
        => type switch
        {
            ProviderAddType.Bailian => new(
                ShowModeBox: true,
                ShowNameBox: true,
                ShowUrlBox: false,
                ShowKeyBox: true,
                ShowHint: true,
                DelegatesToAcpSetup: false),
            ProviderAddType.Basalt => new(
                ShowModeBox: false,
                ShowNameBox: true,
                ShowUrlBox: true,
                ShowKeyBox: false,
                ShowHint: true,
                DelegatesToAcpSetup: false),
            ProviderAddType.AntigravityAcp => new(
                ShowModeBox: false,
                ShowNameBox: false,
                ShowUrlBox: false,
                ShowKeyBox: false,
                ShowHint: true,
                DelegatesToAcpSetup: true),
            _ => new(
                ShowModeBox: false,
                ShowNameBox: true,
                ShowUrlBox: true,
                ShowKeyBox: true,
                ShowHint: false,
                DelegatesToAcpSetup: false)
        };

    internal static async Task<ProviderAddDialogOutcome> ExecuteAsync(
        Func<Task<ProviderAddDialogOutcome>> showGenericDialogAsync,
        Func<Task> onGenericSavedAsync,
        Func<Task> showAcpSetupAsync)
    {
        ArgumentNullException.ThrowIfNull(showGenericDialogAsync);
        ArgumentNullException.ThrowIfNull(onGenericSavedAsync);
        ArgumentNullException.ThrowIfNull(showAcpSetupAsync);

        var outcome = await showGenericDialogAsync();
        switch (outcome)
        {
            case ProviderAddDialogOutcome.SavedGeneric:
                await onGenericSavedAsync();
                break;
            case ProviderAddDialogOutcome.DelegateToAcpSetup:
                await showAcpSetupAsync();
                break;
        }

        return outcome;
    }
}
