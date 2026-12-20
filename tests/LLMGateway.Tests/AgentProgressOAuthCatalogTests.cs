using System.Buffers.Binary;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using LLMGateway.App;
using LLMGateway.Core.AgentProgress;

namespace LLMGateway.Tests;

public sealed class AgentProgressOAuthCatalogTests
{
    private static readonly AgentProgressOAuthGeneration TestGeneration = new("test-scope", DateTimeOffset.UnixEpoch);

    private static AgentProgressCommand Start(string? id) =>
        new(AgentProgressAction.Start, Guid.NewGuid(), 1, Category: AgentProgressCategory.Gateway,
            Role: AgentProgressRole.Test, Stage: AgentProgressStage.Working, RequestedEffort: AgentProgressEffort.High,
            RequestedModelId: id);

    [Fact]
    public void Existing_marker_resolves_exact_supplier_name_after_success_without_import_or_network()
    {
        var catalog = new AgentProgressOAuthCatalog();
        var board = new AgentProgressBoard();
        board.SetEnabled(true);
        var owner = Guid.NewGuid();
        Assert.Equal(AgentProgressResult.Applied, board.Apply(owner, Start("GPT-6.2-Astra")));
        var dispatch = board.Snapshot();
        string Request() => Assert.Single(SidebarAgentProgressPresentation.Project(dispatch, catalog.Snapshot()).Rows).Request;

        Assert.Equal("gpt-6.2-astra", Assert.Single(dispatch.Items).RequestedModelId);
        Assert.StartsWith("gpt-6.2-astra\uff08\u6d3e\u5355 ID\uff0c\u672a\u6838\u5bf9\u76ee\u5f55\uff09", Request());
        using (catalog.BeginFetch("codex", TestGeneration)!)
            Assert.False(catalog.Snapshot().HasCatalog); // Offline/failure retained no invented catalog.

        Publish(catalog, "codex", """[{"id":"GpT-6.2-Astra","displayName":"GPT\u20116.2 Astra (OAuth)"},{"id":"gpt-8.4-new","displayName":"Brand New Model"}]""");
        Assert.Equal("GPT\u20116.2 Astra (OAuth) \u00b7 High\uff08\u6d3e\u5355\uff09", Request());
        var frozen = catalog.Snapshot();
        var future = dispatch with { Items = [Assert.Single(dispatch.Items) with { RequestedModelId = "gpt-8.4-new" }] };
        Assert.StartsWith("Brand New Model", Assert.Single(SidebarAgentProgressPresentation.Project(future, frozen).Rows).Request);

        using (catalog.BeginFetch("codex", TestGeneration)!)
            Assert.Equal("GPT\u20116.2 Astra (OAuth) \u00b7 High\uff08\u6d3e\u5355\uff09", Request()); // No successful content.
        Publish(catalog, "codex", """[{"id":"gpt-6.2-astra","displayName":"new partial row"},{"id":"missing-display-name"}]""");
        Assert.Same(frozen, catalog.Snapshot());
        Assert.StartsWith("GPT\u20116.2 Astra (OAuth)", Request());

        Publish(catalog, "codex", "[]");
        Assert.True(catalog.Snapshot().HasCatalog);
        Assert.Contains("\u6a21\u578b\u672a\u8bb0\u5f55", Request());
        Assert.Single(frozen.Names, pair => pair.Key == "gpt-6.2-astra"); // Earlier snapshot is immutable.
        catalog.Forget("codex");
        Assert.False(catalog.Snapshot().HasCatalog);
        Assert.Contains("\u672a\u6838\u5bf9\u76ee\u5f55", Request());
    }

