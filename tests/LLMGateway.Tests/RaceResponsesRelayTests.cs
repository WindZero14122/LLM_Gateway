using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Core.Usage;
using LLMGateway.Core.Diagnostics;
using LLMGateway.Infrastructure;
using LLMGateway.Providers;
using LLMGateway.Providers.Protocols;
using LLMGateway.Server;
using LLMGateway.Server.Diagnostics;
using LLMGateway.Server.OAuth;
using LLMGateway.Server.Testing;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;

namespace LLMGateway.Tests;

public sealed class RaceResponsesRelayTests
{
    [Fact]
    public async Task Stream_bridge_keeps_trailing_usage_in_the_completed_event_and_replay_capture()
    {
        var downstream = NewContext("Bearer account-a");
        var race = NewContext("Bearer account-a");
        race.Response.ContentType = "text/event-stream";
        string? saved = null;
        await using var bridge = new RaceResponsesRelay.ChatToResponsesStream(
            downstream, race, "race", new ResponsesToolNameMap(), onCompleted: value => saved = value);
        await bridge.WriteAsync(Encoding.UTF8.GetBytes("data: {\"choices\":[{\"delta\":{\"content\":\"hello\"},\"finish_reason\":\"stop\"}]}\n\n"));
        Assert.Null(saved);
        await bridge.WriteAsync(Encoding.UTF8.GetBytes("data: {\"choices\":[],\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":2,\"total_tokens\":12}}\n\n"));
        Assert.NotNull(saved);
        Assert.Contains("\"input_tokens\":10", saved, StringComparison.Ordinal);
        await bridge.WriteAsync(Encoding.UTF8.GetBytes("data: [DONE]\n\n"));
        await bridge.CompleteAsync(CancellationToken.None);
        Assert.Equal(saved, bridge.CompletedCapture);
    }
    [Fact]
    public async Task Stream_bridge_discards_json_error_after_converted_output_has_started()
    {
        var downstreamBody = new MemoryStream();
        var downstream = NewContext("Bearer account-a", downstreamBody);
        var raceContext = NewContext("Bearer account-a");
        raceContext.Response.ContentType = "text/event-stream";
        var bridge = new RaceResponsesRelay.ChatToResponsesStream(
            downstream, raceContext, "race", new ResponsesToolNameMap());

        await bridge.WriteAsync(Encoding.UTF8.GetBytes(
            "data: {\"choices\":[{\"delta\":{\"content\":\"partial\"}}]}\n\n"));
        raceContext.Response.StatusCode = StatusCodes.Status502BadGateway;
        raceContext.Response.ContentType = "application/json";
        await bridge.WriteAsync(Encoding.UTF8.GetBytes("{\"error\":{\"message\":\"upstream failed\"}}"));
        await bridge.CompleteAsync(CancellationToken.None);
        await bridge.DisposeAsync();

        var output = Encoding.UTF8.GetString(downstreamBody.ToArray());
        Assert.Contains("response.output_text.delta", output);
        Assert.DoesNotContain("upstream failed", output);
        Assert.DoesNotContain("response.failed", output);
    }

    [Fact]
    public async Task Competition_success_returns_responses_and_records_only_race_ledger()
    {
        var upstream = new RecordingUpstreamClient((request, _) => Task.FromResult(Success("winner")));
        var fixture = CreateFixture(upstream, [Member("primary", RaceMemberStage.Competition), Member("backup", RaceMemberStage.Fallback)]);
        var context = NewContext("Bearer account-a");

        await fixture.Relay.ForwardAsync(context, fixture.Pool, Request("hello"));

        Assert.True(context.Response.StatusCode == StatusCodes.Status200OK, ReadBody(context));
        using var response = JsonDocument.Parse(ReadBody(context));
        Assert.Equal("response", response.RootElement.GetProperty("object").GetString());
        Assert.Equal("completed", response.RootElement.GetProperty("status").GetString());
        Assert.Contains("winner", response.RootElement.GetRawText());
        var record = Assert.Single(await fixture.Ledger.GetRecentAsync());
        Assert.Equal(LogicalRequestStatus.Succeeded, record.FinalStatus);
        Assert.Equal("Competition", Assert.Single(record.Attempts).PoolStage);
    }

