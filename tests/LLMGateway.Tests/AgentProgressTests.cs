using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Buffers.Binary;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using LLMGateway.Core.AgentProgress;
using LLMGateway.Server.AgentProgress;

namespace LLMGateway.Tests;

public sealed class AgentProgressTests
{
    private static AgentProgressCommand Start(Guid id, Guid? parent = null) =>
        new(AgentProgressAction.Start, id, 1, parent, AgentProgressCategory.Gateway,
            parent is null ? AgentProgressRole.Coordinator : AgentProgressRole.Reviewer, AgentProgressStage.Working);

    [Fact]
    public void Disabled_owner_sequence_children_and_terminal_retries_are_fail_closed()
    {
        var board = new AgentProgressBoard();
        var owner = Guid.NewGuid();
        var other = Guid.NewGuid();
        var parent = Guid.NewGuid();
        var child = Guid.NewGuid();
        Assert.Equal(AgentProgressResult.Disabled, board.Apply(owner, Start(parent)));
        board.SetEnabled(true);
        Assert.Equal(AgentProgressResult.Conflict, board.Apply(owner, Start(child, parent)));
        Assert.Equal(AgentProgressResult.Applied, board.Apply(owner, Start(parent)));
        Assert.Equal(AgentProgressResult.Duplicate, board.Apply(owner, Start(parent)));
        Assert.Equal(AgentProgressResult.Conflict, board.Apply(other, Start(child, parent)));
        Assert.Equal(AgentProgressResult.Applied, board.Apply(owner, Start(child, parent)));
        var update = new AgentProgressCommand(AgentProgressAction.Update, parent, 3, Stage: AgentProgressStage.Checking);
        Assert.Equal(AgentProgressResult.Conflict, board.Apply(other, update));
        Assert.Equal(AgentProgressResult.Applied, board.Apply(owner, update));
        Assert.Equal(AgentProgressResult.Duplicate, board.Apply(owner, update));
        Assert.Equal(AgentProgressResult.Conflict, board.Apply(owner, update with { Sequence = 2 }));
        Assert.Equal(AgentProgressResult.Conflict, board.Apply(owner, update with { Stage = AgentProgressStage.Blocked }));
        Assert.Equal(2, board.Snapshot().Items.Count);
        var finish = new AgentProgressCommand(AgentProgressAction.Finish, parent, 4);
        Assert.Equal(AgentProgressResult.Applied, board.Apply(owner, finish));
        Assert.Equal(AgentProgressResult.Duplicate, board.Apply(owner, finish));
        Assert.Empty(board.Snapshot().Items);
        Assert.Equal(AgentProgressResult.Conflict, board.Apply(owner, Start(child, parent)));
        Assert.Equal(AgentProgressResult.Conflict, board.Apply(owner, update with { Sequence = 5 }));
        board.SetEnabled(false);
        Assert.False(board.Snapshot().Enabled);
    }

    [Fact]
    public void Uses_monotonic_server_clock_for_stale_expiry_and_never_renews_on_duplicate()
    {
        var time = new TestTime();
        var board = new AgentProgressBoard(time);
        board.SetEnabled(true);
        var owner = Guid.NewGuid();
        var id = Guid.NewGuid();
        var start = Start(id);
        board.Apply(owner, start);
        time.Advance(TimeSpan.FromMinutes(5));
        Assert.True(Assert.Single(board.Snapshot().Items).IsStale);
        Assert.Equal(AgentProgressResult.Duplicate, board.Apply(owner, start));
        time.Advance(TimeSpan.FromMinutes(10));
        Assert.Empty(board.Snapshot().Items);
        Assert.Equal(AgentProgressResult.Conflict, board.Apply(owner, start));
    }

    [Fact]
    public void Concurrent_starts_are_bounded_and_do_not_replace_existing_rows()
    {
        var board = new AgentProgressBoard();
        board.SetEnabled(true);
        var owner = Guid.NewGuid();
        var results = Enumerable.Range(0, 64).AsParallel()
            .Select(_ => board.Apply(owner, Start(Guid.NewGuid()))).ToArray();
        Assert.Equal(32, results.Count(x => x == AgentProgressResult.Applied));
        Assert.Equal(32, results.Count(x => x == AgentProgressResult.Capacity));
        Assert.Equal(32, board.Snapshot().Items.Count);
    }

