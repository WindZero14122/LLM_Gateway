using LLMGateway.App;
using LLMGateway.Core;

namespace LLMGateway.Tests;

public sealed class SpecialApiGrantEditTests
{
    private static readonly SpecialApiModelGrant One = new("key-one", "alias", "provider-a", "model-a", SpecialApiModelGrants.Embeddings);
    private static readonly SpecialApiModelGrant Two = new("key-two", "alias", "other-provider", "model-b", SpecialApiModelGrants.Embeddings);
    private static readonly SpecialApiModelGrant Three = new("key-one", "video", "provider-v", "model-v", SpecialApiModelGrants.Videos);

    [Fact]
    public void Add_and_revoke_the_exact_approved_tuple_without_changing_other_keys_or_operations()
    {
        var original = SpecialApiModelGrants.Serialize([Two, Three]);
        Assert.True(SpecialApiGrantEdit.TryApply(original, One.LocalKeyId, One, true, out var added));
        Assert.True(SpecialApiModelGrants.TryRead(added, out var updated));
        Assert.Equal([Two, Three, One], updated);

        Assert.True(SpecialApiGrantEdit.TryApply(added, One.LocalKeyId, One, false, out var revoked));
        Assert.True(SpecialApiModelGrants.TryRead(revoked, out var remaining));
        Assert.Equal(new[] { Two, Three }, remaining);
    }

    [Fact]
    public void Rejects_cross_key_edit_malformed_original_and_implicit_retargeting()
    {
        var original = SpecialApiModelGrants.Serialize([One, Two]);
        Assert.False(SpecialApiGrantEdit.TryApply(original, One.LocalKeyId, Two, false, out _));
        Assert.False(SpecialApiGrantEdit.TryApply(original, One.LocalKeyId, Two, true, out _));
        Assert.False(SpecialApiGrantEdit.TryApply("[{}]", One.LocalKeyId, One, true, out _));
        Assert.False(SpecialApiGrantEdit.TryApply(original, One.LocalKeyId, One with { ProviderId = "new-provider" }, true, out _));
        Assert.False(SpecialApiGrantEdit.TryApply(original, One.LocalKeyId, One with { ProviderModelId = "wrong-model" }, false, out _));
        Assert.False(SpecialApiGrantEdit.TryApply(original, One.LocalKeyId, One with { PublicModelId = "ALIAS" }, true, out _));
    }
}
