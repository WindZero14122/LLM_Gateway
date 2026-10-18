using LLMGateway.App;

namespace LLMGateway.Tests;

public sealed class SidebarProjectSelectionTests
{
    [Fact]
    public async Task Rejected_scope_switch_never_applies_or_persists()
    {
        var applied = new List<string>();
        var persisted = new List<string>();
        var coordinator = new ProjectSelectionCoordinator(
            _ => Task.FromResult(new ProjectScopeSwitchResult(false, "有尚未保存的灵感", true)),
            applied.Add,
            id => { persisted.Add(id); return Task.FromResult<string?>(null); });

        var result = await coordinator.ApplyAsync("project:1");

        Assert.False(result.Succeeded);
        Assert.True(result.RevealInspirationPage);
        Assert.Empty(applied);
        Assert.Empty(persisted);
    }

    [Fact]
    public async Task Successful_scope_switch_applies_before_persisting()
    {
        var order = new List<string>();
        var coordinator = new ProjectSelectionCoordinator(
            _ => Task.FromResult(new ProjectScopeSwitchResult(true)),
            _ => order.Add("apply"),
            _ => { order.Add("persist"); return Task.FromResult<string?>(null); });

        var result = await coordinator.ApplyAsync("project:1");

        Assert.True(result.Succeeded);
        Assert.Equal(["apply", "persist"], order);
    }

    [Fact]
    public async Task Persistence_failure_keeps_the_applied_scope_and_reports_a_warning()
    {
        var applied = new List<string>();
        var coordinator = new ProjectSelectionCoordinator(
            _ => Task.FromResult(new ProjectScopeSwitchResult(true)),
            applied.Add,
            _ => Task.FromResult<string?>("当前项目已切换，上次选择未保存"));

        var result = await coordinator.ApplyAsync("project:1");

        Assert.True(result.Succeeded);
        Assert.Contains("未保存", result.Message);
        Assert.Equal(["project:1"], applied);
    }
}
