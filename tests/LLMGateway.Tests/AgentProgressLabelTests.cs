using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Serialization;
using LLMGateway.Core.AgentProgress;

namespace LLMGateway.Tests;

[SupportedOSPlatform("windows")]
public sealed class AgentProgressLabelTests
{
    private static readonly JsonSerializerOptions CliJson = new()
    {
        Converters = { new JsonStringEnumConverter() }
    };

    [Theory]
    [InlineData("Astra 6.2 子代理试验")]
    [InlineData("Astra 6·2 子代理试验")]
    [InlineData("GPT-6.2 · 子代理")]
    [InlineData("1.12")]
    public async Task Label_survives_cli_and_framed_start_update_finish(string label)
    {
        var board = new AgentProgressBoard();
        board.SetEnabled(true);
        var reporter = Guid.NewGuid();
        var id = Guid.NewGuid();

        Assert.Equal(AgentProgressResult.Applied, await SubmitAsync(board, reporter, Start(id, label)));
        Assert.Equal(label, Assert.Single(board.Snapshot().Items).Label);

        var update = new AgentProgressCommand(AgentProgressAction.Update, id, 2, Stage: AgentProgressStage.Checking);
        Assert.Equal(AgentProgressResult.Invalid, await SubmitAsync(board, reporter, update with { Label = label }));
        Assert.Equal(AgentProgressResult.Applied, await SubmitAsync(board, reporter, update));
        var item = Assert.Single(board.Snapshot().Items);
        Assert.Equal(label, item.Label);
        Assert.Equal(AgentProgressStage.Checking, item.Stage);

        var finish = new AgentProgressCommand(AgentProgressAction.Finish, id, 3);
        Assert.Equal(AgentProgressResult.Invalid, await SubmitAsync(board, reporter, finish with { Label = label }));
        Assert.Equal(AgentProgressResult.Applied, await SubmitAsync(board, reporter, finish));
        Assert.Empty(board.Snapshot().Items);
    }

    [Theory]
    [InlineData(".2")]
    [InlineData("6.")]
    [InlineData("版本 6..2")]
    [InlineData("版本 6. 2")]
    [InlineData("Astra.6")]
    [InlineData("6.Astra")]
    [InlineData("６.２")]
    [InlineData("6．2")]
    [InlineData("127.0.0.1")]
    [InlineData("1.2.3")]
    [InlineData("foo.txt")]
    [InlineData("..\\6.2")]
    [InlineData("C:\\fixtures\\6.2")]
    [InlineData("https://example.invalid/6.2")]
    [InlineData("版本 6.2\n测试")]
    [InlineData("版本 6.2\u202e测试")]
    public async Task Rejects_nondecimal_dots_and_unsafe_syntax_in_version_labels(string label)
    {
        var board = new AgentProgressBoard();
        board.SetEnabled(true);
        Assert.Equal(AgentProgressResult.Invalid,
            await SubmitAsync(board, Guid.NewGuid(), Start(Guid.NewGuid(), label)));
        Assert.Empty(board.Snapshot().Items);
    }

    [Fact]
    public async Task Decimal_dot_counts_against_the_existing_length_limit()
    {
        var board = new AgentProgressBoard();
        board.SetEnabled(true);
        var reporter = Guid.NewGuid();
        Assert.Equal(AgentProgressResult.Applied,
            await SubmitAsync(board, reporter, Start(Guid.NewGuid(), new string('a', 44) + " 6.2")));
        Assert.Equal(AgentProgressResult.Invalid,
            await SubmitAsync(board, reporter, Start(Guid.NewGuid(), new string('a', 45) + " 6.2")));
        Assert.Single(board.Snapshot().Items);
    }

    private static AgentProgressCommand Start(Guid id, string label) =>
        new(AgentProgressAction.Start, id, 1, Category: AgentProgressCategory.Gateway,
            Role: AgentProgressRole.Coordinator, Stage: AgentProgressStage.Working, Label: label);

    private static async Task<AgentProgressResult> SubmitAsync(
        AgentProgressBoard board, Guid reporter, AgentProgressCommand command)
    {
        using var cliInput = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(
            new AgentProgressEnvelope(reporter, command), CliJson));
        var request = Assert.IsType<AgentProgressEnvelope>(
            await AgentProgressPipeProtocol.ReadCliInputAsync(cliInput, CancellationToken.None));
        using var framed = new MemoryStream();
        await AgentProgressPipeProtocol.WriteAsync(framed, request, CancellationToken.None);
        framed.Position = 0;
        var received = Assert.IsType<AgentProgressEnvelope>(
            await AgentProgressPipeProtocol.ReadAsync(framed, CancellationToken.None));
        return board.Apply(received.Reporter, Assert.IsType<AgentProgressCommand>(received.Command));
    }
}