    [Fact]
    public async Task Same_pool_continuation_replays_history_instead_of_sending_only_the_raw_delta()
    {
        var upstream = new RecordingUpstreamClient((_, _) => Task.FromResult(Success("first answer")));
        var fixture = CreateFixture(upstream, [Member("primary", RaceMemberStage.Competition)]);
        var first = NewContext("Bearer account-a");

        await fixture.Relay.ForwardAsync(first, fixture.Pool, Request("first task"), portableContextEnabled: true);
        using var firstResponse = JsonDocument.Parse(ReadBody(first));
        var firstResponseId = firstResponse.RootElement.GetProperty("id").GetString();
        Assert.False(string.IsNullOrWhiteSpace(firstResponseId));

        var continuation = JsonSerializer.Serialize(new
        {
            model = "race",
            previous_response_id = firstResponseId,
            input = "continue",
            stream = false
        });
        var second = NewContext("Bearer account-a");
        await fixture.Relay.ForwardAsync(second, fixture.Pool, continuation, portableContextEnabled: true);

        Assert.Equal(StatusCodes.Status200OK, second.Response.StatusCode);
        Assert.Equal(2, upstream.Requests.Count);
        using var sent = JsonDocument.Parse(upstream.Requests[1].RawJson);
        var messages = sent.RootElement.GetProperty("messages").GetRawText();
        Assert.Contains("first task", messages, StringComparison.Ordinal);
        Assert.Contains("first answer", messages, StringComparison.Ordinal);
        Assert.Contains("continue", messages, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Output_budget_preflight_stays_open_when_an_eligible_first_party_race_member_strips_the_limit()
    {
        var upstream = new RecordingUpstreamClient((_, _) => Task.FromResult(Success("winner")));
        var fixture = CreateFixture(upstream,
            [Member("primary", RaceMemberStage.Competition), Member("codex", RaceMemberStage.Fallback)],
            providerKind: id => id == "codex" ? ProviderKind.CodexOAuth : ProviderKind.OpenAiCompatibleApiKey);
        var request = JsonSerializer.Serialize(new
        {
            model = "race",
            input = "continue",
            max_output_tokens = 256_000,
            stream = false
        });
        var context = NewContext("Bearer account-a");

        await fixture.Relay.ForwardAsync(context, fixture.Pool, request);

        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        Assert.Single(upstream.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Race_compaction_bounds_oversized_history_without_rejecting(bool streaming)
    {
        var upstream = new RecordingUpstreamClient((_, _) => Task.FromResult(Success("small summary")));
        var fixture = CreateFixture(upstream, [Member("primary", RaceMemberStage.Competition)]);
        var context = NewContext("Bearer account-a");
        const string sensitivePrefix = "RACE_CHECKPOINT_PRIVATE_TEXT_";
        var recentText = sensitivePrefix + new string('x', CodexCompactionText.MaxMergedCheckpointJsonBytes);
        var request = JsonSerializer.Serialize(new
        {
            model = "race",
            input = new object[]
            {
                new { type = "message", role = "user", content = new[] { new { type = "input_text", text = recentText } } },
                new { type = "compaction_trigger" }
            },
            stream = streaming
        });

        await fixture.Relay.ForwardAsync(context, fixture.Pool, request);

        var response = ReadBody(context);
        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        Assert.Contains("lgw4:", response, StringComparison.Ordinal);
        Assert.True(response.Length < 150_000);
        Assert.DoesNotContain(sensitivePrefix, response, StringComparison.Ordinal);
        Assert.DoesNotContain("small summary", response, StringComparison.Ordinal);
        Assert.Single(upstream.Requests);
    }

    [Fact]
    public async Task Race_compaction_can_deliver_locally_without_changing_failed_attempt_accounting()
    {
        var upstream = new RecordingUpstreamClient((_, _) => Task.FromResult(Failure()));
        var fixture = CreateFixture(upstream, [Member("primary", RaceMemberStage.Competition)]);
        var context = NewContext("Bearer account-a");

        await fixture.Relay.ForwardAsync(context, fixture.Pool,
            """{"model":"race","input":[{"type":"message","role":"user","content":"Finish building the release."},{"type":"compaction_trigger"}],"stream":true}""");

        Assert.Equal(200, context.Response.StatusCode);
        Assert.Contains("lgw4:", ReadBody(context), StringComparison.Ordinal);
        Assert.Single(upstream.Requests);
        var logical = Assert.Single(await fixture.Ledger.GetRecentAsync());
        Assert.Equal(200, logical.FinalStatusCode);
        Assert.True(logical.IsStreaming);
        var attempt = Assert.Single(logical.Attempts);
        Assert.Equal(503, attempt.StatusCode);
        Assert.False(attempt.IsWinner);
    }

    [Fact]
    public async Task Failed_competition_uses_configured_fallback()
    {
        var upstream = new RecordingUpstreamClient((request, _) => Task.FromResult(
            ModelId(request) == "primary" ? Failure() : Success("fallback")));
        var fixture = CreateFixture(upstream, [Member("primary", RaceMemberStage.Competition), Member("backup", RaceMemberStage.Fallback)],
            defaultEffort: ReasoningEffort.Medium);
        var context = NewContext("Bearer account-a");

        await fixture.Relay.ForwardAsync(context, fixture.Pool, Request("hello"));

        Assert.Contains("fallback", ReadBody(context));
        Assert.Equal(2, upstream.Requests.Count);
        Assert.All(upstream.Requests, sent =>
        {
            using var payload = JsonDocument.Parse(sent.RawJson);
            Assert.Equal("medium", payload.RootElement.GetProperty("reasoning_effort").GetString());
        });
        var record = Assert.Single(await fixture.Ledger.GetRecentAsync());
        Assert.Contains(record.Attempts, attempt => attempt.ProviderModelId == "backup" && attempt.IsWinner && attempt.PoolStage == "Fallback");
    }

    [Fact]
    public async Task Streaming_emits_converted_first_output_before_upstream_completes()
    {
        var releaseTail = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var upstream = new RecordingUpstreamClient((_, _) => Task.FromResult(StreamingResponse(
            "data: {\"choices\":[{\"delta\":{\"content\":\"first\"}}]}\r\n\r\ndata: {\"choices\":[{\"delta\":{\"content\":\" sec",
            "ond\"}}]}\r\n\r\ndata: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}\r\n\r\ndata: [DONE]\r\n\r\n",
            firstRead,
            releaseTail)));
        var fixture = CreateFixture(upstream, [Member("primary", RaceMemberStage.Competition)]);
        var probe = new SignalingWriteStream();
        var context = NewContext("Bearer account-a", probe);
        var pending = fixture.Relay.ForwardAsync(context, fixture.Pool, Request("hello", streaming: true));

        try
        {
            await firstRead.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await probe.FirstOutput.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Contains("response.output_text.delta", probe.Text);
            Assert.False(pending.IsCompleted);
        }
        finally
        {
            releaseTail.TrySetResult();
        }

        await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains("response.completed", probe.Text);
        Assert.Single(await fixture.Ledger.GetRecentAsync());
    }

    [Fact]
    public async Task Streaming_failure_after_forwarded_output_aborts_without_completion_or_replay_cache()
    {
        var upstream = new RecordingUpstreamClient((_, _) => Task.FromResult(StreamingFailureAfterOutput()));
        var fixture = CreateFixture(upstream, [Member("primary", RaceMemberStage.Competition)]);
        var probe = new SignalingWriteStream();
        var context = NewContext("Bearer account-a", probe);
        var lifetime = new TrackingRequestLifetimeFeature();
        context.Features.Set<IHttpRequestLifetimeFeature>(lifetime);

        var exception = await Assert.ThrowsAsync<IOException>(
            () => fixture.Relay.ForwardAsync(context, fixture.Pool, Request("hello", streaming: true)));

        Assert.Contains("truncated", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(lifetime.WasAborted);
        Assert.Contains("response.output_text.delta", probe.Text);
        Assert.DoesNotContain("response.completed", probe.Text);
        Assert.DoesNotContain("race_output_failed", probe.Text);
        var responseId = ReadCreatedResponseId(probe.Text);
        var continuation = NewContext("Bearer account-a");
        await fixture.Relay.ForwardAsync(continuation, fixture.Pool,
            $"{{\"model\":\"race\",\"previous_response_id\":\"{responseId}\",\"input\":\"next\"}}");

        Assert.Equal(StatusCodes.Status409Conflict, continuation.Response.StatusCode);
        Assert.Single(upstream.Requests);
        Assert.Single(await fixture.Ledger.GetRecentAsync());
    }

    [Fact]
    public async Task Namespaced_tool_identity_is_restored_in_responses_output()
    {
        var upstream = new RecordingUpstreamClient((request, _) =>
        {
            Assert.Equal("primary", ModelId(request));
            using var chatRequest = JsonDocument.Parse(request.RawJson);
            var chatToolName = chatRequest.RootElement.GetProperty("tools")[0]
                .GetProperty("function").GetProperty("name").GetString();
            Assert.False(string.IsNullOrWhiteSpace(chatToolName));
            return Task.FromResult(ToolCallSuccess(chatToolName!));
        });
        var fixture = CreateFixture(upstream, [Member("primary", RaceMemberStage.Competition, Capability.ToolCalling)]);
        const string request = """{"model":"race","input":"run tool","tools":[{"type":"namespace","name":"test","tools":[{"type":"function","name":"lookup","parameters":{"type":"object","properties":{}}}]}]}""";
        var context = NewContext("Bearer account-a");

        await fixture.Relay.ForwardAsync(context, fixture.Pool, request);

        var responseBody = ReadBody(context);
        Assert.True(context.Response.StatusCode == StatusCodes.Status200OK, responseBody);
        using var response = JsonDocument.Parse(responseBody);
        var call = response.RootElement.GetProperty("output").EnumerateArray().Single(item => item.GetProperty("type").GetString() == "function_call");
        Assert.Equal("test", call.GetProperty("namespace").GetString());
        Assert.Equal("lookup", call.GetProperty("name").GetString());
    }

    [Fact]
    public async Task Replay_uses_authenticated_partition_across_token_rotation_and_never_forwards_previous_id()
    {
        var observedContinuation = string.Empty;
        var upstream = new RecordingUpstreamClient((request, _) =>
        {
            if (request.RawJson.Contains("follow-up", StringComparison.Ordinal)) observedContinuation = request.RawJson;
            return Task.FromResult(Success("answer"));
        });
        var fixture = CreateFixture(upstream, [Member("primary", RaceMemberStage.Competition)]);
        var first = NewContext("Bearer account-a");
        first.Items[typeof(GatewayAuthenticationPartition)] = GatewayAuthenticationPartition.ForCodexClientToken("a");
        await fixture.Relay.ForwardAsync(first, fixture.Pool, Request("original"));
        using var firstResponse = JsonDocument.Parse(ReadBody(first));
        var responseId = firstResponse.RootElement.GetProperty("id").GetString();
        var followup = NewContext("Bearer refreshed-account-a");
        followup.Items[typeof(GatewayAuthenticationPartition)] = GatewayAuthenticationPartition.ForCodexClientToken("a");
        await fixture.Relay.ForwardAsync(followup, fixture.Pool, $"{{\"model\":\"race\",\"previous_response_id\":\"{responseId}\",\"input\":\"follow-up\"}}");

        Assert.Equal(StatusCodes.Status200OK, followup.Response.StatusCode);
        using (var forwarded = JsonDocument.Parse(observedContinuation))
        {
            Assert.False(forwarded.RootElement.TryGetProperty("previous_response_id", out _));
            Assert.Contains("original", observedContinuation);
            Assert.Contains("answer", observedContinuation);
        }

        var spoofedPartition = NewContext("Bearer refreshed-account-a");
        spoofedPartition.Items[typeof(GatewayAuthenticationPartition)] = GatewayAuthenticationPartition.ForCodexClientToken("b");
        await fixture.Relay.ForwardAsync(spoofedPartition, fixture.Pool, $"{{\"model\":\"race\",\"previous_response_id\":\"{responseId}\",\"input\":\"follow-up\"}}");
        Assert.Equal(StatusCodes.Status409Conflict, spoofedPartition.Response.StatusCode);
        Assert.Collection(upstream.Requests, _ => { }, _ => { });
        Assert.Collection(await fixture.Ledger.GetRecentAsync(), _ => { }, _ => { });
    }

    [Fact]
    public async Task Oversized_replay_entry_is_not_cached_and_continuation_returns_409()
    {
        var upstream = new RecordingUpstreamClient((_, _) => Task.FromResult(Success(new string('x', 8 * 1024 * 1024 + 64))));
        var fixture = CreateFixture(upstream, [Member("primary", RaceMemberStage.Competition)]);
        var first = NewContext("Bearer account-a");
        await fixture.Relay.ForwardAsync(first, fixture.Pool, Request("large"));
        using var response = JsonDocument.Parse(ReadBody(first));
        var responseId = response.RootElement.GetProperty("id").GetString();
        var followup = NewContext("Bearer account-a");

        await fixture.Relay.ForwardAsync(followup, fixture.Pool, $"{{\"model\":\"race\",\"previous_response_id\":\"{responseId}\",\"input\":\"next\"}}");

        Assert.Equal(StatusCodes.Status409Conflict, followup.Response.StatusCode);
        Assert.Single(upstream.Requests);
    }

    [Fact]
    public async Task Streaming_saves_replay_snapshot_immediately_upon_completed_event()
    {
        var releaseTail = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        releaseTail.SetResult();
        var upstream = new RecordingUpstreamClient((request, _) =>
        {
            if (request.IsStreaming)
            {
                return Task.FromResult(StreamingResponse(
                    "data: {\"choices\":[{\"delta\":{\"content\":\"first\"}}]}\r\n\r\n",
                    "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}\r\n\r\ndata: [DONE]\r\n\r\n",
                    new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
                    releaseTail));
            }
            return Task.FromResult(Success("continuation"));
        });
        var fixture = CreateFixture(upstream, [Member("primary", RaceMemberStage.Competition)]);
        var probe = new SignalingWriteStream();
        var context = NewContext("Bearer account-a", probe);

        await fixture.Relay.ForwardAsync(context, fixture.Pool, Request("hello", streaming: true));

        Assert.Contains("response.completed", probe.Text);
        var responseId = ReadCreatedResponseId(probe.Text);

        // Immediate continuation should find the saved response in replay cache
        var followup = NewContext("Bearer account-a");
        await fixture.Relay.ForwardAsync(followup, fixture.Pool,
            $"{{\"model\":\"race\",\"previous_response_id\":\"{responseId}\",\"input\":\"next\"}}");

        Assert.Equal(StatusCodes.Status200OK, followup.Response.StatusCode);
    }

    [Theory]
    [InlineData(true, true, StatusCodes.Status200OK)]
    [InlineData(true, false, StatusCodes.Status422UnprocessableEntity)]
    [InlineData(false, true, StatusCodes.Status422UnprocessableEntity)]
    [InlineData(false, false, StatusCodes.Status200OK)]
    public async Task Media_requires_its_own_capability(bool isVideo, bool videoSupported, int expectedStatus)
    {
        var upstream = new RecordingUpstreamClient((_, _) => Task.FromResult(Success("media")));
        var capabilities = CapabilityProfile.FromStates(new Dictionary<Capability, CapabilityState>
        {
            [Capability.TextGeneration] = CapabilityState.Supported,
            [Capability.Video] = videoSupported ? CapabilityState.Supported : CapabilityState.Unsupported,
            [Capability.Vision] = videoSupported ? CapabilityState.Unsupported : CapabilityState.Supported
        });
        var fixture = CreateFixture(upstream, [Member("primary", RaceMemberStage.Competition)], capabilities);
        var context = NewContext("Bearer account-a");
        var part = isVideo
            ? "{\"type\":\"input_video\",\"video_url\":\"https://example.com/v.mp4\"}"
            : "{\"type\":\"input_image\",\"image_url\":\"https://example.com/i.png\"}";
        await fixture.Relay.ForwardAsync(context, fixture.Pool,
            "{\"model\":\"race\",\"input\":[{\"role\":\"user\",\"content\":[" + part + "]}]}" );
        Assert.Equal(expectedStatus, context.Response.StatusCode);
    }

    [Theory]
    [InlineData(true, true, null)]
    [InlineData(false, true, null)]
    [InlineData(true, false, null)]
    [InlineData(false, false, null)]
    [InlineData(false, true, "mode")]
    [InlineData(true, false, "configuration_update")]
    [InlineData(false, false, "none")]
    public async Task Encrypted_agent_message_uses_only_exact_first_party_race_member(bool streaming, bool portable, string? control)
    {
        var upstream = new RecordingUpstreamClient((_, _) => Task.FromResult(Success("third-party")));
        var executor = new RecordingCodexExecutor(Completed("native-recovery"), Completed("native-followup"));
        var accounts = new[] {
            Account("codex-model", "codex-model", "subject-a") with
            {
                MetadataJson = """{"chatgptAccountId":"account"}"""
            },
            Account("other", "codex-model", "subject-b"),
        };
        var fixture = CreateFixture(
            upstream,
            [Member("codex-model", RaceMemberStage.Fallback), Member("stub-model", RaceMemberStage.Competition)],
            providerKind: id => id == "codex-model" ? ProviderKind.CodexOAuth : ProviderKind.OpenAiCompatibleApiKey,
            services: services =>
            {
                services.AddSingleton<ICodexResponsesExecutor>(executor);
                services.AddSingleton(new CodexAccountResolver(new FixedCodexAccounts(accounts)));
            }, testConcurrency: 1, defaultEffort: ReasoningEffort.High);
        var (context, store, session) = AuthenticatedContextWithDiagnostics(fixture, "account", "subject-a");
        var input = System.Text.Json.Nodes.JsonNode.Parse(EncryptedAgentMessageRequest(streaming))!.AsObject();
        if (control == "mode")
            input["reasoning"] = System.Text.Json.Nodes.JsonNode.Parse("""{"mode":"persistent"}""");
        else if (control == "configuration_update")
            input["input"]!.AsArray().Insert(0, System.Text.Json.Nodes.JsonNode.Parse(
                """{"type":"configuration_update","reasoning":{"effort":"low"}}"""));
        else if (control == "none")
            input["reasoning"] = System.Text.Json.Nodes.JsonNode.Parse("""{"effort":"none"}""");
        var encrypted = input.ToJsonString();
        context.Request.Headers["session-id"] = "native-session";
        context.Request.Headers["x-codex-turn-state"] = "native-turn";
        context.Request.Headers["thread-id"] = "native-thread";
        context.Request.Headers["x-client-request-id"] = "native-request";
        context.Request.Headers["x-codex-window-id"] = "unsafe\r\nheader";
        context.Request.Headers["X-Evil"] = "blocked";

        var previousDiagnostic = DiagnosticExecution.Current;
        DiagnosticExecution.Current = session;
        try
        {
            using var occupied = await fixture.ConcurrencyGate.AcquireAsync("codex-model", 1, CancellationToken.None);
            var recovery = fixture.Relay.ForwardAsync(context, fixture.Pool, encrypted, portableContextEnabled: portable);
            Assert.False(recovery.IsCompleted);
            Assert.Empty(executor.Requests);
            occupied.Dispose();
            await recovery.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            DiagnosticExecution.Current = previousDiagnostic;
        }

        Assert.True(context.Response.StatusCode == StatusCodes.Status200OK,
            $"status={context.Response.StatusCode}; body={ReadBody(context)}; executor={executor.Requests.Count}; upstream={upstream.Requests.Count}");
        var sent = Assert.Single(executor.Requests);
        Assert.Contains("opaque-agent-payload", sent, StringComparison.Ordinal);
        using var nativeRequest = JsonDocument.Parse(sent);
        if (control == "mode")
        {
            var reasoning = nativeRequest.RootElement.GetProperty("reasoning");
            Assert.Equal("persistent", reasoning.GetProperty("mode").GetString());
            Assert.False(reasoning.TryGetProperty("effort", out _));
        }
        else if (control == "configuration_update")
        {
            Assert.False(nativeRequest.RootElement.TryGetProperty("reasoning", out _));
            Assert.Contains("configuration_update", sent, StringComparison.Ordinal);
        }
        else
        {
            Assert.Equal(control ?? "high", nativeRequest.RootElement.GetProperty("reasoning").GetProperty("effort").GetString());
        }
        Assert.Equal("codex-model", executor.Provider?.Id);
        Assert.Equal("codex-model", executor.AccountId);
        Assert.Equal("native-session", executor.SessionId);
        Assert.Equal("native-turn", executor.ForwardedHeaders!["x-codex-turn-state"]);
        Assert.Equal("native-thread", executor.ForwardedHeaders["thread-id"]);
        Assert.Equal("native-request", executor.ForwardedHeaders["x-client-request-id"]);
        Assert.False(executor.ForwardedHeaders.ContainsKey("x-codex-window-id"));
        Assert.False(executor.ForwardedHeaders.ContainsKey("Authorization"));
        Assert.False(executor.ForwardedHeaders.ContainsKey("X-Evil"));
        Assert.DoesNotContain("opaque-agent-payload", ReadBody(context), StringComparison.Ordinal);
        Assert.Empty(upstream.Requests);
        Assert.Empty(await fixture.Ledger.GetRecentAsync());
        session.Fail(context.Response.StatusCode);
        await session.SaveAsync();
        var record = Assert.Single(store.Records);
        Assert.Equal("opaque_agent_message_not_portable", record.Configuration["replay.recovery.reason"]);
        Assert.Equal("1", record.Configuration["replay.recovery.first_party_candidates"]);
        Assert.Equal("True", record.Configuration["replay.recovery.upstream_sent"]);
        Assert.Equal("False", record.Configuration["replay.recovery.third_party_sent"]);
        Assert.Equal("True", record.Configuration["replay.recovery.encrypted_preserved"]);
        Assert.DoesNotContain("opaque-agent-payload", JsonSerializer.Serialize(record), StringComparison.Ordinal);
        {
            var next = AuthenticatedContext(fixture, "account", "subject-a");
            await fixture.Relay.ForwardAsync(next, fixture.Pool,
                """{"model":"race","previous_response_id":"native-recovery","input":"Continue."}""",
                portableContextEnabled: portable);
            Assert.Equal(StatusCodes.Status200OK, next.Response.StatusCode);
            Assert.Equal(2, executor.Requests.Count);
            Assert.Equal("codex-model", executor.AccountId);
            Assert.Empty(upstream.Requests);
        }

    }

    [Theory]
    [InlineData(0, "account", "subject-a", true)]
    [InlineData(1, "missing", "subject-a", true)]
    [InlineData(1, "account", "different-subject", true)]
    [InlineData(0, "account", "subject-a", false)]
    [InlineData(1, "missing", "subject-a", false)]
    [InlineData(1, "account", "different-subject", false)]
    public async Task Encrypted_agent_message_refuses_ambiguous_or_mismatched_first_party_members_without_sending(
        int accountCount,
        string tokenAccount,
        string tokenSubject, bool portable)
    {
        var upstream = new RecordingUpstreamClient((_, _) => Task.FromResult(Success("third-party")));
        var executor = new RecordingCodexExecutor(Completed("must-not-run"));
        var accountsById = new Dictionary<string, OAuthAccount>(StringComparer.Ordinal);
        if (accountCount > 0 && !string.Equals(tokenAccount, "missing", StringComparison.Ordinal))
            accountsById[tokenAccount] = Account(tokenAccount, "codex-a", "subject-a");
        var accounts = accountsById.Values.ToArray();
        var members = new[] { Member("codex-a", RaceMemberStage.Competition) };
        var fixture = CreateFixture(
            upstream,
            members,
            providerKind: static _ => ProviderKind.CodexOAuth,
            services: services =>
            {
                services.AddSingleton<ICodexResponsesExecutor>(executor);
                services.AddSingleton(new CodexAccountResolver(new FixedCodexAccounts(accounts)));
            });
        var (context, store, session) = AuthenticatedContextWithDiagnostics(fixture, tokenAccount, tokenSubject);

        var previousDiagnostic = DiagnosticExecution.Current;
        DiagnosticExecution.Current = session;
        try
        {
            await fixture.Relay.ForwardAsync(context, fixture.Pool, EncryptedAgentMessageRequest(streaming: false), portableContextEnabled: portable);
        }
        finally
        {
            DiagnosticExecution.Current = previousDiagnostic;
        }

        Assert.Equal(StatusCodes.Status409Conflict, context.Response.StatusCode);
        using var error = JsonDocument.Parse(ReadBody(context));
        Assert.Equal("opaque_agent_message_requires_native_route",
            error.RootElement.GetProperty("error").GetProperty("code").GetString());
        Assert.DoesNotContain("opaque-agent-payload", ReadBody(context), StringComparison.Ordinal);
        Assert.Empty(executor.Requests);
        Assert.Empty(upstream.Requests);
        Assert.Empty(await fixture.Ledger.GetRecentAsync());
        session.Fail(context.Response.StatusCode); await session.SaveAsync();
        var record = Assert.Single(store.Records);
        Assert.Equal("0", record.Configuration["replay.recovery.first_party_candidates"]);
        Assert.Equal("False", record.Configuration["replay.recovery.upstream_sent"]);
        Assert.Equal("False", record.Configuration["replay.recovery.third_party_sent"]);
        Assert.Equal("True", record.Configuration["replay.recovery.unavailable"]);
        Assert.DoesNotContain("opaque-agent-payload", JsonSerializer.Serialize(record), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Encrypted_agent_message_refuses_multiple_exact_first_party_members_without_sending(bool portable)
    {
        var upstream = new RecordingUpstreamClient((_, _) => Task.FromResult(Success("third-party")));
        var executor = new RecordingCodexExecutor(Completed("must-not-run"));
        var accounts = new[] { Account("account", "codex", "subject-a") };
        var fixture = CreateFixture(
            upstream,
            [Member("codex-a", RaceMemberStage.Competition), Member("codex-b", RaceMemberStage.Competition)],
            providerKind: static _ => ProviderKind.CodexOAuth,
            providerId: static _ => "codex",
            services: services =>
            {
                services.AddSingleton<ICodexResponsesExecutor>(executor);
                services.AddSingleton(new CodexAccountResolver(new FixedCodexAccounts(accounts)));
            });
        var (context, store, session) = AuthenticatedContextWithDiagnostics(fixture, "account", "subject-a");

        var previousDiagnostic = DiagnosticExecution.Current;
        DiagnosticExecution.Current = session;
        try
        {
            await fixture.Relay.ForwardAsync(context, fixture.Pool, EncryptedAgentMessageRequest(streaming: false), portableContextEnabled: portable);
        }
        finally
        {
            DiagnosticExecution.Current = previousDiagnostic;
        }

        Assert.Equal(StatusCodes.Status409Conflict, context.Response.StatusCode);
        using var error = JsonDocument.Parse(ReadBody(context));
        Assert.Equal("opaque_agent_message_requires_native_route",
            error.RootElement.GetProperty("error").GetProperty("code").GetString());
        Assert.DoesNotContain("opaque-agent-payload", ReadBody(context), StringComparison.Ordinal);
        Assert.Empty(executor.Requests);
        Assert.Empty(upstream.Requests);
        Assert.Empty(await fixture.Ledger.GetRecentAsync());
        session.Fail(context.Response.StatusCode); await session.SaveAsync();
        var record = Assert.Single(store.Records);
        Assert.Equal("2", record.Configuration["replay.recovery.first_party_candidates"]);
        Assert.Equal("False", record.Configuration["replay.recovery.upstream_sent"]);
        Assert.Equal("False", record.Configuration["replay.recovery.third_party_sent"]);
        Assert.Equal("True", record.Configuration["replay.recovery.unavailable"]);
        Assert.DoesNotContain("opaque-agent-payload", JsonSerializer.Serialize(record), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("subject-mismatch")]
    [InlineData("provider-mismatch")]
    public async Task Exact_codex_account_resolution_never_falls_back_to_provider_default(string scenario)
    {
        var account = Account("account", "codex", "subject-a");
        var repository = new FixedCodexAccounts([account]);
        var resolver = new CodexAccountResolver(repository);
        var provider = new Provider("codex", "Codex", string.Empty, ProviderKind.CodexOAuth);
        var token = scenario switch
        {
            "missing" => new CodexClientToken("other", "subject-a", null, DateTimeOffset.UtcNow.AddHours(1)),
            "subject-mismatch" => new CodexClientToken("account", "subject-b", null, DateTimeOffset.UtcNow.AddHours(1)),
            _ => new CodexClientToken("account", "subject-a", null, DateTimeOffset.UtcNow.AddHours(1)),
        };
        if (scenario == "provider-mismatch")
            provider = new Provider("other-provider", "Other Codex", string.Empty, ProviderKind.CodexOAuth);

        Assert.Null(await resolver.ResolveExactAsync(provider, token));
    }

    private static Fixture CreateFixture(
        RecordingUpstreamClient upstream,
        IReadOnlyList<RaceModelMember> members,
        CapabilityProfile? capabilities = null,
        Func<string, ProviderKind>? providerKind = null,
        Func<string, string>? providerId = null,
        Action<IServiceCollection>? services = null,
        int testConcurrency = 4,
        ReasoningEffort? defaultEffort = null)
    {
        var catalog = new GatewayCatalog();
        var ids = members.Select(member => member.ProviderModelId).Distinct(StringComparer.Ordinal).ToArray();
        foreach (var id in ids)
        {
            var kind = providerKind?.Invoke(id) ?? ProviderKind.OpenAiCompatibleApiKey;
            var resolvedProviderId = providerId?.Invoke(id) ?? id;
            catalog.UpsertProvider(kind == ProviderKind.CodexOAuth
                ? new Provider(resolvedProviderId, resolvedProviderId, string.Empty, kind, testConcurrency: testConcurrency)
                : new Provider(resolvedProviderId, resolvedProviderId, $"https://{id}.example/v1", kind, testConcurrency: testConcurrency));
            catalog.UpsertProviderModel(new ProviderModel(id, resolvedProviderId, id,
                capabilities ?? CapabilityProfile.FromSupported(Capability.TextGeneration, Capability.ToolCalling, Capability.Vision)));
        }

        var ledger = new InMemoryUsageLedger();
        var concurrencyGate = new TestConcurrencyGate();
        var service = new RaceExecutionService(catalog, new TestCredentialResolver(), upstream,
            new MeaningfulOutputDetector(), new TestAuditSink(), ledger, concurrencyGate);
        var replayStores = new ResponsesReplayStores();
        return new Fixture(new RaceResponsesRelay(catalog, service, replayStores),
            ExposedModel.Race("race", "Race", new RaceModelConfig(members, defaultReasoningEffort: defaultEffort)), ledger, concurrencyGate, services, replayStores);
    }

    private static RaceModelMember Member(string modelId, RaceMemberStage stage, Capability? capability = null)
        => new(modelId, stage == RaceMemberStage.Competition ? 0 : 10, stage: stage);

    private static string Request(string input, bool streaming = false)
        => JsonSerializer.Serialize(new { model = "race", input, stream = streaming });

    private static DefaultHttpContext AuthenticatedContext(Fixture fixture, string accountId, string subjectId)
    {
        var context = NewContext("Bearer account-a", configureServices: fixture.ConfigureServices);
        context.Request.Headers["chatgpt-account-id"] = accountId;
        context.Items[typeof(CodexClientToken)] = new CodexClientToken(
            accountId, subjectId, null, DateTimeOffset.UtcNow.AddHours(1));
        context.Items[typeof(GatewayAuthenticationPartition)] = GatewayAuthenticationPartition.ForCodexClientToken(accountId);
        return context;
    }

    private static (DefaultHttpContext Context, DiagnosticResponseTests.MemoryStore Store, DiagnosticSession Session)
        AuthenticatedContextWithDiagnostics(Fixture fixture, string accountId, string subjectId)
    {
        var context = AuthenticatedContext(fixture, accountId, subjectId);
        var store = new DiagnosticResponseTests.MemoryStore();
        var session = new DiagnosticSession(context, store);
        return (context, store, session);
    }

    private static string EncryptedAgentMessageRequest(bool streaming)
        => JsonSerializer.Serialize(new
        {
            model = "race",
            stream = streaming,
            input = new[]
            {
                new
                {
                    type = "agent_message",
                    author = "agent:planner",
                    recipient = "agent:executor",
                    content = new object[]
                    {
                        new { type = "input_text", text = "Message Type: MESSAGE\n" },
                        new { type = "encrypted_content", encrypted_content = "opaque-agent-payload" }
                    }
                }
            }
        });

    private static string Completed(string id)
        => JsonSerializer.Serialize(new
        {
            id,
            @object = "response",
            status = "completed",
            output = new[]
            {
                new
                {
                    type = "message",
                    role = "assistant",
                    content = new[] { new { type = "output_text", text = "Acknowledged." } }
                }
            }
        });

    [Theory]
    [InlineData("{\"chatgptAccountId\":\"account\"}", "provider", "subject-a", true, true)]
    [InlineData("{\"chatgptAccountId\":\"other\"}", "provider", "subject-a", true, false)]
    [InlineData("{}", "provider", "subject-a", true, false)]
    [InlineData("{\"chatgptAccountId\":null}", "provider", "subject-a", true, false)]
    [InlineData("{\"chatgptAccountId\":123}", "provider", "subject-a", true, false)]
    [InlineData("{\"chatgptAccountId\":\"\"}", "provider", "subject-a", true, false)]
    [InlineData("{", "provider", "subject-a", true, false)]
    [InlineData("[]", "provider", "subject-a", true, false)]
    [InlineData("null", "provider", "subject-a", true, false)]
    [InlineData("{\"chatgptAccountId\":\"account\"}", "provider", "subject-b", true, false)]
    [InlineData("{\"chatgptAccountId\":\"account\"}", "provider", "subject-a", false, false)]
    [InlineData("{}", "account", "subject-a", true, true)]
    [InlineData("{\"chatgptAccountId\":\"other\"}", "account", "subject-a", true, false)]
    public async Task Exact_account_resolution_matches_upstream_identity_and_returns_repository_key(
        string metadata, string localAccountId, string subject, bool enabled, bool expected)
    {
        var account = Account(localAccountId, "provider", subject) with
        {
            MetadataJson = metadata,
            Enabled = enabled,
        };
        var resolver = new CodexAccountResolver(new FixedCodexAccounts([account]));
        var provider = new Provider("provider", "Codex", string.Empty, ProviderKind.CodexOAuth);
        var token = new CodexClientToken("account", "subject-a", null, DateTimeOffset.UtcNow.AddHours(1));

        Assert.Equal(expected ? localAccountId : null, await resolver.ResolveExactAsync(provider, token));
    }

    private static OAuthAccount Account(string id, string providerId, string subjectId)
        => new(id, providerId, OAuthProviderKind.Codex, id, null, subjectId, true,
            OAuthAccountState.Ready, DateTimeOffset.UtcNow.AddHours(1), null, null, null, null, null, "{}");

    private static DefaultHttpContext NewContext(string authorization, Stream? responseBody = null, Action<IServiceCollection>? configureServices = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOptions<JsonOptions>();
        configureServices?.Invoke(services);
        var context = new DefaultHttpContext
        {
            RequestServices = services.BuildServiceProvider(),
            Response = { Body = responseBody ?? new MemoryStream() }
        };
        context.Request.Headers.Authorization = authorization;
        context.Items[typeof(GatewayAuthenticationPartition)] = GatewayAuthenticationPartition.ForLocalApiKey(authorization);
        context.TraceIdentifier = Guid.NewGuid().ToString("N");
        return context;
    }

    private static string ReadBody(HttpContext context)
    {
        var stream = (MemoryStream)context.Response.Body;
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static string ModelId(UpstreamRequest request)
        => JsonDocument.Parse(request.RawJson).RootElement.GetProperty("model").GetString()!;

    private static UpstreamResponse Success(string content)
        => new(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new { choices = new[] { new { message = new { content } } } }), Encoding.UTF8, "application/json")
        });

    private static UpstreamResponse ToolCallSuccess(string chatToolName)
        => new(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new
            {
                choices = new[]
                {
                    new
                    {
                        message = new
                        {
                            content = (string?)null,
                            tool_calls = new[]
                            {
                                new { id = "call_1", type = "function", function = new { name = chatToolName, arguments = "{}" } }
                            }
                        }
                    }
                }
            }), Encoding.UTF8, "application/json")
        });

    private static UpstreamResponse Failure()
        => new(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("{\"error\":{\"message\":\"unavailable\"}}", Encoding.UTF8, "application/json") });

    private static UpstreamResponse StreamingResponse(string prefix, string suffix, TaskCompletionSource firstRead, TaskCompletionSource releaseTail)
        => new(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new GatedStream(Encoding.UTF8.GetBytes(prefix), Encoding.UTF8.GetBytes(suffix), firstRead, releaseTail))
        });

