using System.Threading;
using LLMGateway.App;
using LLMGateway.Infrastructure;

namespace LLMGateway.Tests;

public sealed class SingleInstanceGuardTests
{
    [Fact]
    public void Same_data_root_uses_one_instance_and_signals_the_matching_activation_event()
    {
        var root = Path.Combine(Path.GetTempPath(), "llmgw-instance-tests", Guid.NewGuid().ToString("N"));
        var getEnvironmentVariable = EnvironmentFor(root);
        using var activated = new ManualResetEventSlim();
        using var first = new SingleInstanceGuard(null, getEnvironmentVariable);
        first.ActivateRequested += activated.Set;
        using var secondCreated = new ManualResetEventSlim();
        using var disposeSecond = new ManualResetEventSlim();
        var secondIsFirst = true;
        var secondThread = new Thread(() =>
        {
            using var second = new SingleInstanceGuard(
                null,
                EnvironmentFor(Path.Combine(root, ".", "subdir", "..")));
            secondIsFirst = second.IsFirstInstance;
            secondCreated.Set();
            disposeSecond.Wait();
        })
        {
            IsBackground = true,
            Name = "SingleInstanceGuardTests.SecondInstance",
        };
        secondThread.Start();

        try
        {
            Assert.True(first.IsFirstInstance);
            Assert.True(secondCreated.Wait(TimeSpan.FromSeconds(3)));
            Assert.False(secondIsFirst);
            Assert.True(SingleInstanceGuard.SignalFirstInstance(getEnvironmentVariable));
            Assert.True(activated.Wait(TimeSpan.FromSeconds(3)));
        }
        finally
        {
            disposeSecond.Set();
            Assert.True(secondThread.Join(TimeSpan.FromSeconds(3)));
        }
    }

    [Fact]
    public void Different_data_roots_can_run_and_signal_independently()
    {
        var rootA = Path.Combine(Path.GetTempPath(), "llmgw-instance-tests", Guid.NewGuid().ToString("N"), "a");
        var rootB = Path.Combine(Path.GetTempPath(), "llmgw-instance-tests", Guid.NewGuid().ToString("N"), "b");
        using var activatedA = new ManualResetEventSlim();
        using var activatedB = new ManualResetEventSlim();
        using var firstA = new SingleInstanceGuard(null, EnvironmentFor(rootA));
        using var firstB = new SingleInstanceGuard(null, EnvironmentFor(rootB));
        firstA.ActivateRequested += activatedA.Set;
        firstB.ActivateRequested += activatedB.Set;

        Assert.True(firstA.IsFirstInstance);
        Assert.True(firstB.IsFirstInstance);
        Assert.True(SingleInstanceGuard.SignalFirstInstance(EnvironmentFor(rootA)));
        Assert.True(activatedA.Wait(TimeSpan.FromSeconds(3)));
        Assert.False(activatedB.IsSet);
        Assert.True(SingleInstanceGuard.SignalFirstInstance(EnvironmentFor(rootB)));
        Assert.True(activatedB.Wait(TimeSpan.FromSeconds(3)));
    }

    [Fact]
    public void Installer_exit_signal_is_scoped_to_the_data_root_and_reaches_the_first_instance()
    {
        var root = Path.Combine(Path.GetTempPath(), "llmgw-instance-tests", Guid.NewGuid().ToString("N"));
        var getEnvironmentVariable = EnvironmentFor(root);
        using var requested = new ManualResetEventSlim();
        using var first = new SingleInstanceGuard(null, getEnvironmentVariable);
        first.InstallerExitRequested += requested.Set;

        Assert.True(first.IsFirstInstance);
        Assert.True(SingleInstanceGuard.SignalInstallerExit(getEnvironmentVariable));
        Assert.True(requested.Wait(TimeSpan.FromSeconds(3)));
        Assert.NotEqual(
            SingleInstanceGuard.GetInstallerExitEventName(root),
            SingleInstanceGuard.GetInstallerExitEventName(root + "-other"));
    }

    [Fact]
    public void Relative_data_root_is_rejected_and_default_names_stay_unchanged()
    {
        Assert.Throws<ArgumentException>(() => SingleInstanceGuard.GetObjectNames("relative-data"));
        Assert.Equal(
            ("Local\\LLMGateway.SingleInstance.Mutex", "Local\\LLMGateway.SingleInstance.Activate"),
            SingleInstanceGuard.GetObjectNames(null));
    }

    private static Func<string, string?> EnvironmentFor(string root)
        => name => name == LocalAppDataDirectoryProvider.DataDirectoryEnvironmentVariable ? root : null;
}
