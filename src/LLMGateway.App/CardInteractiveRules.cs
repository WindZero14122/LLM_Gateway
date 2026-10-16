namespace LLMGateway.App;

public static class CardInteractiveRules
{
    private static readonly HashSet<string> InteractiveControlNames = new(StringComparer.Ordinal)
    {
        "ComboBox",
        "ToggleSwitch",
        "Button",
        "ToggleButton",
        "RepeatButton",
        "ButtonBase",
        "TextBox",
        "HyperlinkButton",
        "DropDownButton",
        "SplitButton"
    };

    public static bool IsInteractiveControlTypeName(string? typeName)
    {
        if (string.IsNullOrWhiteSpace(typeName))
        {
            return false;
        }

        return InteractiveControlNames.Contains(typeName);
    }

    public static bool ShouldBlockCardTap(IEnumerable<string?> ancestorTypeNames)
    {
        ArgumentNullException.ThrowIfNull(ancestorTypeNames);
        return ancestorTypeNames.Any(IsInteractiveControlTypeName);
    }
}