    private static UpstreamResponse StreamingFailureAfterOutput()
        => new(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new FailingAfterPrefixStream(Encoding.UTF8.GetBytes(
                "data: {\"choices\":[{\"delta\":{\"content\":\"partial\"}}]}\n\n")))
        });

    private static string ReadCreatedResponseId(string stream)
    {
        var createdEvent = stream.Split("\n\n", StringSplitOptions.RemoveEmptyEntries)
            .Single(frame => frame.StartsWith("event: response.created\n", StringComparison.Ordinal));
        var data = createdEvent.Split('\n').Single(line => line.StartsWith("data: ", StringComparison.Ordinal))[6..];
        using var document = JsonDocument.Parse(data);
        return document.RootElement.GetProperty("response").GetProperty("id").GetString()!;
    }

    private sealed record Fixture(
        RaceResponsesRelay Relay,
        ExposedModel Pool,
        InMemoryUsageLedger Ledger,
        TestConcurrencyGate ConcurrencyGate,
        Action<IServiceCollection>? ConfigureServices = null,
        ResponsesReplayStores? ReplayStores = null);

    private sealed class FixedCodexAccounts(IEnumerable<OAuthAccount> accounts) : IOAuthCredentialRepository
    {
        private readonly IReadOnlyDictionary<string, OAuthAccount> _accounts =
            accounts.ToDictionary(static account => account.Id, StringComparer.Ordinal);

        public Task<OAuthAccount?> FindAccountAsync(string accountId, CancellationToken cancellationToken = default)
            => Task.FromResult(_accounts.GetValueOrDefault(accountId));
        public Task<OAuthCredential?> GetCredentialAsync(string accountId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task SaveAsync(OAuthAccount account, OAuthCredential credential, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task UpdateCredentialAsync(OAuthCredential credential, long expectedRevision, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task UpdateAccountStateAsync(string accountId, OAuthAccountState state, string? errorCode = null, DateTimeOffset? cooldownUntilUtc = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeleteAsync(string accountId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class RecordingCodexExecutor(params string[] responses) : ICodexResponsesExecutor
    {
        private readonly Queue<string> _responses = new(responses);
        public List<string> Requests { get; } = [];
        public Provider? Provider { get; private set; }
        public string? AccountId { get; private set; }
        public string? SessionId { get; private set; }
        public IReadOnlyDictionary<string, string>? ForwardedHeaders { get; private set; }

        public Task<UpstreamResponse> ExecuteAsync(
            Provider provider,
            string accountId,
            string rawJson,
            bool streaming,
            bool useFastMode,
            bool allowTransportRetry,
            CodexExecutionCapture? executionCapture,
            string? sessionId,
            IReadOnlyDictionary<string, string>? forwardedHeaders,
            CancellationToken cancellationToken)
        {
            SessionId = sessionId;
            ForwardedHeaders = forwardedHeaders;
            return ExecuteAsync(provider, accountId, rawJson, streaming, cancellationToken);
        }

        public Task<UpstreamResponse> ExecuteAsync(
            Provider provider,
            string accountId,
            string rawJson,
            bool streaming,
            CancellationToken cancellationToken = default)
        {
            Provider = provider;
            AccountId = accountId;
            Requests.Add(rawJson);
            var response = _responses.Dequeue();
            if (streaming)
            {
                response = "event: response.completed\ndata: " +
                    JsonSerializer.Serialize(new { type = "response.completed", response = JsonDocument.Parse(response).RootElement.Clone() }) +
                    "\n\n";
            }
            return Task.FromResult(new UpstreamResponse(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(response, Encoding.UTF8,
                    streaming ? "text/event-stream" : "application/json")
            }));
        }
    }

    private sealed class RecordingUpstreamClient(Func<UpstreamRequest, CancellationToken, Task<UpstreamResponse>> handler) : IUpstreamClient
    {
        private readonly ConcurrentQueue<UpstreamRequest> _requests = new();
        public IReadOnlyList<UpstreamRequest> Requests => _requests.ToArray();
        public async Task<UpstreamResponse> SendAsync(UpstreamRequest request, CancellationToken cancellationToken = default)
        {
            _requests.Enqueue(request);
            return await handler(request, cancellationToken);
        }
    }

    private sealed class TestCredentialResolver : IProviderCredentialResolver
    {
        public string GetProviderApiKey(string providerId) => "test-key-" + providerId;
    }

    private sealed class TestAuditSink : IAuditSink
    {
        public void Record(AuditEvent auditEvent) { }
    }

    private sealed class TrackingRequestLifetimeFeature : IHttpRequestLifetimeFeature
    {
        public CancellationToken RequestAborted { get; set; }
        public bool WasAborted { get; private set; }
        public void Abort() => WasAborted = true;
    }

    private sealed class FailingAfterPrefixStream(byte[] prefix) : Stream
    {
        private bool _sent;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_sent) return ValueTask.FromException<int>(new IOException("simulated stream failure after first output"));
            _sent = true;
            var count = Math.Min(prefix.Length, buffer.Length);
            prefix.AsMemory(0, count).CopyTo(buffer);
            return ValueTask.FromResult(count);
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    private sealed class SignalingWriteStream : MemoryStream
    {
        public TaskCompletionSource FirstOutput { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string Text => Encoding.UTF8.GetString(ToArray());
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var result = base.WriteAsync(buffer, cancellationToken);
            if (Encoding.UTF8.GetString(buffer.Span).Contains("response.output_text.delta", StringComparison.Ordinal)) FirstOutput.TrySetResult();
            return result;
        }
    }

    private sealed class GatedStream(byte[] prefix, byte[] suffix, TaskCompletionSource firstRead, TaskCompletionSource releaseTail) : Stream
    {
        private int _part;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_part == 0)
            {
                _part++;
                firstRead.TrySetResult();
                return ValueTask.FromResult(Copy(prefix, buffer));
            }
            if (_part == 1)
            {
                _part++;
                return AwaitTailAsync(buffer, cancellationToken);
            }
            return ValueTask.FromResult(0);
        }
        private async ValueTask<int> AwaitTailAsync(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            await releaseTail.Task.WaitAsync(cancellationToken);
            return Copy(suffix, buffer);
        }
        private static int Copy(byte[] source, Memory<byte> destination)
        {
            var count = Math.Min(source.Length, destination.Length);
            source.AsMemory(0, count).CopyTo(destination);
            return count;
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }
}
