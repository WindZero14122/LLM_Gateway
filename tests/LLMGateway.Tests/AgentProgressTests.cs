using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Buffers.Binary;
using System.IO.Pipes;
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
            await using (var pipe = new NamedPipeClientStream(".", AgentProgressPipeProtocol.CurrentAccountPipeName(),
                PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly))
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await pipe.ConnectAsync(timeout.Token);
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

    private sealed class TestTime : TimeProvider
    {
        private DateTimeOffset _time = DateTimeOffset.UnixEpoch;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _time.Ticks;
        public override DateTimeOffset GetUtcNow() => _time;
        public void Advance(TimeSpan elapsed) => _time += elapsed;
    }
}
