using LLMGateway.Core;

namespace LLMGateway.App;

internal static class SpecialApiGrantEdit
{
    internal static bool SameSelector(SpecialApiModelGrant a, SpecialApiModelGrant b)
        => string.Equals(a.LocalKeyId, b.LocalKeyId, StringComparison.OrdinalIgnoreCase) &&
           string.Equals(a.PublicModelId, b.PublicModelId, StringComparison.OrdinalIgnoreCase) &&
           string.Equals(a.Operation, b.Operation, StringComparison.Ordinal);

    internal static bool TryApply(string? original, string owner, SpecialApiModelGrant target, bool add, out string? updated)
    {
        updated = null;
        if (!string.Equals(owner, target.LocalKeyId, StringComparison.Ordinal) ||
            !SpecialApiModelGrants.TryRead(original, out var grants)) return false;
        if (add ? grants.Any(current => SameSelector(current, target)) : !grants.Contains(target)) return false;
        var result = add ? grants.Append(target).ToArray() : grants.Where(current => current != target).ToArray();
        try { updated = SpecialApiModelGrants.Serialize(result); }
        catch (ArgumentException) { return false; }
        return true;
    }
}
