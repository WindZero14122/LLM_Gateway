using LLMGateway.Server.Testing;

namespace LLMGateway.Tests;

public sealed class TestConcurrencyGateTests
{
    [Fact]
    public async Task Active_leases_do_not_replace_gate_and_exceed_capacity()
    {
        var gate = new TestConcurrencyGate();
        using var first = await gate.AcquireAsync("provider-1", 2, CancellationToken.None);
        using var second = await gate.AcquireAsync("provider-1", 2, CancellationToken.None);

        var thirdTask = gate.AcquireAsync("provider-1", 2, CancellationToken.None);
        Assert.False(thirdTask.IsCompleted);

        first.Dispose();
        using var third = await thirdTask;
    }
}
