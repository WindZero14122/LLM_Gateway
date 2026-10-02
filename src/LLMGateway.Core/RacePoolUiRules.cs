namespace LLMGateway.Core;

/// <summary>Small deterministic checks shared by the race-pool editor and its UI model tests.</summary>
public static class RacePoolUiRules
{
    public static bool TryGetPositiveWholeSeconds(double value, out int seconds)
    {
        seconds = 0;
        if (!double.IsFinite(value) || value < 1 || value > int.MaxValue || value != Math.Truncate(value))
            return false;
        seconds = (int)value;
        return true;
    }

    public static bool HasUniqueMemberIds(IEnumerable<IEnumerable<string>> groups)
    {
        ArgumentNullException.ThrowIfNull(groups);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in groups)
        {
            ArgumentNullException.ThrowIfNull(group);
            foreach (var id in group)
            {
                if (string.IsNullOrWhiteSpace(id) || !seen.Add(id))
                    return false;
            }
        }

        return true;
    }
}