    [Fact]
    public void Multiple_providers_and_duplicate_names_conflict_deterministically_and_removed_fetches_cannot_return()
    {
        var catalog = new AgentProgressOAuthCatalog();
        using var removedFetch = catalog.BeginFetch("to-delete", TestGeneration)!;
        Publish(catalog, "to-delete", """[{"id":"gpt-6.2-astra","displayName":"Name Y"}]""");
        Publish(catalog, "kept", """[{"id":"gpt-6.2-astra","displayName":"Name X"}]""");
        Assert.Null(catalog.Snapshot().Names["gpt-6.2-astra"]);
        catalog.RetainOnly(["KEPT"]);
        Assert.Equal("Name X", catalog.Snapshot().Names["gpt-6.2-astra"]);
        using var old = JsonDocument.Parse("""[{"id":"gpt-6.2-astra","displayName":"stale"}]""");
        removedFetch.PublishFullResponse(old.RootElement);
        Assert.Equal("Name X", catalog.Snapshot().Names["gpt-6.2-astra"]);
        using var olderFetch = catalog.BeginFetch("kept", TestGeneration)!;
        Publish(catalog, "kept", """[{"id":"gpt-6.2-astra","displayName":"Latest"}]""");
        olderFetch.PublishFullResponse(old.RootElement);
        Assert.Equal("Latest", catalog.Snapshot().Names["gpt-6.2-astra"]);
        Publish(catalog, "kept", """[{"id":"gpt-6.2-astra","displayName":"Name X"},{"id":"GPT-6.2-Astra","displayName":"Name Y"}]""");
        var board = new AgentProgressBoard();
        board.SetEnabled(true);
        board.Apply(Guid.NewGuid(), Start("gpt-6.2-astra"));
        var display = Assert.Single(SidebarAgentProgressPresentation.Project(board.Snapshot(), catalog.Snapshot()).Rows).Request;
        Assert.Equal("gpt-6.2-astra \u00b7 High\uff08\u6d3e\u5355\uff09", display);
    }

    [Fact]
    public void Unsupported_ids_and_unsafe_names_do_not_reach_unauthenticated_display_labels()
    {
        var catalog = new AgentProgressOAuthCatalog();
        Publish(catalog, "codex", """[{"id":"gpt-6.2-astra","displayName":"https://example.invalid/test"},{"id":"future-model","displayName":"Text\u202eLabel"},{"id":"gpt-9.1","displayName":"Legitimate Display 9.1"}]""");
        Assert.Null(catalog.Snapshot().Names["gpt-6.2-astra"]);
        Assert.Null(catalog.Snapshot().Names["future-model"]);
        Assert.Equal("Legitimate Display 9.1", catalog.Snapshot().Names["gpt-9.1"]);

        var board = new AgentProgressBoard();
        board.SetEnabled(true);
        Assert.Equal(AgentProgressResult.Applied, board.Apply(Guid.NewGuid(), Start("caller-chosen-text")));
        var request = Assert.Single(SidebarAgentProgressPresentation.Project(board.Snapshot()).Rows).Request;
        Assert.Contains("\u6a21\u578b\u672a\u8bb0\u5f55", request);
        Assert.DoesNotContain("caller-chosen-text", request);
    }

    [Theory]
    [InlineData("model/path")]
    [InlineData("model\\path")]
    [InlineData("model..test")]
    [InlineData("https://example.invalid")]
    [InlineData("gpt\u202e-6.2")]
    [InlineData("model free text")]
    [InlineData("sk-proj-test-secret")]
    [InlineData("")]
    [InlineData(" gpt-6.2")]
    public void Board_rejects_noncanonical_dispatch_ids(string id)
    {
        var board = new AgentProgressBoard();
        board.SetEnabled(true);
        Assert.Equal(AgentProgressResult.Invalid, board.Apply(Guid.NewGuid(), Start(id)));
    }

