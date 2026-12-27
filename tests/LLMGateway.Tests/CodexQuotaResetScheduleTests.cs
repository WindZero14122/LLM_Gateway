using LLMGateway.Core;
using LLMGateway.Server.OAuth;

namespace LLMGateway.Tests;

public sealed class CodexQuotaResetScheduleTests
{
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly CodexQuotaResetAccount Account = new("provider", "account", "scope");

    [Fact]
    public void SendsEachWindowOnceWhenItsDeadlineIsReached()
    {
        var schedule = new CodexQuotaResetSchedule();
        var usage = Usage(-1, 2, 3);

        Assert.Equal(0, schedule.Observe(Start, For(Account, usage)));
        Assert.Equal(0, schedule.Observe(Start.AddMinutes(1), For(Account, usage)));
        Assert.Equal(1, schedule.Observe(Start.AddMinutes(2), For(Account, usage)));
        Assert.Equal(1, schedule.Observe(Start.AddMinutes(3), For(Account, usage)));
        Assert.Equal(0, schedule.Observe(Start.AddMinutes(1), For(Account, usage)));
        Assert.Equal(0, schedule.Observe(Start.AddMinutes(4), For(Account, usage)));
    }

    [Fact]
    public void CountsBothWindowsAndAccountsInOneCheck()
    {
        var schedule = new CodexQuotaResetSchedule();
        var observations = For(Account, Usage(-1, 1, 1));
        observations.Add(new("other", "other", "other-scope"), Usage(-1, 1));
        Assert.Equal(0, schedule.Observe(Start, observations));
        Assert.Equal(3, schedule.Observe(Start.AddMinutes(1), observations));
        Assert.Equal(0, schedule.Observe(Start.AddMinutes(2), observations));
    }

    [Fact]
    public void PostDeadlineRefreshDoesNotLoseThePreviousWindow()
    {
        var schedule = new CodexQuotaResetSchedule();
        schedule.Observe(Start, For(Account, Usage(-1, 1)));
        var next = For(Account, Usage(1, 4));

        Assert.Equal(1, schedule.Observe(Start.AddMinutes(2), next));
        Assert.Equal(0, schedule.Observe(Start.AddMinutes(3), next));
        Assert.Equal(1, schedule.Observe(Start.AddMinutes(4), next));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(4)]
    public void RefreshBeforeDeadlineMayWithdrawOrMoveIt(int? correctedReset)
    {
        var schedule = new CodexQuotaResetSchedule();
        schedule.Observe(Start, For(Account, Usage(-1, 2)));
        var next = For(Account, Usage(1, correctedReset));

        Assert.Equal(0, schedule.Observe(Start.AddMinutes(2), next));
        Assert.Equal(correctedReset.HasValue ? 1 : 0, schedule.Observe(Start.AddMinutes(4), next));
    }

    [Fact]
    public void DoesNotBackfillOnStartupAfterLongSleepOrAcrossAccountChange()
    {
        var schedule = new CodexQuotaResetSchedule();
        Assert.Equal(0, schedule.Observe(Start, For(Account, Usage(-3, -1, 1))));
        Assert.Equal(0, schedule.Observe(Start.AddMinutes(7), For(Account, Usage(-3, -1, 8))));
        var replacement = Account with { Scope = "replacement" };
        Assert.Equal(0, schedule.Observe(Start.AddMinutes(8), For(replacement, Usage(-3, -1, 8))));
    }

    [Fact]
    public void MissingOrPastAtFetchDeadlinesDoNotTrigger()
    {
        var schedule = new CodexQuotaResetSchedule();
        var usage = For(Account, Usage(2, 1));
        Assert.Equal(0, schedule.Observe(Start, usage));
        Assert.Equal(0, schedule.Observe(Start.AddMinutes(2), usage));
    }

    [Fact]
    public void CanNotifyFromTheFirstSnapshotIfItWasFetchedBetweenChecks()
    {
        var schedule = new CodexQuotaResetSchedule();
        schedule.Observe(Start, new Dictionary<CodexQuotaResetAccount, CodexOAuthUsageSnapshot>());
        Assert.Equal(1, schedule.Observe(Start.AddMinutes(3), For(Account, Usage(1, 2))));
    }

    private static Dictionary<CodexQuotaResetAccount, CodexOAuthUsageSnapshot> For(
        CodexQuotaResetAccount account, CodexOAuthUsageSnapshot usage) => new() { [account] = usage };

    private static CodexOAuthUsageSnapshot Usage(int fetched, int? primary, int? secondary = null) =>
        new(Start.AddMinutes(fetched), null, null, Window(primary), Window(secondary), null);

    private static CodexOAuthUsageWindow? Window(int? reset) =>
        reset is { } minute ? new(20, 300, Start.AddMinutes(minute)) : null;
}
