using LLMGateway.Core;

namespace LLMGateway.Tests;

public sealed class OAuthAccountTests
{
    [Fact]
    public void Refreshing_state_recovers_after_process_restart()
    {
        var account = CreateAccount(OAuthAccountState.Refreshing);

        Assert.Equal(OAuthAccountState.Ready, account.RecoverAfterStartup());
    }

    [Fact]
    public void Disabled_state_is_not_usable_even_if_enabled_flag_is_inconsistent()
    {
        var account = CreateAccount(OAuthAccountState.Disabled) with { Enabled = true };

        Assert.False(account.IsUsable(DateTimeOffset.UtcNow));
    }

    [Fact]
    public void Active_account_in_cooldown_is_not_usable()
    {
        var account = CreateAccount(OAuthAccountState.TemporarilyUnavailable) with
        {
            CooldownUntilUtc = DateTimeOffset.UtcNow.AddMinutes(5)
        };

        Assert.False(account.IsUsable(DateTimeOffset.UtcNow));
        Assert.True(account.IsUsable(DateTimeOffset.UtcNow.AddMinutes(6)));
    }

    private static OAuthAccount CreateAccount(OAuthAccountState state)
        => new(
            "account",
            "provider",
            OAuthProviderKind.Codex,
            "Codex account",
            "user@example.test",
            "subject",
            true,
            state,
            DateTimeOffset.UtcNow.AddHours(1),
            null,
            null,
            null,
            null,
            null,
            "{}");
}