    [Fact]
    public void Dispatch_id_is_start_only_and_incompatible_with_known_or_inherited_legacy_model()
    {
        var board = new AgentProgressBoard();
        board.SetEnabled(true);
        var owner = Guid.NewGuid();
        var start = Start("gpt-6.2-astra");
        Assert.Equal(AgentProgressResult.Invalid, board.Apply(owner, start with { RequestedModel = AgentProgressModel.Inherited }));
        Assert.Equal(AgentProgressResult.Invalid, board.Apply(owner, start with { RequestedModel = AgentProgressModel.Gpt62Sol }));
        Assert.Equal(AgentProgressResult.Applied, board.Apply(owner, start with { RequestedModel = AgentProgressModel.Unknown }));
        var update = new AgentProgressCommand(AgentProgressAction.Update, start.Id, 2, Stage: AgentProgressStage.Checking);
        Assert.Equal(AgentProgressResult.Invalid, board.Apply(owner, update with { RequestedModelId = "gpt-6.3-astra" }));
        var finish = new AgentProgressCommand(AgentProgressAction.Finish, start.Id, 3);
        Assert.Equal(AgentProgressResult.Invalid, board.Apply(owner, finish with { RequestedModelId = "gpt-6.3-astra" }));
        Assert.Equal(AgentProgressResult.Applied, board.Apply(owner, update));
        Assert.Equal("gpt-6.2-astra", Assert.Single(board.Snapshot().Items).RequestedModelId);
        Assert.Equal(AgentProgressResult.Applied, board.Apply(owner, finish));
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public async Task Optional_identifier_roundtrips_in_local_pipe_without_changing_legacy_frames()
    {
        if (!OperatingSystem.IsWindows()) return;
        string name = "LLMGateway.Tests.AgentProgressModel." + Guid.NewGuid().ToString("N");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        await using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        await Task.WhenAll(server.WaitForConnectionAsync(cts.Token), client.ConnectAsync(cts.Token));
        var owner = Guid.NewGuid();
        var request = new AgentProgressEnvelope(owner, Start("GPT-6.2-Astra"));
        var receive = AgentProgressPipeProtocol.ReadAsync(server, cts.Token);
        await AgentProgressPipeProtocol.WriteAsync(client, request, cts.Token);
        var received = await receive;
        Assert.Equal(request, received);
        var legacy = new AgentProgressEnvelope(owner, Start(null) with { RequestedModel = AgentProgressModel.Inherited });
        using var frame = new MemoryStream();
        await AgentProgressPipeProtocol.WriteAsync(frame, legacy, cts.Token);
        using var json = JsonDocument.Parse(frame.ToArray().AsMemory(4));
        var command = json.RootElement.GetProperty("Command");
        Assert.False(command.TryGetProperty("RequestedModelId", out _));
        Assert.Equal("Inherited", command.GetProperty("RequestedModel").GetString());
        frame.Position = 0;
        Assert.Equal(legacy, await AgentProgressPipeProtocol.ReadAsync(frame, cts.Token));
    }

    [Theory]
    [InlineData("123")]
    [InlineData("true")]
    [InlineData("\"../../path\"")]
    [InlineData("\"contains free text\"")]
    [InlineData("\"gpt-6.2\\u202e\"")]
    [InlineData("\"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\"")]
    [SupportedOSPlatform("windows")]
    public async Task Wire_model_id_rejects_invalid_scalar_and_cannot_be_attached_to_child_close(string malformed)
    {
        if (!OperatingSystem.IsWindows()) return;
        var json = """{"Reporter":"00000000-0000-0000-0000-000000000001","Command":{"Action":"Start","RequestedModelId":""" + malformed + "}}";
        var bytes = Encoding.UTF8.GetBytes(json);
        using var input = new MemoryStream(bytes);
        Assert.Null(await AgentProgressPipeProtocol.ReadCliInputAsync(input, CancellationToken.None));
        using var frame = new MemoryStream(new byte[4 + bytes.Length]);
        var prefix = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(prefix, bytes.Length);
        frame.Write(prefix);
        frame.Write(bytes);
        frame.Position = 0;
        Assert.Null(await AgentProgressPipeProtocol.ReadAsync(frame, CancellationToken.None));
        var close = """{"ChildFinish":{"Id":"00000000-0000-0000-0000-000000000001","Capability":"00000000-0000-0000-0000-000000000002","RequestedModelId":"gpt-6.2-astra"}}""";
        using var childInput = new MemoryStream(Encoding.UTF8.GetBytes(close));
        Assert.Null(await AgentProgressPipeProtocol.ReadCliInputAsync(childInput, CancellationToken.None));
    }

    [Fact]
    public void Metadata_is_bounded_and_overlarge_fetch_does_not_replace_success()
    {
        var catalog = new AgentProgressOAuthCatalog();
        Publish(catalog, "codex", """[{"id":"gpt-6.2-astra","displayName":"Retained"}]""");
        var oversized = Enumerable.Range(0, 513).Select(i => new { id = "gpt-" + i, displayName = "New" });
        Publish(catalog, "codex", JsonSerializer.Serialize(oversized));
        Assert.Equal("Retained", catalog.Snapshot().Names["gpt-6.2-astra"]);

        var pending = Enumerable.Range(0, 31)
            .Select(i => Assert.IsType<AgentProgressOAuthCatalog.Fetch>(catalog.BeginFetch("pending-" + i, TestGeneration))).ToArray();
        Assert.Null(catalog.BeginFetch("over-capacity", TestGeneration));
        foreach (var request in pending) request.Dispose();
        using var recovered = catalog.BeginFetch("over-capacity", TestGeneration);
        Assert.NotNull(recovered);
    }

    private static void Publish(AgentProgressOAuthCatalog catalog, string provider, string content)
    {
        using var fetch = catalog.BeginFetch(provider, TestGeneration)!;
        using var document = JsonDocument.Parse(content);
        fetch.PublishFullResponse(document.RootElement);
    }
}
