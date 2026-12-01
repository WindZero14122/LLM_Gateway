using LLMGateway.App;
using LLMGateway.Core;
using LLMGateway.Infrastructure.Persistence;

namespace LLMGateway.Tests;

public sealed class ProviderCredentialOrderRulesTests
{
    [Theory]
    [InlineData(ProviderCredentialStrategy.LegacySingle, false)]
    [InlineData(ProviderCredentialStrategy.PrimaryBackup, true)]
    [InlineData(ProviderCredentialStrategy.RoundRobin, true)]
    public void Managed_editor_visibility_follows_the_saved_strategy(ProviderCredentialStrategy strategy, bool expected)
        => Assert.Equal(expected, ProviderCredentialOrderRules.ShowsManagedEditor(strategy));

    [Theory]
    [InlineData(false, false, 1, ProviderCredentialStrategy.LegacySingle)]
    [InlineData(true, false, 1, ProviderCredentialStrategy.PrimaryBackup)]
    [InlineData(false, false, 2, ProviderCredentialStrategy.PrimaryBackup)]
    [InlineData(false, true, 1, ProviderCredentialStrategy.PrimaryBackup)]
    public void Legacy_save_only_upgrades_for_an_explicit_migration_or_when_required(
        bool migrate, bool targetChanged, int count, ProviderCredentialStrategy expected)
    {
        Assert.Equal(expected, ProviderCredentialOrderRules.ResolveSaveStrategy(ProviderCredentialStrategy.LegacySingle,
            ProviderCredentialStrategy.LegacySingle, ProviderCredentialStrategy.PrimaryBackup, migrate, targetChanged, count));
    }

    [Fact]
    public void Explicit_round_robin_is_kept_on_first_save()
    {
        Assert.Equal(ProviderCredentialStrategy.RoundRobin, ProviderCredentialOrderRules.ResolveSaveStrategy(
            ProviderCredentialStrategy.LegacySingle, ProviderCredentialStrategy.RoundRobin, ProviderCredentialStrategy.RoundRobin,
            true, false, 2));
    }

    [Theory]
    [InlineData(ProviderCredentialStrategy.PrimaryBackup)]
    [InlineData(ProviderCredentialStrategy.RoundRobin)]
    public void Managed_strategy_can_be_saved_as_legacy_single(ProviderCredentialStrategy savedStrategy)
    {
        Assert.Equal(ProviderCredentialStrategy.LegacySingle, ProviderCredentialOrderRules.ResolveSaveStrategy(
            savedStrategy, savedStrategy, ProviderCredentialStrategy.LegacySingle, false, false, 1));
    }

    [Fact]
    public void Return_to_single_preserves_the_selected_primary_credential()
    {
        var selected = Credential("primary", 10);
        var secondary = Credential("secondary", 20);

        var result = ProviderCredentialOrderRules.SelectSingleKeyCredential([secondary, selected], "PRIMARY");

        Assert.Equal(selected, result);
        Assert.Null(ProviderCredentialOrderRules.SelectSingleKeyCredential([secondary], "missing"));
    }

    [Theory]
    [InlineData(ProviderCredentialStrategy.PrimaryBackup, ProviderCredentialStrategy.PrimaryBackup)]
    [InlineData(ProviderCredentialStrategy.RoundRobin, ProviderCredentialStrategy.RoundRobin)]
    public void Adding_a_key_to_single_draft_restores_the_saved_managed_strategy(
        ProviderCredentialStrategy savedStrategy, ProviderCredentialStrategy expected)
    {
        Assert.Equal(expected, ProviderCredentialOrderRules.GetManagedStrategyAfterAddingKey(
            savedStrategy, ProviderCredentialStrategy.LegacySingle));
    }

    [Fact]
    public void Adding_a_key_keeps_an_explicit_managed_strategy_selection()
    {
        Assert.Equal(ProviderCredentialStrategy.RoundRobin, ProviderCredentialOrderRules.GetManagedStrategyAfterAddingKey(
            ProviderCredentialStrategy.PrimaryBackup, ProviderCredentialStrategy.RoundRobin));
    }