    [Fact]
    public void Scoped_child_close_never_updates_or_finishes_another_row_and_safe_dispatch_metadata_is_visible()
    {
        var board = new AgentProgressBoard();
        board.SetEnabled(true);
        var owner = Guid.NewGuid();
        var parent = Guid.NewGuid();
        var child = Guid.NewGuid();
        var otherChild = Guid.NewGuid();
        var capability = Guid.NewGuid();
        Assert.Equal(AgentProgressResult.Invalid, board.Apply(owner, Start(parent) with { ChildCloseCapability = capability }));
        foreach (var label in new[] { "C:\\private", "https://fixture", "任务\u202e检查", "任务\n检查", new string('字', 49) })
            Assert.Equal(AgentProgressResult.Invalid, board.Apply(owner, Start(parent) with { Label = label }));
        Assert.Equal(AgentProgressResult.Applied, board.Apply(owner, Start(parent)));
        Assert.Equal(AgentProgressResult.Applied, board.Apply(owner, Start(child, parent) with
        {
            ChildCloseCapability = capability, Label = "审查网关改动",
            RequestedModel = AgentProgressModel.Gpt63Astra,
            RequestedEffort = AgentProgressEffort.XHigh
        }));
        Assert.Equal(AgentProgressResult.Conflict, board.Apply(owner,
            Start(otherChild, parent) with { ChildCloseCapability = capability }));
        Assert.Equal(AgentProgressResult.Applied, board.Apply(owner, Start(otherChild, parent)));
        var item = Assert.Single(board.Snapshot().Items, item => item.Id == child);
        Assert.Equal("审查网关改动", item.Label);
        Assert.Equal(AgentProgressModel.Gpt63Astra, item.RequestedModel);
        Assert.Equal(AgentProgressEffort.XHigh, item.RequestedEffort);
        Assert.Equal(AgentProgressResult.Conflict, board.FinishChild(parent, capability));
        Assert.Equal(AgentProgressResult.Conflict, board.FinishChild(otherChild, capability));
        Assert.Equal(AgentProgressResult.Conflict, board.Apply(capability,
            new(AgentProgressAction.Update, child, 2, Stage: AgentProgressStage.Blocked)));
        Assert.Equal(AgentProgressResult.Applied, board.FinishChild(child, capability));
        Assert.Equal(AgentProgressResult.Duplicate, board.FinishChild(child, capability));
        Assert.Equal(2, board.Snapshot().Items.Count);
        Assert.DoesNotContain(board.Snapshot().Items, item => item.Id == child);
    }

    [Fact]
    public async Task Optional_cli_process_speaks_only_private_stdin_and_terse_results()
    {
        if (!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("LG_PROGRESS_TEST_CLI") is not { } exe)
            return;
        var board = new AgentProgressBoard();
        await using var broker = AgentProgressLocalBroker.Start(board);
        var owner = Guid.NewGuid();
        var root = Guid.NewGuid();
        var child = Guid.NewGuid();
        var cap = Guid.NewGuid();
        var json = new JsonSerializerOptions { Converters = { new JsonStringEnumConverter() } };
        async Task<(int Code, string Text)> Submit(AgentProgressEnvelope payload)
        {
            using var process = Process.Start(new ProcessStartInfo(exe, "submit")
            {
                UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
                CreateNoWindow = true
            })!;
            await process.StandardInput.BaseStream.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(payload, json));
            process.StandardInput.Close();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var output = await process.StandardOutput.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            return (process.ExitCode, output.Trim());
        }
        Assert.Equal((0, "Applied"), await Submit(new(owner, Start(root))));
        Assert.Equal((0, "Applied"), await Submit(new(owner,
            Start(child, root) with { ChildCloseCapability = cap, Label = "核对任务" })));
        Assert.Equal((0, "Applied"), await Submit(new(owner,
            new(AgentProgressAction.Update, root, 2, Stage: AgentProgressStage.Checking))));
        Assert.Equal((4, "Conflict"), await Submit(new(ChildFinish: new(root, cap))));
        Assert.Equal((0, "Applied"), await Submit(new(ChildFinish: new(child, cap))));
        Assert.Equal((0, "Duplicate"), await Submit(new(ChildFinish: new(child, cap))));
        Assert.Single(board.Snapshot().Items);
        Assert.Equal((0, "Applied"), await Submit(new(owner, new(AgentProgressAction.Finish, root, 3))));
        Assert.Empty(board.Snapshot().Items);
    }

    [Fact]
    public async Task Windows_local_pipe_checks_owner_only_acl_and_supports_sequential_round_trips()
    {
        if (!OperatingSystem.IsWindows()) return;
        var board = new AgentProgressBoard();
        var owner = Guid.NewGuid();
        var id = Guid.NewGuid();
        await using (var broker = AgentProgressLocalBroker.Start(board))
        {
            using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
            await using (var pipe = await AgentProgressPipeProtocol.ConnectToCurrentAccountPipeAsync(timeout.Token))
            {
                using var identity = WindowsIdentity.GetCurrent();
                var acl = pipe.GetAccessControl();
                Assert.True(acl.AreAccessRulesProtected);
                Assert.Equal(identity.User, acl.GetOwner(typeof(SecurityIdentifier)));
                var rule = Assert.Single(acl.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<PipeAccessRule>());
                Assert.Equal(identity.User, rule.IdentityReference);
                Assert.Equal(AccessControlType.Allow, rule.AccessControlType);
                var text = Encoding.UTF8.GetBytes("""{"Reporter":"00000000-0000-0000-0000-000000000001","Command":{"Action":"Start","Action":"Finish"}}""");
                var prefix = new byte[4];
                BinaryPrimitives.WriteInt32LittleEndian(prefix, text.Length);
                await pipe.WriteAsync(prefix, timeout.Token);
                await pipe.WriteAsync(text, timeout.Token);
                var reply = new byte[1];
                await pipe.ReadExactlyAsync(reply, timeout.Token);
                Assert.Equal((byte)AgentProgressResult.Invalid, reply[0]);
            }

            Task<AgentProgressResult> Send(AgentProgressCommand c, Guid? reporter = null) =>
                AgentProgressPipeProtocol.SendAsync(new(reporter ?? owner, c), CancellationToken.None);
            Assert.Equal(AgentProgressResult.Applied, await Send(Start(id)));
            var update = new AgentProgressCommand(AgentProgressAction.Update, id, 2, Stage: AgentProgressStage.Checking);
            Assert.Equal(AgentProgressResult.Conflict, await Send(update, Guid.NewGuid()));
            Assert.Equal(AgentProgressResult.Applied, await Send(update));
            Assert.Equal(AgentProgressStage.Checking, Assert.Single(board.Snapshot().Items).Stage);
            Assert.Equal(AgentProgressResult.Applied, await Send(new(AgentProgressAction.Finish, id, 3)));
            Assert.Empty(board.Snapshot().Items);
        }
        Assert.False(board.Snapshot().Enabled);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [SupportedOSPlatform("windows")]
    public async Task Windows_explicit_owner_validation_on_connected_handle(bool matchingUser)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var identity = WindowsIdentity.GetCurrent();
        var user = Assert.IsType<SecurityIdentifier>(identity.User);
        var expected = matchingUser ? user : new SecurityIdentifier(WellKnownSidType.WorldSid, null);
        var name = "LLMGateway.AgentProgress.OwnerFixture." + Guid.NewGuid().ToString("N");
        var security = new PipeSecurity();
        security.SetOwner(user);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.FullControl, AccessControlType.Allow));
        await using var server = NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 1024, 1024, security);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var accepted = server.WaitForConnectionAsync(timeout.Token);

        if (matchingUser)
        {
            await using var pipe = await AgentProgressPipeProtocol.ConnectToOwnedLocalPipeAsync(name, expected,
                useFrameworkOwnerCheck: false, timeout.Token);
            await accepted;
            var bytes = new byte[1];
            var received = server.ReadExactlyAsync(bytes, timeout.Token);
            await pipe.WriteAsync(new byte[] { 0x42 }, timeout.Token);
            await received;
            Assert.Equal((byte)0x42, bytes[0]);
        }
        else
        {
            Assert.NotEqual(user, expected);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(async () =>
            {
                await using var unexpected = await AgentProgressPipeProtocol.ConnectToOwnedLocalPipeAsync(name, expected,
                    useFrameworkOwnerCheck: false, timeout.Token);
            });
            await accepted;
            Assert.Equal(0, await server.ReadAsync(new byte[1], timeout.Token));
        }
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void Windows_missing_connected_security_information_is_rejected()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var identity = WindowsIdentity.GetCurrent();
        var user = Assert.IsType<SecurityIdentifier>(identity.User);
        using var unconnected = new NamedPipeClientStream(".", "LLMGateway.AgentProgress.OwnerFixture." + Guid.NewGuid().ToString("N"),
            PipeDirection.InOut, PipeOptions.Asynchronous);
        Assert.Throws<InvalidOperationException>(() => AgentProgressPipeProtocol.RequireConnectedOwner(unconnected, user));
    }

    [Fact]
    public async Task Desktop_default_off_explicit_enable_disable_and_exit_clear_markers_without_proxy()
    {
        string? preference = null;
        var started = new List<FakeBroker>();
        AgentProgressDesktopLifetime NewLifetime() => new(
            () => Task.FromResult(preference),
            value => { preference = value; return Task.CompletedTask; },
            board => { var broker = new FakeBroker(board); started.Add(broker); return broker; });
        var lifetime = NewLifetime();
        await lifetime.InitializeAsync();
        Assert.False(lifetime.Board.Snapshot().Enabled);
        Assert.Empty(started);
        Assert.True(await lifetime.SetEnabledAsync(true));
        Assert.Equal("true", preference);
        Assert.Equal(AgentProgressResult.Applied, lifetime.Board.Apply(Guid.NewGuid(), Start(Guid.NewGuid())));
        Assert.False(await lifetime.SetEnabledAsync(false));
        Assert.Equal("false", preference);
        Assert.Empty(lifetime.Board.Snapshot().Items);
        Assert.True(Assert.Single(started).Disposed);
        Assert.True(await lifetime.SetEnabledAsync(true));
        await lifetime.ShutdownAsync();
        Assert.Equal("true", preference); // App exit does not revoke an explicit opt-in.
        Assert.False(lifetime.Board.Snapshot().Enabled);
        Assert.False(await lifetime.SetEnabledAsync(true));
        var nextApp = NewLifetime();
        await nextApp.InitializeAsync();
        Assert.True(nextApp.Board.Snapshot().Enabled);
        Assert.Empty(nextApp.Board.Snapshot().Items);
        await nextApp.ShutdownAsync();
    }

    [Fact]
    public async Task Exit_during_preference_load_never_starts_broker_and_failed_save_leaves_runtime_off()
    {
        var pending = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        int starts = 0;
        var lifetime = new AgentProgressDesktopLifetime(() => pending.Task,
            _ => throw new IOException("synthetic save failure"),
            board => { starts++; return new FakeBroker(board); });
        var launching = lifetime.InitializeAsync();
        var shutdown = lifetime.ShutdownAsync();
        pending.SetResult("true");
        await Task.WhenAll(launching, shutdown);
        Assert.Equal(0, starts);
        Assert.False(lifetime.Board.Snapshot().Enabled);
        var failed = new AgentProgressDesktopLifetime(() => Task.FromResult<string?>("true"),
            _ => throw new IOException("synthetic save failure"), board => new FakeBroker(board));
        await failed.InitializeAsync();
        Assert.True(failed.Board.Snapshot().Enabled);
        Assert.Equal(AgentProgressResult.Applied, failed.Board.Apply(Guid.NewGuid(), Start(Guid.NewGuid())));
        await Assert.ThrowsAsync<IOException>(() => failed.SetEnabledAsync(false));
        Assert.False(failed.Board.Snapshot().Enabled);
        Assert.Empty(failed.Board.Snapshot().Items);
    }

    private sealed class FakeBroker : IAsyncDisposable
    {
        private readonly AgentProgressBoard _board;
        public bool Disposed { get; private set; }
        public FakeBroker(AgentProgressBoard board)
        {
            _board = board;
            _board.SetEnabled(true);
        }
        public ValueTask DisposeAsync()
        {
            Disposed = true;
            _board.SetEnabled(false);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class TestTime : TimeProvider
    {
        private DateTimeOffset _time = DateTimeOffset.UnixEpoch;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _time.Ticks;
        public override DateTimeOffset GetUtcNow() => _time;
        public void Advance(TimeSpan elapsed) => _time += elapsed;
    }
}