    [Theory]
    [InlineData(ProviderCredentialStrategy.LegacySingle, ProviderCredentialStrategy.LegacySingle, 1, false, false, false)]
    [InlineData(ProviderCredentialStrategy.LegacySingle, ProviderCredentialStrategy.LegacySingle, 2, false, false, true)]
    [InlineData(ProviderCredentialStrategy.LegacySingle, ProviderCredentialStrategy.LegacySingle, 1, true, false, true)]
    [InlineData(ProviderCredentialStrategy.LegacySingle, ProviderCredentialStrategy.LegacySingle, 1, false, true, true)]
    [InlineData(ProviderCredentialStrategy.PrimaryBackup, ProviderCredentialStrategy.LegacySingle, 1, false, false, true)]
    [InlineData(ProviderCredentialStrategy.RoundRobin, ProviderCredentialStrategy.LegacySingle, 1, false, false, true)]
    [InlineData(ProviderCredentialStrategy.PrimaryBackup, ProviderCredentialStrategy.PrimaryBackup, 1, false, false, false)]
    [InlineData(ProviderCredentialStrategy.PrimaryBackup, ProviderCredentialStrategy.PrimaryBackup, 1, false, true, true)]
    public void Save_pending_tracks_strategy_selection_and_real_credential_changes(
        ProviderCredentialStrategy savedStrategy, ProviderCredentialStrategy selectedStrategy, int count,
        bool primaryChanged, bool valuesChanged, bool expected)
    {
        Assert.Equal(expected, ProviderCredentialOrderRules.HasPendingSave(savedStrategy, selectedStrategy, count,
            migrationRequested: false, primaryChanged, valuesChanged));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void Return_to_single_requires_an_enabled_primary(bool enabled, bool expected)
    {
        Assert.Equal(expected, ProviderCredentialOrderRules.CanReturnToSingle(
            Credential("primary", 0) with { Enabled = enabled }));
    }

    [Theory]
    [InlineData(true, true, false, true)]
    [InlineData(false, true, false, false)]
    [InlineData(true, false, false, false)]
    [InlineData(true, true, true, false)]
    public void Confirmation_requires_an_enabled_provider_losing_its_last_key(
        bool providerEnabled, bool hadEnabledKey, bool hasEnabledKey, bool expected)
    {
        Assert.Equal(expected, ProviderCredentialOrderRules.RequiresNoEnabledKeysConfirmation(providerEnabled, hadEnabledKey, hasEnabledKey));
    }

    [Theory]
    [InlineData(ProviderCredentialStrategy.PrimaryBackup, "charlie")]
    [InlineData(ProviderCredentialStrategy.RoundRobin, "alpha")]
    public void Move_to_first_inserts_in_display_order_and_applies_the_current_primary_rule(
        ProviderCredentialStrategy strategy, string expectedPrimary)
    {
        var alpha = Credential("alpha", 10);
        var bravo = Credential("bravo", 20);
        var charlie = Credential("charlie", 30) with
        {
            Enabled = false,
            LastTestSucceeded = true,
            LastTestCode = "connection_test_passed"
        };
        List<StoredProviderCredential> draft = [charlie, alpha, bravo];
        string? primary = alpha.Id;

        Assert.True(ProviderCredentialOrderRules.TryMove(draft, "CHARLIE", 0, strategy, ref primary));

        Assert.Equal(expectedPrimary, primary);
        Assert.Equal([charlie with { SortOrder = 0 }, alpha, bravo], draft);
    }

    [Fact]
    public void Move_to_end_keeps_the_other_rows_in_relative_order()
    {
        List<StoredProviderCredential> draft = [Credential("alpha", 0), Credential("bravo", 10), Credential("charlie", 20)];
        string? primary = "alpha";

        Assert.True(ProviderCredentialOrderRules.TryMove(draft, "alpha", 2, ProviderCredentialStrategy.PrimaryBackup, ref primary));

        Assert.Equal(["bravo", "charlie", "alpha"], draft.Select(item => item.Id));
        Assert.Equal([0, 10, 20], draft.Select(item => item.SortOrder));
        Assert.Equal("bravo", primary);
    }

    [Theory]
    [InlineData("alpha", 0)]
    [InlineData("alpha", -1)]
    [InlineData("alpha", 2)]
    [InlineData("unknown", 1)]
    public void No_op_and_invalid_drop_leave_the_draft_and_primary_unchanged(string id, int target)
    {
        var initial = new[] { Credential("alpha", 0), Credential("bravo", 20) };
        List<StoredProviderCredential> draft = [.. initial];
        string? primary = "alpha";

        Assert.False(ProviderCredentialOrderRules.TryMove(draft, id, target, ProviderCredentialStrategy.PrimaryBackup, ref primary));

        Assert.Equal(initial, draft);
        Assert.Equal("alpha", primary);
    }

    [Theory]
    [InlineData(false, false, false, false)]
    [InlineData(true, true, false, false)]
    [InlineData(true, false, true, false)]
    [InlineData(true, false, false, true)]
    public void Drag_handle_requires_multiple_rows_and_no_migration_or_test_lock(
        bool multiple, bool migrationLocked, bool testing, bool expected)
    {
        Assert.Equal(expected, ProviderCredentialOrderRules.CanReorder(multiple, migrationLocked, testing));
    }

    private static StoredProviderCredential Credential(string id, int sortOrder)
        => new(id, "provider", id, "fixture-ciphertext-" + id, "https://example.invalid/v1",
            UpstreamProtocol.ChatCompletions, true, sortOrder);
}
