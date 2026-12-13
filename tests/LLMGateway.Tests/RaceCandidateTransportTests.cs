using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LLMGateway.Core;
using LLMGateway.Core.Usage;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Providers;
using LLMGateway.Providers.Antigravity;
using LLMGateway.Providers.Codex;
using LLMGateway.Server;
using LLMGateway.Server.Mcp;
using LLMGateway.Server.OAuth;
using LLMGateway.Server.Testing;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace LLMGateway.Tests;

public sealed class RaceCandidateTransportTests
{
    [Theory]
    [InlineData(true, UpstreamProtocol.Responses, "false", false)]
    [InlineData(true, UpstreamProtocol.Responses, "true", true)]
    [InlineData(false, UpstreamProtocol.Responses, "false", false)]
    [InlineData(true, UpstreamProtocol.Responses, "null", null)]
    [InlineData(true, UpstreamProtocol.Responses, "\"false\"", null)]
    [InlineData(true, UpstreamProtocol.ChatCompletions, "false", null)]
    public async Task Responses_pool_preserves_only_the_native_winners_explicit_turn_boundary(
        bool streaming, UpstreamProtocol protocol, string upstreamEndTurn, bool? expectedEndTurn)
    {
        var provider = new Provider("aliyun", "Aliyun", "https://token-plan.maas.qianwenaiapi.com/compatible-mode/v1", protocol: protocol);
        var model = new ProviderModel("member", provider.Id, "deepseek-v4.1-flash-1017", protocolOverride: protocol);
        var harness = new RaceHarness([(provider, model, RaceMemberStage.Competition, 0)], 30);
        var nativeResponse = JsonNode.Parse("""
            {"id":"resp-native","status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"progress"}]}],"usage":{"input_tokens":2,"output_tokens":3,"total_tokens":5}}
            """)!.AsObject();
        nativeResponse["end_turn"] = JsonNode.Parse(upstreamEndTurn);
        harness.Upstream.Respond = (_, _) => Task.FromResult(protocol == UpstreamProtocol.ChatCompletions
            ? Response(new MemoryStream(Concat(
                Sse($$"""{"choices":[{"delta":{"content":"progress"},"finish_reason":"stop"}],"end_turn":{{upstreamEndTurn}}}"""),
                Sse("[DONE]"))), "text/event-stream")
            : Response(new MemoryStream(Concat(
                ResponsesEvent("response.output_text.delta", new JsonObject { ["delta"] = "progress" }),
                ResponsesEvent("response.completed", new JsonObject { ["response"] = nativeResponse }))), "text/event-stream"));
        using var services = new ServiceCollection().AddLogging().AddOptions().BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Items[typeof(GatewayAuthenticationPartition)] = GatewayAuthenticationPartition.ForLocalApiKey("race-test-key");
        using var body = new MemoryStream();
        context.Response.Body = body;
        var request = JsonSerializer.Serialize(new { model = "race", stream = streaming, input = "continue" });

        await harness.Relay.ForwardAsync(context, harness.Race, request);

        var result = await ReadBodyAsync(context);
        Assert.True(context.Response.StatusCode == StatusCodes.Status200OK, result);
        using var document = JsonDocument.Parse(streaming ? result.Split('\n')
            .Single(line => line.StartsWith("data:", StringComparison.Ordinal) && line.Contains("\"type\":\"response.completed\"", StringComparison.Ordinal))[5..] : result);
        var terminal = streaming ? document.RootElement.GetProperty("response") : document.RootElement;
        if (expectedEndTurn is { } expected)
            Assert.Equal(expected, terminal.GetProperty("end_turn").GetBoolean());
        else
            Assert.False(terminal.TryGetProperty("end_turn", out _));
        Assert.Contains("progress", terminal.GetProperty("output").GetRawText(), StringComparison.Ordinal);
        Assert.Equal(LogicalRequestStatus.Succeeded, Assert.Single(await harness.Ledger.GetRecentAsync()).FinalStatus);
        Assert.Single(harness.Upstream.Requests);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("tool_calls")]
    public async Task Responses_pool_does_not_report_missing_chat_terminal_or_tool_as_completed(string? finishReason)
    {
        var provider = new Provider("bailian", "Bailian", "https://maas.qianwenaiapi.com/compatible-mode/v1");
        var model = new ProviderModel("member", provider.Id, "qwen3.8-flash");
        var harness = new RaceHarness([(provider, model, RaceMemberStage.Competition, 0)], 30);
        harness.Upstream.Respond = (_, _) => Task.FromResult(Response(new MemoryStream(Concat(
            Sse(ChatChunk("""{"content":"progress"}""")),
            Sse(ChatChunk("{}", finishReason, usage: true)),
            Sse("[DONE]"))), "text/event-stream"));
        var context = new DefaultHttpContext();
        context.Items[typeof(GatewayAuthenticationPartition)] = GatewayAuthenticationPartition.ForLocalApiKey("race-test-key");
        using var body = new MemoryStream();
        context.Response.Body = body;

        await harness.Relay.ForwardAsync(context, harness.Race, """{"model":"race","stream":true,"input":"continue"}""");

        var result = await ReadBodyAsync(context);
        Assert.Contains("response.output_text.delta", result, StringComparison.Ordinal);
        Assert.Contains("response.failed", result, StringComparison.Ordinal);
        Assert.DoesNotContain("response.completed", result, StringComparison.Ordinal);
        var record = Assert.Single(await harness.Ledger.GetRecentAsync());
        Assert.Equal(LogicalRequestStatus.Failed, record.FinalStatus);
        Assert.Equal(502, record.FinalStatusCode);
        var attempt = Assert.Single(record.Attempts);
        Assert.True(attempt.IsWinner);
        Assert.Equal(5, attempt.Tokens.TotalTokens);
        Assert.Single(harness.Upstream.Requests);
    }

    [Fact]
    public async Task Responses_candidate_keeps_codex_cache_key_and_reports_cached_tokens_after_round_trip()
    {
        var fixture = new Fixture(UpstreamProtocol.Responses);
        fixture.Upstream.Respond = _ => Response(new MemoryStream(Encoding.UTF8.GetBytes(
            """{"id":"resp-cache","status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"ok"}]}],"usage":{"input_tokens":1000,"output_tokens":10,"total_tokens":1010,"input_tokens_details":{"cached_tokens":900}}}""")), "application/json");
        var source = """{"model":"race","prompt_cache_key":"cli-thread","prompt_cache_retention":"24h","input":"hello"}""";
        var chat = LLMGateway.Providers.Protocols.OpenAiProtocolAdapter.ResponsesRequestToChatCompletions(source, "pool-public-id");
        await using var response = await fixture.Transport.OpenAsync(fixture.Model, "pool-public-id", chat,
            new HeaderDictionary { ["session-id"] = "cli-session" }, "cache-round-trip", CancellationToken.None);
        await response.Response.Content.ReadAsStringAsync();
        using var sent = JsonDocument.Parse(Assert.Single(fixture.Upstream.Requests).RawJson);
        Assert.Equal("cli-thread", sent.RootElement.GetProperty("prompt_cache_key").GetString());
        Assert.Equal("24h", sent.RootElement.GetProperty("prompt_cache_retention").GetString());
        Assert.Equal(900, Assert.Single(response.Usage!.Attempts).Tokens.CachedReadTokens);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Codex_race_winner_records_usage_without_forcing_it_on_chat_clients(bool? include)
    {
        var provider = new Provider("codex", "Codex", string.Empty, ProviderKind.CodexOAuth);
        var model = new ProviderModel("member", provider.Id, "private-upstream", CapabilityProfile.FromSupported(Capability.TextGeneration));
        var adapter = new CodexChatCompletionsAdapter(new CapturingCodexExecutor(), new CodexAccountResolver(new CodexRaceAccounts()));
        var harness = new RaceHarness([(provider, model, RaceMemberStage.Competition, 0)], 30, codexAdapter: adapter);
        var request = JsonNode.Parse(ChatRequest(streaming: true))!.AsObject();
        request["model"] = harness.Race.PublicModelId;
        if (include is { } enabled) request["stream_options"] = new JsonObject { ["include_usage"] = enabled };
        var context = NewContext();

        await harness.Service.ForwardAsync(context, harness.Race, request.ToJsonString(), new CapabilityRequirements());

        var body = await ReadBodyAsync(context);
        Assert.Equal(200, context.Response.StatusCode);
        Assert.Contains("\"model\":\"race\"", body);
        Assert.DoesNotContain("private-upstream", body);
        Assert.Equal(include is true ? 1 : 0, body.Split("\"choices\":[]").Length - 1);
        Assert.Equal(include is true, body.Contains("\"total_tokens\":5", StringComparison.Ordinal));
        var attempt = Assert.Single(Assert.Single(await harness.Ledger.GetRecentAsync()).Attempts);
        Assert.True(attempt.IsWinner);
        Assert.Equal(5, attempt.Tokens.TotalTokens);
    }

    [Fact]
    public async Task Codex_race_candidate_receives_session_and_turn_state_after_both_synthetic_hops()
    {
        var provider = new Provider("codex", "Codex", string.Empty, ProviderKind.CodexOAuth);
        var model = new ProviderModel("member", provider.Id, "gpt-test",
            CapabilityProfile.FromSupported(Capability.TextGeneration, Capability.ToolCalling));
        var executor = new CapturingCodexExecutor();
        var adapter = new CodexChatCompletionsAdapter(executor, new CodexAccountResolver(new CodexRaceAccounts()));
        var harness = new RaceHarness([(provider, model, RaceMemberStage.Competition, 0)], 30, codexAdapter: adapter);
        using var services = new ServiceCollection().AddLogging().AddOptions().BuildServiceProvider();
        using var body = new MemoryStream();
        var context = new DefaultHttpContext { RequestServices = services, Response = { Body = body } };
        context.Items[typeof(GatewayAuthenticationPartition)] = GatewayAuthenticationPartition.ForLocalApiKey("race-test-key");
        context.Request.Headers["x-codex-turn-state"] = "opaque-turn";
        context.Request.Headers["thread-id"] = "downstream-thread";
        context.Request.Headers["x-client-request-id"] = "client-request";
        context.Request.Headers["x-codex-turn-metadata"] = """{"turn": 1}""";
        context.Request.Headers["x-codex-window-id"] = "window";
        context.Request.Headers["x-codex-parent-thread-id"] = "parent";
        context.Request.Headers["x-codex-beta-features"] = "fast";
        context.Request.Headers.Cookie = "must-not-forward";
        context.Request.Headers.Authorization = "Bearer must-not-forward";

        await harness.Relay.ForwardAsync(context, harness.Race,
            """{"model":"race","input":"hello","client_metadata":{"session_id":"session-from-original-json"}}""");

        var result = await ReadBodyAsync(context);
        var usage = (await harness.Ledger.GetRecentAsync()).SingleOrDefault();
        var attempts = string.Join(",", usage?.Attempts.Select(a => $"{a.StatusCode}:{a.FailureReason}") ?? []);
        Assert.True(context.Response.StatusCode == StatusCodes.Status200OK,
            $"{result}; session={executor.SessionId}; attempts={attempts}");
        Assert.Equal("session-from-original-json", executor.SessionId);
        var headers = Assert.IsAssignableFrom<IReadOnlyDictionary<string, string>>(executor.Headers);
        Assert.Equal(7, headers.Count);
        Assert.Equal("opaque-turn", headers["x-codex-turn-state"]);
        Assert.Equal("downstream-thread", headers["thread-id"]);
        Assert.Equal("client-request", headers["x-client-request-id"]);
        Assert.Equal("""{"turn": 1}""", headers["x-codex-turn-metadata"]);
        Assert.Equal("window", headers["x-codex-window-id"]);
        Assert.Equal("parent", headers["x-codex-parent-thread-id"]);
        Assert.Equal("fast", headers["x-codex-beta-features"]);
        Assert.Empty(harness.Upstream.Requests);
    }

    [Theory]
    [InlineData(UpstreamProtocol.ChatCompletions, "/v1/chat/completions")]
    [InlineData(UpstreamProtocol.Responses, "/v1/responses")]
    public async Task Candidate_uses_direct_protocol_and_captures_usage_without_writing_ledger(
        UpstreamProtocol protocol,
        string expectedPath)
    {
        var fixture = new Fixture(protocol);
        await using var response = await fixture.Transport.OpenAsync(
            fixture.Model,
            "pool-public-id",
            ChatRequest(),
            new HeaderDictionary { ["Authorization"] = "Bearer must-not-forward", ["x-codex-turn-state"] = "private-turn" },
            "candidate-request",
            CancellationToken.None);

        var body = await response.Response.Content.ReadAsStringAsync();
        var request = Assert.Single(fixture.Upstream.Requests);
        Assert.EndsWith(expectedPath, request.Endpoint.AbsolutePath, StringComparison.Ordinal);
        Assert.DoesNotContain("must-not-forward", string.Join(";", request.Headers?.Values ?? []), StringComparison.Ordinal);
        Assert.False(request.Headers?.ContainsKey("x-codex-turn-state") ?? false);
        Assert.Equal("provider-model-upstream", System.Text.Json.JsonDocument.Parse(request.RawJson).RootElement.GetProperty("model").GetString());
        Assert.Equal("pool-public-id", System.Text.Json.JsonDocument.Parse(body).RootElement.GetProperty("model").GetString());
        Assert.NotNull(response.Usage);
        Assert.Equal("pool-public-id", response.Usage!.PublicModelId);
        Assert.Equal(5, response.Usage.Attempts.Single().Tokens.TotalTokens);
        Assert.Empty(await fixture.Ledger.GetRecentAsync());
    }

    [Fact]
    public async Task Candidate_upstream_model_override_changes_target_without_changing_provider_model_identity()
    {
        var fixture = new Fixture(UpstreamProtocol.ChatCompletions);
        await using var response = await fixture.Transport.OpenAsync(
            fixture.Model,
            "pool-public-id",
            ChatRequest(),
            new HeaderDictionary(),
            "candidate-override-request",
            CancellationToken.None,
            upstreamModelId: "member-upstream-override");

        var request = Assert.Single(fixture.Upstream.Requests);
        Assert.Equal(
            "member-upstream-override",
            JsonDocument.Parse(request.RawJson).RootElement.GetProperty("model").GetString());
        Assert.NotNull(response.Usage);
        var attempt = Assert.Single(response.Usage!.Attempts);
        Assert.Equal(fixture.Model.Id, attempt.ProviderModelId);
        Assert.Equal("member-upstream-override", attempt.UpstreamModelId);
        Assert.Empty(await fixture.Ledger.GetRecentAsync());
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task Race_chat_candidate_switches_credentials_only_after_401_and_records_attempt_winner(
        HttpStatusCode firstStatus)
    {
        var temporaryRoot = Path.Combine(Path.GetTempPath(), "LLMGateway.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temporaryRoot);
        try
        {
            var directories = new LocalAppDataDirectoryProvider("GatewayData", temporaryRoot);
            await using var app = GatewayHost.CreateHost("http://127.0.0.1:0", directories);
            await app.StartAsync();

            var repository = app.Services.GetRequiredService<SqliteGatewayConfigurationRepository>();
            var protector = app.Services.GetRequiredService<IReversibleSecretProtector>();
            var runtime = app.Services.GetRequiredService<GatewayRuntimeConfiguration>();
            const string providerId = "provider-multi-key-race";
            const string baseUrl = "https://provider.example/v1";
            await repository.UpsertProviderAsync(new StoredProvider(
                providerId, "Provider", baseUrl, protector.Protect("primary-test-secret"), true, 0,
                Protocol: UpstreamProtocol.ChatCompletions));

            var initial = await repository.LoadAsync();
            var primary = Assert.Single(initial.ProviderCredentials!);
            const string backupCredentialId = "credential-race-backup";
            var backup = new StoredProviderCredential(
                backupCredentialId, providerId, "Backup", protector.Protect("backup-test-secret"),
                baseUrl, UpstreamProtocol.ChatCompletions, Enabled: true, SortOrder: 10);
            await repository.SaveProviderCredentialsAsync(
                providerId, Assert.Single(initial.Providers).CredentialRevision,
                ProviderCredentialStrategy.PrimaryBackup,
                [primary with { Enabled = true }, backup], primary.Id, legacyKeyIsUnconfigured: false);
            await runtime.ReloadAsync();

            var provider = new Provider(providerId, "Provider", baseUrl, protocol: UpstreamProtocol.ChatCompletions);
            var model = new ProviderModel(
                "provider-model", providerId, "provider-model-upstream", protocolOverride: UpstreamProtocol.ChatCompletions);
            var statuses = firstStatus == HttpStatusCode.Unauthorized
                ? new[] { HttpStatusCode.Unauthorized, HttpStatusCode.OK }
                : new[] { HttpStatusCode.TooManyRequests };
            var handler = new SequencedAuthorizationHandler(statuses);
            using var httpClient = new HttpClient(handler);
            var upstream = new OpenAiCompatibleUpstreamClient(httpClient);
            var harness = new RaceHarness(
                [(provider, model, RaceMemberStage.Competition, 0)],
                2,
                runtimeConfiguration: runtime,
                providerCredentialSelector: new ProviderCredentialSelector(runtime),
                upstreamClient: upstream);
            using var services = new ServiceCollection().AddLogging().AddOptions().BuildServiceProvider();
            var context = new DefaultHttpContext { RequestServices = services };
            context.Items[typeof(GatewayAuthenticationPartition)] = GatewayAuthenticationPartition.ForLocalApiKey("race-test-key");
            using var responseBody = new MemoryStream();
            context.Response.Body = responseBody;

            await harness.Service.ForwardAsync(
                context,
                harness.Race,
                JsonSerializer.Serialize(new
                {
                    model = "race",
                    messages = new[] { new { role = "user", content = "hello" } },
                    stream = false
                }),
                new CapabilityRequirements());

            var expectedAuthorization = firstStatus == HttpStatusCode.Unauthorized
                ? new[] { "Bearer primary-test-secret", "Bearer backup-test-secret" }
                : new[] { "Bearer primary-test-secret" };
            Assert.Equal(expectedAuthorization, handler.AuthorizationValues);
            Assert.All(handler.RequestPaths, static path => Assert.Equal("/v1/chat/completions", path));

            var record = Assert.Single(await harness.Ledger.GetRecentAsync());
            if (firstStatus == HttpStatusCode.Unauthorized)
            {
                Assert.True(context.Response.StatusCode == StatusCodes.Status200OK,
                    $"Race returned {context.Response.StatusCode}: {await ReadBodyAsync(context)}");
                var winner = Assert.Single(record.Attempts, static attempt => attempt.IsWinner);
                Assert.Equal(LogicalRequestStatus.Succeeded, record.FinalStatus);
                Assert.Equal(StatusCodes.Status200OK, winner.StatusCode);
                Assert.Equal(backupCredentialId, winner.ProviderCredentialId);
                Assert.Collection(record.Attempts,
                    attempt =>
                    {
                        Assert.Equal(StatusCodes.Status401Unauthorized, attempt.StatusCode);
                        Assert.Equal(primary.Id, attempt.ProviderCredentialId);
                        Assert.Equal("provider_key_auth_rejected", attempt.FailureReason);
                        Assert.False(attempt.IsWinner);
                    },
                    attempt =>
                    {
                        Assert.Equal(StatusCodes.Status200OK, attempt.StatusCode);
                        Assert.Equal(backupCredentialId, attempt.ProviderCredentialId);
                        Assert.True(attempt.IsWinner);
                    });
            }
            else
            {
                Assert.Equal(LogicalRequestStatus.Failed, record.FinalStatus);
                var attempt = Assert.Single(record.Attempts);
                Assert.Equal(StatusCodes.Status429TooManyRequests, attempt.StatusCode);
                Assert.Equal(primary.Id, attempt.ProviderCredentialId);
                Assert.False(attempt.IsWinner);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(temporaryRoot)) Directory.Delete(temporaryRoot, recursive: true);
        }
    }

    [Fact]
    public async Task Non_antigravity_candidate_keeps_the_original_codex_template()
    {
        var fixture = new Fixture(UpstreamProtocol.ChatCompletions);
        const string template = "FULL TEMPLATE\nLINE TWO";
        var encodedTemplate = template.Replace("\n", "\\n", StringComparison.Ordinal);
        var request = $$"""{"model":"pool-public-id","stream":false,"messages":[{"role":"system","content":"{{encodedTemplate}}"},{"role":"user","content":"hello"}]}""";

        await using var response = await fixture.Transport.OpenAsync(
            fixture.Model,
            "pool-public-id",
            request,
            new HeaderDictionary(),
            "non-antigravity-template-request",
            CancellationToken.None);

        var sent = Assert.Single(fixture.Upstream.Requests);
        using var document = JsonDocument.Parse(sent.RawJson);
        Assert.Equal(template, document.RootElement.GetProperty("messages")[0].GetProperty("content").GetString());
        Assert.DoesNotContain("COMPACT INSTRUCTIONS", sent.RawJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Streaming_candidate_returns_after_first_frame_and_cancels_producer_on_dispose()
    {
        var fixture = new Fixture(UpstreamProtocol.ChatCompletions);
        var stalled = new GatedStream(Encoding.UTF8.GetBytes(
            "data: {\"id\":\"chunk-1\",\"object\":\"chat.completion.chunk\",\"model\":\"provider-model-upstream\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"first\"},\"finish_reason\":null}]}\r\n\r\n"));
        fixture.Upstream.Respond = _ => Response(stalled, "text/event-stream");
        using var clientCancellation = new CancellationTokenSource();

        var open = fixture.Transport.OpenAsync(
            fixture.Model,
            "pool-public-id",
            ChatRequest(streaming: true),
            new HeaderDictionary(),
            "stream-request",
            clientCancellation.Token);
        var completed = await Task.WhenAny(open, Task.Delay(TimeSpan.FromSeconds(3)));
        Assert.Same(open, completed);

        var response = await open;
        var buffer = new byte[2048];
        var responseStream = await response.Response.Content.ReadAsStreamAsync();
        var read = await responseStream.ReadAsync(buffer);
        Assert.Contains("pool-public-id", Encoding.UTF8.GetString(buffer, 0, read), StringComparison.Ordinal);
        await response.DisposeAsync();
        Assert.True(stalled.CancellationObserved);
        Assert.Empty(await fixture.Ledger.GetRecentAsync());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Large_first_output_opens_reader_before_pipe_backpressure(bool streaming)
    {
        var fixture = new Fixture(UpstreamProtocol.ChatCompletions);
        var text = new string('x', 100_000);
        if (streaming)
        {
            var frames = Concat(
                Sse(ChatChunk(new JsonObject { ["content"] = text }.ToJsonString())),
                Concat(
                    Sse(ChatChunk("{}", finishReason: "stop", usage: true)),
                    Encoding.UTF8.GetBytes("data: [DONE]\r\n\r\n")));
            fixture.Upstream.Respond = _ => Response(new MemoryStream(frames), "text/event-stream");
        }
        else
        {
            var completion = new JsonObject
            {
                ["id"] = "large-completion",
                ["object"] = "chat.completion",
                ["model"] = "provider-model-upstream",
                ["choices"] = new JsonArray(new JsonObject
                {
                    ["index"] = 0,
                    ["message"] = new JsonObject { ["role"] = "assistant", ["content"] = text },
                    ["finish_reason"] = "stop"
                })
            };
            fixture.Upstream.Respond = _ => Response(
                new MemoryStream(Encoding.UTF8.GetBytes(completion.ToJsonString())),
                "application/json");
        }

        using var cancellation = new CancellationTokenSource();
        var open = fixture.Transport.OpenAsync(
            fixture.Model,
            "pool-public-id",
            ChatRequest(streaming),
            new HeaderDictionary(),
            $"large-{streaming}",
            cancellation.Token);
        var openWinner = await Task.WhenAny(open, Task.Delay(TimeSpan.FromSeconds(3)));
        if (!ReferenceEquals(openWinner, open))
        {
            cancellation.Cancel();
            try
            {
                await using var lateResponse = await open;
            }
            catch
            {
            }
            throw new TimeoutException("Opening the candidate response blocked behind Pipe backpressure.");
        }

        await using var response = await open;
        var body = await response.Response.Content.ReadAsStringAsync();
        if (streaming)
        {
            Assert.Contains(text, body, StringComparison.Ordinal);
        }
        else
        {
            using var document = JsonDocument.Parse(body);
            Assert.Equal(
                text,
                document.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString());
        }
    }

    [Fact]
    public async Task Streaming_candidate_propagates_eof_without_terminal_event()
    {
        var fixture = new Fixture(UpstreamProtocol.ChatCompletions);
        var payload = Encoding.UTF8.GetBytes(
            "data: {\"id\":\"chunk-1\",\"object\":\"chat.completion.chunk\",\"model\":\"provider-model-upstream\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"partial\"},\"finish_reason\":null}]}\r\n\r\n");
        fixture.Upstream.Respond = _ => Response(new GatedStream(payload, endAfterFirstRead: true), "text/event-stream");

        var response = await fixture.Transport.OpenAsync(
            fixture.Model,
            "pool-public-id",
            ChatRequest(streaming: true),
            new HeaderDictionary(),
            "truncated-request",
            CancellationToken.None);

        var stream = await response.Response.Content.ReadAsStreamAsync();
        var buffer = new byte[4096];
        var error = await Assert.ThrowsAnyAsync<IOException>(async () =>
        {
            while (await stream.ReadAsync(buffer) != 0) { }
        });
        Assert.Contains("terminal event", error.Message, StringComparison.OrdinalIgnoreCase);
        await Assert.ThrowsAnyAsync<IOException>(() => response.DisposeAsync().AsTask());
        Assert.Empty(await fixture.Ledger.GetRecentAsync());
    }

    [Fact]
    public async Task Streaming_http_429_keeps_status_and_error_body_and_captures_failure()
    {
        var fixture = new Fixture(UpstreamProtocol.ChatCompletions);
        fixture.Upstream.Respond = _ => Response(
            new MemoryStream(Encoding.UTF8.GetBytes("{\"error\":{\"message\":\"rate limited\",\"type\":\"rate_limit_error\"}}")),
            "application/json",
            HttpStatusCode.TooManyRequests);

        await using var response = await fixture.Transport.OpenAsync(
            fixture.Model,
            "pool-public-id",
            ChatRequest(streaming: true),
            new HeaderDictionary(),
            "rate-limit-request",
            CancellationToken.None);

        var body = await response.Response.Content.ReadAsStringAsync();
        Assert.Equal((int)HttpStatusCode.TooManyRequests, response.Response.StatusCode);
        Assert.Contains("rate limited", body, StringComparison.Ordinal);
        Assert.Equal(LogicalRequestStatus.Failed, response.Usage!.FinalStatus);
        Assert.Equal((int)HttpStatusCode.TooManyRequests, response.Usage.FinalStatusCode);
        Assert.Empty(await fixture.Ledger.GetRecentAsync());
    }

    [Fact]
    public async Task Antigravity_candidate_429_does_not_retry_and_preserves_retry_after()
    {
        var calls = 0;
        var fixture = new AntigravityCandidateFixture(_ =>
        {
            calls++;
            return new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent(
                    """{"error":{"status":"RESOURCE_EXHAUSTED","message":"private upstream message","details":[{"@type":"type.googleapis.com/google.rpc.RetryInfo","retryDelay":"2s"}]}}""",
                    Encoding.UTF8,
                    "application/json")
            };
        });

        await using var response = await fixture.Transport.OpenAsync(
            fixture.Model,
            "pool-public-id",
            ChatRequest(),
            new HeaderDictionary(),
            "antigravity-rate-limit-request",
            CancellationToken.None);

        var body = await response.Response.Content.ReadAsStringAsync();
        Assert.Equal((int)HttpStatusCode.TooManyRequests, response.Response.StatusCode);
        Assert.Equal(1, calls);
        Assert.Equal(TimeSpan.FromSeconds(2), response.Response.Message.Headers.RetryAfter?.Delta);
        Assert.Contains("antigravity_rate_limited", body);
        Assert.DoesNotContain("private upstream message", body);
        Assert.Equal(LogicalRequestStatus.Failed, response.Usage!.FinalStatus);
        Assert.Equal((int)HttpStatusCode.TooManyRequests, response.Usage.FinalStatusCode);
    }

    [Fact]
    public async Task Nonstreaming_pool_uses_first_token_for_winner_then_collects_text_and_tool_calls_past_one_second()
    {
        var fastModel = CandidateModel("fast-model", "fast-provider");
        var slowModel = CandidateModel("slow-model", "slow-provider");
        var harness = new RaceHarness(
            [
                (new Provider("fast-provider", "Fast", "https://fast.example/v1", testConcurrency: 1), fastModel, RaceMemberStage.Competition, 0),
                (new Provider("slow-provider", "Slow", "https://slow.example/v1", testConcurrency: 1), slowModel, RaceMemberStage.Competition, 1)
            ],
            competitionTimeoutSeconds: 1);
        var firstFastChunk = ChatChunk("{\"content\":\"Hello \"}");
        var fastStream = new SegmentedStream(
            [
                (Sse(firstFastChunk), TimeSpan.Zero),
                (Sse(ChatChunk("{\"content\":\"world\"}")), TimeSpan.FromMilliseconds(1_250)),
                (Sse(ChatChunk("""{"tool_calls":[{"index":0,"id":"call_1","type":"function","function":{"name":"lookup","arguments":"{\"q\":"}}]}""")), TimeSpan.Zero),
                (Sse(ChatChunk("""{"tool_calls":[{"index":0,"function":{"arguments":"\"value\"}"}}]}""")), TimeSpan.Zero),
                (Concat(Sse(ChatChunk("{}", finishReason: "tool_calls", usage: true)), Encoding.UTF8.GetBytes("data: [DONE]\r\n\r\n")), TimeSpan.Zero)
            ]);
        // Synchronize the fake upstreams instead of racing their timer callbacks on a cold test runner.
        // The contender is already in flight when the winner emits its first chunk.
        var contenderStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var contenderCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Upstream.Respond = async (request, cancellationToken) =>
        {
            if (ModelId(request) == fastModel.ModelId)
            {
                await contenderStarted.Task.WaitAsync(cancellationToken);
                return Response(fastStream, "text/event-stream");
            }

            contenderStarted.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                throw new InvalidOperationException("The waiting contender must be cancelled.");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                contenderCancelled.TrySetResult();
                throw;
            }
        };

        var context = NewContext();
        var stopwatch = Stopwatch.StartNew();
        await harness.Service.ForwardAsync(
            context,
            harness.Race,
            ChatRequestWithTools("race", streaming: false),
            new CapabilityRequirements());
        stopwatch.Stop();

        Assert.True(stopwatch.Elapsed >= TimeSpan.FromSeconds(1), $"Full response returned too early: {stopwatch.Elapsed}.");
        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        Assert.True(contenderCancelled.Task.IsCompletedSuccessfully);
        Assert.All(harness.Upstream.Requests, request => Assert.True(JsonDocument.Parse(request.RawJson).RootElement.GetProperty("stream").GetBoolean()));
        var body = await ReadBodyAsync(context);
        using var response = System.Text.Json.JsonDocument.Parse(body);
        var choice = response.RootElement.GetProperty("choices")[0];
        Assert.Equal("Hello world", choice.GetProperty("message").GetProperty("content").GetString());
        var toolCall = choice.GetProperty("message").GetProperty("tool_calls")[0];
        Assert.Equal("lookup", toolCall.GetProperty("function").GetProperty("name").GetString());
        Assert.Equal("{\"q\":\"value\"}", toolCall.GetProperty("function").GetProperty("arguments").GetString());
        var record = Assert.Single(await harness.Ledger.GetRecentAsync());
        Assert.Equal(LogicalRequestStatus.Succeeded, record.FinalStatus);
        Assert.Equal("fast-model", Assert.Single(record.Attempts, attempt => attempt.IsWinner).ProviderModelId);
        Assert.True(Assert.Single(record.Attempts, attempt => attempt.IsWinner).TimeToFirstMeaningfulOutputMilliseconds < 1_000);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(ReasoningEffort.High)]
    public async Task Nonstreaming_primary_disconnect_after_first_token_uses_fallback_and_one_logical_record(
        ReasoningEffort? poolEffort)
    {
        var profile = CapabilityProfile.FromSupported(Capability.ToolCalling, Capability.Reasoning);
        var primary = new ProviderModel("primary-model", "shared-provider", "primary-upstream",
            profile, reasoningEfforts: [ReasoningEffort.High]);
        var fallback = new ProviderModel("fallback-model", "shared-provider", "fallback-upstream",
            profile, reasoningEfforts: [ReasoningEffort.Low]);
        var firstPoolChunkRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var harness = new RaceHarness(
            [
                (new Provider("shared-provider", "Shared", "https://shared.example/v1", testConcurrency: 1), primary, RaceMemberStage.Competition, 0),
                (new Provider("shared-provider", "Shared", "https://shared.example/v1", testConcurrency: 1), fallback, RaceMemberStage.Fallback, 1)
            ],
            competitionTimeoutSeconds: 1,
            fallbackTimeoutSeconds: 1,
            firstPoolChunkRead: firstPoolChunkRead, defaultEffort: poolEffort);
        var truncated = new SegmentedStream(
            [(Sse(ChatChunk("{\"content\":\"partial\"}")), TimeSpan.Zero)],
            throwAtEnd: true,
            throwGate: firstPoolChunkRead);
        harness.Upstream.Respond = (request, _) => Task.FromResult(ModelId(request) == primary.ModelId
            ? Response(truncated, "text/event-stream")
            : Response(new SegmentedStream(
                [
                    (Sse(ChatChunk("{\"content\":\"fallback answer\"}")), TimeSpan.Zero),
                    (Concat(Sse(ChatChunk("{}", finishReason: "stop", usage: true)), Encoding.UTF8.GetBytes("data: [DONE]\r\n\r\n")), TimeSpan.Zero)
                ]), "text/event-stream"));

        var context = NewContext();
        await harness.Service.ForwardAsync(context, harness.Race, ChatRequestWithTools("race", streaming: false), new CapabilityRequirements());

        Assert.True(firstPoolChunkRead.Task.IsCompletedSuccessfully, "The pool must consume the primary's first output before the synthetic disconnect.");
        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        using var response = System.Text.Json.JsonDocument.Parse(await ReadBodyAsync(context));
        Assert.Equal("fallback answer", response.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString());
        var primaryRequest = Assert.Single(harness.Upstream.Requests, request => ModelId(request) == primary.ModelId);
        Assert.Equal(poolEffort is null ? null : "high", JsonNode.Parse(primaryRequest.RawJson)!["reasoning_effort"]?.GetValue<string>());
        var fallbackRequest = Assert.Single(harness.Upstream.Requests, request => ModelId(request) == fallback.ModelId);
        Assert.False(JsonNode.Parse(fallbackRequest.RawJson)!.AsObject().ContainsKey("reasoning_effort"));
        var record = Assert.Single(await harness.Ledger.GetRecentAsync());
        Assert.Equal(LogicalRequestStatus.Succeeded, record.FinalStatus);
        Assert.Contains(record.Attempts, attempt => attempt.ProviderModelId == "primary-model" && attempt.FailureReason == "incomplete_response");
        Assert.Contains(record.Attempts, attempt => attempt.ProviderModelId == "fallback-model" && attempt.IsWinner);
    }

    [Fact]
    public async Task Responses_protocol_pool_member_converts_text_and_tool_calls_for_chat_client()
    {
        var model = CandidateModel("responses-model", "responses-provider");
        var harness = new RaceHarness(
            [(
                new Provider("responses-provider", "Responses", "https://responses.example/v1", protocol: UpstreamProtocol.Responses),
                model,
                RaceMemberStage.Competition,
                0
            )],
            competitionTimeoutSeconds: 1);
        harness.Upstream.Respond = (_, _) => Task.FromResult(Response(new SegmentedStream(
            [
                (ResponsesEvent("response.output_text.delta", new JsonObject { ["delta"] = "hello" }), TimeSpan.Zero),
                (ResponsesEvent("response.output_item.added", new JsonObject
                {
                    ["output_index"] = 1,
                    ["item"] = new JsonObject
                    {
                        ["id"] = "item-1",
                        ["type"] = "function_call",
                        ["call_id"] = "call-1",
                        ["name"] = "lookup",
                        ["arguments"] = ""
                    }
                }), TimeSpan.Zero),
                (ResponsesEvent("response.function_call_arguments.delta", new JsonObject
                {
                    ["item_id"] = "item-1",
                    ["output_index"] = 1,
                    ["delta"] = "{\"q\":\"ok\"}"
                }), TimeSpan.Zero),
                (ResponsesEvent("response.completed", new JsonObject
                {
                    ["response"] = new JsonObject
                    {
                        ["id"] = "resp-1",
                        ["status"] = "completed",
                        ["output"] = new JsonArray
                        {
                            new JsonObject
                            {
                                ["type"] = "message",
                                ["role"] = "assistant",
                                ["content"] = new JsonArray(new JsonObject { ["type"] = "output_text", ["text"] = "hello" })
                            },
                            new JsonObject
                            {
                                ["type"] = "function_call",
                                ["id"] = "item-1",
                                ["call_id"] = "call-1",
                                ["name"] = "lookup",
                                ["arguments"] = "{\"q\":\"ok\"}"
                            }
                        },
                        ["usage"] = new JsonObject { ["input_tokens"] = 2, ["output_tokens"] = 3, ["total_tokens"] = 5 }
                    }
                }), TimeSpan.Zero)
            ]), "text/event-stream"));

        var context = NewContext();
        await harness.Service.ForwardAsync(context, harness.Race, ChatRequestWithTools("race", streaming: false), new CapabilityRequirements());

        var upstreamRequest = Assert.Single(harness.Upstream.Requests);
        Assert.EndsWith("/v1/responses", upstreamRequest.Endpoint.AbsolutePath, StringComparison.Ordinal);
        using var requestBody = System.Text.Json.JsonDocument.Parse(upstreamRequest.RawJson);
        Assert.True(requestBody.RootElement.TryGetProperty("input", out _));
        Assert.False(requestBody.RootElement.TryGetProperty("messages", out _));
        using var response = System.Text.Json.JsonDocument.Parse(await ReadBodyAsync(context));
        var message = response.RootElement.GetProperty("choices")[0].GetProperty("message");
        Assert.Equal("hello", message.GetProperty("content").GetString());
        Assert.Equal("lookup", message.GetProperty("tool_calls")[0].GetProperty("function").GetProperty("name").GetString());
        Assert.Equal("{\"q\":\"ok\"}", message.GetProperty("tool_calls")[0].GetProperty("function").GetProperty("arguments").GetString());
        Assert.Equal(LogicalRequestStatus.Succeeded, Assert.Single(await harness.Ledger.GetRecentAsync()).FinalStatus);
    }

    [Theory]
    [InlineData(null, null, null)]
    [InlineData(ReasoningEffort.High, null, "high")]
    [InlineData(ReasoningEffort.High, "none", "none")]
    [InlineData(ReasoningEffort.High, "low", "low")]
    public async Task Chat_pool_only_supplies_missing_effort(
        ReasoningEffort? configured, string? requested, string? expected)
    {
        var provider = new Provider("chat", "Chat", "https://chat.example/v1");
        var model = new ProviderModel("model", provider.Id, "upstream", new[] { Capability.TextGeneration, Capability.Reasoning });
        var harness = new RaceHarness([(provider, model, RaceMemberStage.Competition, 0)], 30, defaultEffort: configured);
        harness.Upstream.Respond = (_, _) => Task.FromResult(ReasoningSuccess());
        var request = JsonNode.Parse(ChatRequest())!.AsObject();
        if (requested is not null) request["reasoning_effort"] = requested;

        var context = NewContext();
        await harness.Service.ForwardAsync(context, harness.Race, request.ToJsonString(), new CapabilityRequirements());

        Assert.Equal(200, context.Response.StatusCode);
        var sent = JsonNode.Parse(Assert.Single(harness.Upstream.Requests).RawJson)!.AsObject();
        Assert.Equal(expected is not null, sent.ContainsKey("reasoning_effort"));
        Assert.Equal(expected, sent["reasoning_effort"]?.GetValue<string>());
    }

    [Theory]
    [InlineData(null, "high")]
    [InlineData("none", "none")]
    [InlineData("low", "low")]
    public async Task Responses_pool_honors_explicit_nested_effort_before_pool_default(string? requested, string expected)
    {
        var provider = new Provider("chat", "Chat", "https://chat.example/v1");
        var model = new ProviderModel("model", provider.Id, "upstream", new[] { Capability.TextGeneration, Capability.Reasoning });
        var harness = new RaceHarness([(provider, model, RaceMemberStage.Competition, 0)], 30, defaultEffort: ReasoningEffort.High);
        harness.Upstream.Respond = (_, _) => Task.FromResult(ReasoningSuccess());
        var request = new JsonObject { ["model"] = "race", ["input"] = "hello", ["stream"] = false };
        if (requested is not null) request["reasoning"] = new JsonObject { ["effort"] = requested };

        var context = NewContext();
        context.Items[typeof(GatewayAuthenticationPartition)] = GatewayAuthenticationPartition.ForLocalApiKey("race-test-key");
        await harness.Relay.ForwardAsync(context, harness.Race, request.ToJsonString());

        Assert.Equal(200, context.Response.StatusCode);
        var sent = JsonNode.Parse(Assert.Single(harness.Upstream.Requests).RawJson)!;
        Assert.Equal(expected, sent["reasoning_effort"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(null, null, "high")]
    [InlineData(ReasoningEffort.Low, null, "low")]
    [InlineData(ReasoningEffort.Low, "none", "none")]
    public async Task Reusable_pool_orders_client_then_feature_then_pool(
        ReasoningEffort? featureEffort, string? requested, string expected)
    {
        var provider = new Provider("chat", "Chat", "https://chat.example/v1");
        var model = new ProviderModel("model", provider.Id, "upstream", new[] { Capability.TextGeneration, Capability.Reasoning });
        var harness = new RaceHarness([(provider, model, RaceMemberStage.Competition, 0)], 30, defaultEffort: ReasoningEffort.High);
        harness.Upstream.Respond = (_, _) => Task.FromResult(ReasoningSuccess());
        var request = JsonNode.Parse(ChatRequest())!.AsObject();
        request["model"] = "race";
        if (requested is not null) request["reasoning_effort"] = requested;

        var result = await harness.Internal.ExecuteAsync(request.ToJsonString(), "review", defaultReasoningEffort: featureEffort);

        Assert.True(result.IsSuccessStatusCode, result.Body);
        var sent = JsonNode.Parse(Assert.Single(harness.Upstream.Requests).RawJson)!;
        Assert.Equal(expected, sent["reasoning_effort"]!.GetValue<string>());
    }

    [Fact]
    public async Task Direct_internal_calls_keep_review_and_decision_efforts_separate()
    {
        var provider = new Provider("chat", "Chat", "https://chat.example/v1");
        var model = new ProviderModel("model", provider.Id, "upstream",
            CapabilityProfile.FromSupported(Capability.TextGeneration, Capability.Reasoning), publicModelId: "direct");
        var harness = new RaceHarness([(provider, model, RaceMemberStage.Competition, 0)], 30, defaultEffort: ReasoningEffort.Max);
        harness.Upstream.Respond = (_, _) => Task.FromResult(Response(new MemoryStream(Encoding.UTF8.GetBytes(
            """{"choices":[{"message":{"role":"assistant","content":"ok"},"finish_reason":"stop"}]}""")), "application/json"));
        var review = LLMGateway.Core.Inspirations.InspirationReviewRequestBuilder.BuildReviewJson("direct", "system", "review", []);
        var decision = LLMGateway.Core.Inspirations.InspirationReviewRequestBuilder.BuildPriorityJson("direct", "system", "priority", []);
        var first = await harness.Internal.ExecuteAsync(review, "review", defaultReasoningEffort: ReasoningEffort.High);
        var second = await harness.Internal.ExecuteAsync(decision, "decision", defaultReasoningEffort: ReasoningEffort.Low);
        var third = await harness.Internal.ExecuteAsync(review, "unset");

        Assert.True(first.IsSuccessStatusCode, first.Body);
        Assert.True(second.IsSuccessStatusCode, second.Body);
        Assert.True(third.IsSuccessStatusCode, third.Body);
        Assert.Collection(harness.Upstream.Requests,
            item => Assert.Equal("high", JsonNode.Parse(item.RawJson)!["reasoning_effort"]!.GetValue<string>()),
            item =>
            {
                var request = JsonNode.Parse(item.RawJson)!;
                Assert.Equal("low", request["reasoning_effort"]!.GetValue<string>());
                Assert.Equal("json_schema", request["response_format"]!["type"]!.GetValue<string>());
            },
            item => Assert.Null(JsonNode.Parse(item.RawJson)!["reasoning_effort"]));
    }

    [Theory]
    [InlineData(ProviderKind.CodexOAuth, UpstreamProtocol.Responses, null)]
    [InlineData(ProviderKind.OpenAiCompatibleApiKey, UpstreamProtocol.Responses, null)]
    [InlineData(ProviderKind.OpenAiCompatibleApiKey, UpstreamProtocol.ChatCompletions, UpstreamProtocol.Responses)]
    public async Task Direct_vision_routes_images_and_effort_through_the_responses_adapter(
        ProviderKind kind, UpstreamProtocol protocol, UpstreamProtocol? protocolOverride)
    {
        const string png = "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==";
        const string completed = """{"id":"resp-vision","status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"{\"image_summary\":\"ok\"}"}]}],"usage":{"input_tokens":2,"output_tokens":3,"total_tokens":5}}""";
        var oauth = kind == ProviderKind.CodexOAuth;
        var provider = new Provider("codex", "Vision", oauth ? "" : "https://vision.example/v1", kind, protocol: protocol);
        var model = new ProviderModel("model", provider.Id, "gpt-vision",
            CapabilityProfile.FromSupported(Capability.TextGeneration, Capability.Vision, Capability.Reasoning),
            publicModelId: "public-vision", protocolOverride: protocolOverride);
        var executor = new CapturingCodexExecutor { Completed = completed };
        var adapter = new CodexChatCompletionsAdapter(executor, new CodexAccountResolver(new CodexRaceAccounts()));
        var harness = new RaceHarness([(provider, model, RaceMemberStage.Competition, 0)], 30, codexAdapter: adapter);
        var snapshot = harness.Runtime.CurrentSnapshot;
        SetField(snapshot, "<AppSettings>k__BackingField", snapshot.AppSettings.SetItem(ReasoningDefaults.VisionSettingKey, "High"));
        harness.Upstream.Respond = (_, _) => Task.FromResult(Response(
            new MemoryStream(Encoding.UTF8.GetBytes(completed)), "application/json"));
        var tools = new ImageRecognitionTools(harness.Runtime, harness.Catalog, harness.Upstream, harness.Ledger,
            new TestHttpClientFactory(), harness.Internal);

        var result = await tools.DescribeImageAsync(png);
        Assert.Equal("ok", JsonNode.Parse(result)!["image_summary"]!.GetValue<string>());
        if (oauth) Assert.Empty(harness.Upstream.Requests);
        else Assert.EndsWith("/v1/responses", Assert.Single(harness.Upstream.Requests).Endpoint.AbsolutePath, StringComparison.Ordinal);
        var sent = JsonNode.Parse(oauth ? executor.RawJson! : harness.Upstream.Requests[0].RawJson)!;
        Assert.Equal(model.ModelId, sent["model"]!.GetValue<string>());
        Assert.Equal("high", sent["reasoning"]!["effort"]!.GetValue<string>());
        Assert.Contains(sent["input"]!.AsArray().SelectMany(item => item!["content"]!.AsArray()),
            part => part!["image_url"]?.GetValue<string>() == png);
        Assert.StartsWith("mcp-", Assert.Single(await harness.Ledger.GetRecentAsync()).RequestId, StringComparison.Ordinal);
    }

    private static UpstreamResponse ReasoningSuccess()
        => Response(new MemoryStream(Concat(
            Sse(ChatChunk("""{"content":"answer"}""")),
            Sse(ChatChunk("{}", "stop", usage: true)),
            Sse("[DONE]"))), "text/event-stream");

    private static string ChatRequest(bool streaming = false)
        => new JsonObject
        {
            ["model"] = "pool-public-id",
            ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "hello" }),
            ["stream"] = streaming
        }.ToJsonString();

    private static UpstreamResponse Response(Stream body, string contentType, HttpStatusCode status = HttpStatusCode.OK)
    {
        var content = new StreamContent(body);
        content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(contentType);
        return new UpstreamResponse(new HttpResponseMessage(status) { Content = content });
    }

    private static ProviderModel CandidateModel(string id, string providerId)
        => new(id, providerId, $"{id}-upstream", CapabilityProfile.FromSupported(Capability.ToolCalling));

    private static DefaultHttpContext NewContext()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOptions<JsonOptions>();
        return new DefaultHttpContext
        {
            RequestServices = services.BuildServiceProvider(),
            Response = { Body = new MemoryStream() }
        };
    }

    private static string ChatRequestWithTools(string modelId, bool streaming)
        => new JsonObject
        {
            ["model"] = modelId,
            ["stream"] = streaming,
            ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "hello" }),
            ["tools"] = new JsonArray(new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = "lookup",
                    ["parameters"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject { ["q"] = new JsonObject { ["type"] = "string" } }
                    }
                }
            })
        }.ToJsonString();

    [Fact]
    public async Task Streaming_candidate_drains_terminal_event_when_producer_fails_after_terminal()
    {
        var fixture = new Fixture(UpstreamProtocol.ChatCompletions);
        fixture.Upstream.Respond = _ =>
        {
            var sse = "data: {\"id\":\"chunk-1\",\"object\":\"chat.completion.chunk\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"hello\"},\"finish_reason\":null}]}\n\n" +
                      "data: {\"id\":\"chunk-2\",\"object\":\"chat.completion.chunk\",\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}]}\n\n" +
                      "data: [DONE]\n\n";
            return Response(new SegmentedStream([
                (Encoding.UTF8.GetBytes(sse), TimeSpan.Zero)
            ], throwAtEnd: true), "text/event-stream");
        };

        await using var response = await fixture.Transport.OpenAsync(
            fixture.Model,
            "pool-public-id",
            ChatRequest(streaming: true),
            new HeaderDictionary(),
            "drain-terminal-request",
            CancellationToken.None);

        var events = new List<string>();
        await using var stream = await response.Response.Content.ReadAsStreamAsync();
        using var reader = new StreamReader(stream);
        while (await reader.ReadLineAsync() is { } line)
        {
            if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                events.Add(line);
            }
        }

        Assert.Contains(events, e => e.Contains("[DONE]"));
    }

    [Fact]
    public async Task Streaming_candidate_handles_compact_data_prefix_without_space()
    {
        var fixture = new Fixture(UpstreamProtocol.ChatCompletions);
        fixture.Upstream.Respond = _ =>
        {
            var sse = "data:{\"id\":\"chunk-1\",\"object\":\"chat.completion.chunk\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"compact\"},\"finish_reason\":\"stop\"}]}\n\n" +
                      "data:[DONE]\n\n";
            return Response(new MemoryStream(Encoding.UTF8.GetBytes(sse)), "text/event-stream");
        };

        await using var response = await fixture.Transport.OpenAsync(
            fixture.Model,
            "pool-public-id",
            ChatRequest(streaming: true),
            new HeaderDictionary(),
            "compact-data-request",
            CancellationToken.None);

        var events = new List<string>();
        await using var stream = await response.Response.Content.ReadAsStreamAsync();
        using var reader = new StreamReader(stream);
        while (await reader.ReadLineAsync() is { } line)
        {
            if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                events.Add(line);
            }
        }

        Assert.Contains(events, e => e.Contains("compact"));
        Assert.Contains(events, e => e.Contains("[DONE]"));
    }

    private static string ChatChunk(string deltaJson, string? finishReason = null, bool usage = false)
    {
        var root = new JsonObject
        {
            ["id"] = "chunk",
            ["object"] = "chat.completion.chunk",
            ["model"] = "upstream",
            ["choices"] = new JsonArray(new JsonObject
            {
                ["index"] = 0,
                ["delta"] = JsonNode.Parse(deltaJson),
                ["finish_reason"] = finishReason
            })
        };
        if (usage)
        {
            root["usage"] = JsonNode.Parse("{\"prompt_tokens\":2,\"completion_tokens\":3,\"total_tokens\":5}");
        }
        return root.ToJsonString();
    }

    private static byte[] Sse(string json) => Encoding.UTF8.GetBytes($"data: {json}\r\n\r\n");

    private static byte[] Concat(params byte[][] chunks)
    {
        var result = new byte[chunks.Sum(static chunk => chunk.Length)];
        var offset = 0;
        foreach (var chunk in chunks)
        {
            chunk.CopyTo(result, offset);
            offset += chunk.Length;
        }
        return result;
    }

    private static byte[] ResponsesEvent(string type, JsonObject properties)
    {
        properties["type"] = type;
        var json = properties.ToJsonString();
        return Encoding.UTF8.GetBytes($"event: {type}\r\ndata: {json}\r\n\r\n");
    }

    private static string ModelId(UpstreamRequest request)
        => JsonDocument.Parse(request.RawJson).RootElement.GetProperty("model").GetString()!;

    private static async Task<string> ReadBodyAsync(HttpContext context)
    {
        context.Response.Body.Position = 0;
        using var reader = new StreamReader(context.Response.Body, Encoding.UTF8, leaveOpen: true);
        return await reader.ReadToEndAsync();
    }

    private sealed class RaceHarness
    {
        public RaceHarness(
            (Provider Provider, ProviderModel Model, RaceMemberStage Stage, int Priority)[] members,
            int competitionTimeoutSeconds,
            int fallbackTimeoutSeconds = 30,
            TaskCompletionSource? firstPoolChunkRead = null,
            GatewayRuntimeConfiguration? runtimeConfiguration = null,
            ProviderCredentialSelector? providerCredentialSelector = null,
            IUpstreamClient? upstreamClient = null,
            CodexChatCompletionsAdapter? codexAdapter = null,
            ReasoningEffort? defaultEffort = null)
        {
            var catalog = new GatewayCatalog();
            foreach (var provider in members.Select(static member => member.Provider).DistinctBy(static provider => provider.Id))
            {
                catalog.UpsertProvider(provider);
            }
            foreach (var member in members)
            {
                catalog.UpsertProviderModel(member.Model);
            }

            Race = ExposedModel.Race("race", "Race", new RaceModelConfig(
                members.Select(static member => new RaceModelMember(member.Model.Id, member.Priority, stage: member.Stage)),
                fallbackMode: RaceFallbackMode.Serial,
                competitionFirstOutputTimeoutSeconds: competitionTimeoutSeconds,
                fallbackFirstOutputTimeoutSeconds: fallbackTimeoutSeconds,
                enableInternalReuse: defaultEffort is not null,
                defaultReasoningEffort: defaultEffort));
            if (defaultEffort is not null)
                catalog.UpsertExposedModel(Race);
            Ledger = new InMemoryUsageLedger();
            Upstream = new ConcurrentUpstreamClient();
            var candidateUpstream = upstreamClient ?? Upstream;
            var credentials = new TestCredentialResolver();
            var audit = new TestAuditSink();
            var runtime = runtimeConfiguration ?? (GatewayRuntimeConfiguration)RuntimeHelpers.GetUninitializedObject(typeof(GatewayRuntimeConfiguration));
            if (runtimeConfiguration is null)
            {
                SetField(runtime, "_snapshots", new GatewayRuntimeSnapshotStore(new HttpContextAccessor()));
            }
            var deferredProvider = new DeferredProxyProvider();
            var transport = new RaceCandidateTransport(deferredProvider);
            IMeaningfulOutputDetector raceOutputDetector = firstPoolChunkRead is null
                ? new MeaningfulOutputDetector()
                : new PoolChunkReadSignallingDetector(firstPoolChunkRead);
            var raceService = new RaceExecutionService(catalog, credentials, candidateUpstream, raceOutputDetector, audit,
                Ledger, new TestConcurrencyGate(), runtime, candidateTransport: transport);

            var codex = codexAdapter ?? new CodexChatCompletionsAdapter(
                new ThrowingCodexExecutor(),
                (CodexAccountResolver)RuntimeHelpers.GetUninitializedObject(typeof(CodexAccountResolver)));
            var antigravity = new AntigravityChatCompletionsAdapter(
                new TestHttpClientFactory(),
                (AntigravityOAuthAccountResolver)RuntimeHelpers.GetUninitializedObject(typeof(AntigravityOAuthAccountResolver)),
                new TestTokenCoordinator(),
                AntigravityOAuthOptions.CreateDefault());
            var proxy = new ChatCompletionProxy(
                catalog,
                new FixedModelRouter(catalog),
                candidateUpstream,
                credentials,
                audit,
                new MeaningfulOutputDetector(),
                Ledger,
                raceService,
                runtime,
                new DeepSeekReasoningCache(),
                codex,
                new ChatCompletionsResponsesAdapter(candidateUpstream),
                antigravity);
            deferredProvider.Proxy = proxy;
            deferredProvider.CredentialSelector = providerCredentialSelector;
            Service = raceService;
            Relay = new RaceResponsesRelay(catalog, raceService);
            Internal = new InternalModelExecutionService(catalog, deferredProvider);
            Runtime = runtime;
            Catalog = catalog;
        }

        public GatewayRuntimeConfiguration Runtime { get; }
        public GatewayCatalog Catalog { get; }
        public ExposedModel Race { get; }
        public InMemoryUsageLedger Ledger { get; }
        public ConcurrentUpstreamClient Upstream { get; }
        public RaceExecutionService Service { get; }
        public RaceResponsesRelay Relay { get; }
        public InternalModelExecutionService Internal { get; }

    }

    private sealed class DeferredProxyProvider : IServiceProvider
    {
        public ChatCompletionProxy? Proxy { get; set; }
        public ProviderCredentialSelector? CredentialSelector { get; set; }
        public object? GetService(Type serviceType) => serviceType == typeof(ChatCompletionProxy)
            ? Proxy
            : serviceType == typeof(ProviderCredentialSelector) ? CredentialSelector : null;
    }

    private sealed class ConcurrentUpstreamClient : IUpstreamClient
    {
        private readonly ConcurrentQueue<UpstreamRequest> _requests = new();
        public IReadOnlyList<UpstreamRequest> Requests => _requests.ToArray();
        public Func<UpstreamRequest, CancellationToken, Task<UpstreamResponse>> Respond { get; set; }
            = (_, _) => throw new InvalidOperationException("No upstream response handler was configured.");

        public Task<UpstreamResponse> SendAsync(UpstreamRequest request, CancellationToken cancellationToken = default)
        {
            _requests.Enqueue(request);
            return Respond(request, cancellationToken);
        }
    }

    private sealed class Fixture
    {
        public Fixture(UpstreamProtocol protocol)
        {
            var provider = new Provider("provider", "Provider", "https://upstream.example/v1", protocol: protocol);
            Model = new ProviderModel("provider-model", provider.Id, "provider-model-upstream", protocolOverride: protocol);
            var catalog = new GatewayCatalog();
            catalog.ReplaceAll([provider], [Model], []);
            Upstream = new FakeUpstreamClient();
            Ledger = new InMemoryUsageLedger();
            var audit = new TestAuditSink();
            var credentials = new TestCredentialResolver();
            var runtime = (GatewayRuntimeConfiguration)RuntimeHelpers.GetUninitializedObject(typeof(GatewayRuntimeConfiguration));
            SetField(runtime, "_snapshots", new GatewayRuntimeSnapshotStore(new HttpContextAccessor()));
            var race = new RaceExecutionService(catalog, credentials, Upstream, new MeaningfulOutputDetector(), audit,
                Ledger, new TestConcurrencyGate(), runtime);
            var codex = new CodexChatCompletionsAdapter(
                new ThrowingCodexExecutor(),
                (CodexAccountResolver)RuntimeHelpers.GetUninitializedObject(typeof(CodexAccountResolver)));
            var antigravity = new AntigravityChatCompletionsAdapter(
                new TestHttpClientFactory(),
                (AntigravityOAuthAccountResolver)RuntimeHelpers.GetUninitializedObject(typeof(AntigravityOAuthAccountResolver)),
                new TestTokenCoordinator(),
                AntigravityOAuthOptions.CreateDefault());
            var proxy = new ChatCompletionProxy(
                catalog,
                new FixedModelRouter(catalog),
                Upstream,
                credentials,
                audit,
                new MeaningfulOutputDetector(),
                Ledger,
                race,
                runtime,
                new DeepSeekReasoningCache(),
                codex,
                new ChatCompletionsResponsesAdapter(Upstream),
                antigravity);
            var services = new ServiceCollection()
                .AddLogging()
                .AddSingleton(proxy)
                .BuildServiceProvider();
            Transport = new RaceCandidateTransport(services);
        }

        public ProviderModel Model { get; }
        public FakeUpstreamClient Upstream { get; }
        public InMemoryUsageLedger Ledger { get; }
        public RaceCandidateTransport Transport { get; }
    }

    private sealed class FakeUpstreamClient : IUpstreamClient
    {
        public List<UpstreamRequest> Requests { get; } = [];
        public Func<UpstreamRequest, UpstreamResponse> Respond { get; set; } = request =>
        {
            var isResponses = request.Endpoint.AbsolutePath.EndsWith("/responses", StringComparison.Ordinal);
            var body = isResponses
                ? """{"id":"resp-test","status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"ok"}]}],"usage":{"input_tokens":2,"output_tokens":3,"total_tokens":5}}"""
                : """{"id":"chat-test","object":"chat.completion","model":"provider-model-upstream","choices":[{"index":0,"message":{"role":"assistant","content":"ok"},"finish_reason":"stop"}],"usage":{"prompt_tokens":2,"completion_tokens":3,"total_tokens":5}}""";
            return Response(new MemoryStream(Encoding.UTF8.GetBytes(body)), "application/json");
        };

        public Task<UpstreamResponse> SendAsync(UpstreamRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Task.FromResult(Respond(request));
        }
    }

    private sealed class GatedStream(byte[] firstRead, bool endAfterFirstRead = false) : Stream
    {
        private int _readCount;
        private bool _cancelled;
        public bool CancellationObserved => _cancelled;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _readCount) == 1)
            {
                var count = Math.Min(buffer.Length, firstRead.Length);
                firstRead.AsMemory(0, count).CopyTo(buffer);
                return ValueTask.FromResult(count);
            }

            if (endAfterFirstRead)
            {
                return ValueTask.FromResult(0);
            }

            return WaitForCancellationAsync(cancellationToken);
        }

        private async ValueTask<int> WaitForCancellationAsync(CancellationToken cancellationToken)
        {
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return 0;
            }
            catch (OperationCanceledException)
            {
                _cancelled = true;
                throw;
            }
        }

        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class SegmentedStream(
        IReadOnlyList<(byte[] Bytes, TimeSpan Delay)> segments,
        bool throwAtEnd = false,
        TaskCompletionSource? throwGate = null) : Stream
    {
        private int _segmentIndex;
        private int _offset;
        private bool _thrown;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            while (_segmentIndex < segments.Count)
            {
                var (bytes, delay) = segments[_segmentIndex];
                if (_offset == 0 && delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, cancellationToken);
                }
                var copied = Math.Min(buffer.Length, bytes.Length - _offset);
                bytes.AsMemory(_offset, copied).CopyTo(buffer);
                _offset += copied;
                if (_offset == bytes.Length)
                {
                    _segmentIndex++;
                    _offset = 0;
                }
                return copied;
            }

            if (throwAtEnd && !_thrown)
            {
                _thrown = true;
                if (throwGate is not null)
                {
                    await throwGate.Task.WaitAsync(cancellationToken);
                    await Task.Delay(TimeSpan.FromMilliseconds(30), cancellationToken);
                }
                throw new IOException("Synthetic upstream disconnect.");
            }
            return 0;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class PoolChunkReadSignallingDetector(TaskCompletionSource firstPoolChunkRead) : IMeaningfulOutputDetector
    {
        private readonly MeaningfulOutputDetector _inner = new();

        public bool IsMeaningful(string? output) => _inner.IsMeaningful(output);

        public MeaningfulOutputResult Detect(string? output, OutputFormat format = OutputFormat.Auto)
        {
            var result = _inner.Detect(output, format);
            if (result.IsMeaningful && output?.Contains("\"model\":\"race\"", StringComparison.Ordinal) == true)
            {
                firstPoolChunkRead.TrySetResult();
            }
            return result;
        }
    }

    private sealed class TestCredentialResolver : IProviderCredentialResolver
    {
        public string GetProviderApiKey(string providerId) => "test-key";
    }

    private sealed class TestAuditSink : IAuditSink
    {
        public void Record(AuditEvent auditEvent) { }
    }

    private sealed class CapturingCodexExecutor : ICodexResponsesExecutor
    {
        public string? RawJson { get; private set; }
        public string? Completed { get; init; }
        public string? SessionId { get; private set; }
        public IReadOnlyDictionary<string, string>? Headers { get; private set; }

        public Task<UpstreamResponse> ExecuteAsync(Provider provider, string accountId, string rawJson, bool streaming,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException("Expected the routing-aware overload.");

        public Task<UpstreamResponse> ExecuteAsync(Provider provider, string accountId, string rawJson, bool streaming,
            bool useFastMode, bool allowTransportRetry, CodexExecutionCapture? executionCapture, string? sessionId,
            IReadOnlyDictionary<string, string>? forwardedHeaders, CancellationToken cancellationToken)
        {
            SessionId = sessionId;
            Headers = forwardedHeaders;
            if (executionCapture is not null) executionCapture.UpstreamRequestSent = true;
            RawJson = rawJson;
            var completed = Completed ?? """{"id":"resp-test","status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"ok"}]}],"usage":{"input_tokens":2,"output_tokens":3,"total_tokens":5}}""";
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = streaming
                    ? new StringContent(
                        "data: {\"type\":\"response.output_text.delta\",\"delta\":\"ok\"}\n\n" +
                        "data: {\"type\":\"response.completed\",\"response\":" + completed + "}\n\n",
                        Encoding.UTF8, "text/event-stream")
                    : new StringContent(completed, Encoding.UTF8, "application/json")
            };
            return Task.FromResult(new UpstreamResponse(response));
        }
    }

    private sealed class CodexRaceAccounts : IOAuthCredentialRepository
    {
        public Task<OAuthAccount?> FindAccountAsync(string id, CancellationToken cancellationToken = default)
            => Task.FromResult<OAuthAccount?>(new OAuthAccount("codex", "codex", OAuthProviderKind.Codex, "Test", null,
                "fake-subject", true, OAuthAccountState.Ready, DateTimeOffset.UtcNow.AddHours(1), null, null, null, null, null, "{}"));
        public Task<OAuthCredential?> GetCredentialAsync(string id, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task SaveAsync(OAuthAccount account, OAuthCredential credential, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task UpdateCredentialAsync(OAuthCredential credential, long expectedRevision, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task UpdateAccountStateAsync(string id, OAuthAccountState state, string? errorCode = null, DateTimeOffset? cooldownUntilUtc = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeleteAsync(string id, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class ThrowingCodexExecutor : ICodexResponsesExecutor
    {
        public Task<UpstreamResponse> ExecuteAsync(Provider provider, string accountId, string rawJson, bool streaming, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class TestHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    private sealed class TestTokenCoordinator : IOAuthTokenCoordinator
    {
        public Task<OAuthAccessTokenLease> AcquireAsync(string accountId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task InvalidateAsync(string accountId, OAuthInvalidationReason reason, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class AntigravityCandidateFixture
    {
        public AntigravityCandidateFixture(Func<HttpRequestMessage, HttpResponseMessage> handler)
        {
            var provider = new Provider("antigravity-provider", "Antigravity OAuth", string.Empty, ProviderKind.AntigravityOAuth);
            Model = new ProviderModel("antigravity-model", provider.Id, "gemini-3-pro",
                CapabilityProfile.FromSupported(Capability.ToolCalling));
            var catalog = new GatewayCatalog();
            catalog.ReplaceAll([provider], [Model], []);
            var ledger = new InMemoryUsageLedger();
            var runtime = (GatewayRuntimeConfiguration)RuntimeHelpers.GetUninitializedObject(typeof(GatewayRuntimeConfiguration));
            SetField(runtime, "_snapshots", new GatewayRuntimeSnapshotStore(new HttpContextAccessor()));
            var race = new RaceExecutionService(catalog, new TestCredentialResolver(), new FakeUpstreamClient(),
                new MeaningfulOutputDetector(), new TestAuditSink(), ledger, new TestConcurrencyGate(), runtime);
            var codex = new CodexChatCompletionsAdapter(
                new ThrowingCodexExecutor(),
                (CodexAccountResolver)RuntimeHelpers.GetUninitializedObject(typeof(CodexAccountResolver)));
            var account = new OAuthAccount(provider.Id, provider.Id, OAuthProviderKind.Antigravity,
                "Antigravity", "user@example.test", "subject", true, OAuthAccountState.Ready,
                DateTimeOffset.UtcNow.AddHours(1), null, null, null, null, null, "{}");
            var tokenCoordinator = new AntigravityTokenCoordinator();
            var resolver = new AntigravityOAuthAccountResolver(new FixedAntigravityCredentialRepository(account), tokenCoordinator);
            var httpClient = new HttpClient(new StubHttpMessageHandler(handler), disposeHandler: false);
            var antigravity = new AntigravityChatCompletionsAdapter(
                new StubHttpClientFactory(httpClient), resolver, tokenCoordinator, AntigravityOAuthOptions.CreateDefault());
            var proxy = new ChatCompletionProxy(
                catalog,
                new FixedModelRouter(catalog),
                new FakeUpstreamClient(),
                new TestCredentialResolver(),
                new TestAuditSink(),
                new MeaningfulOutputDetector(),
                ledger,
                race,
                runtime,
                new DeepSeekReasoningCache(),
                codex,
                new ChatCompletionsResponsesAdapter(new FakeUpstreamClient()),
                antigravity);
            var services = new ServiceCollection()
                .AddLogging()
                .AddSingleton(proxy)
                .BuildServiceProvider();
            Transport = new RaceCandidateTransport(services);
        }

        public ProviderModel Model { get; }
        public RaceCandidateTransport Transport { get; }
    }

    private sealed class FixedAntigravityCredentialRepository(OAuthAccount account) : IOAuthCredentialRepository
    {
        public Task<OAuthAccount?> FindAccountAsync(string accountId, CancellationToken cancellationToken = default)
            => Task.FromResult<OAuthAccount?>(string.Equals(accountId, account.Id, StringComparison.Ordinal) ? account : null);

        public Task<OAuthCredential?> GetCredentialAsync(string accountId, CancellationToken cancellationToken = default)
            => Task.FromResult<OAuthCredential?>(null);

        public Task SaveAsync(OAuthAccount value, OAuthCredential credential, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task UpdateCredentialAsync(OAuthCredential credential, long expectedRevision, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task UpdateAccountStateAsync(string accountId, OAuthAccountState state, string? errorCode = null,
            DateTimeOffset? cooldownUntilUtc = null, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task DeleteAsync(string accountId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class AntigravityTokenCoordinator : IOAuthTokenCoordinator
    {
        public Task<OAuthAccessTokenLease> AcquireAsync(string accountId, CancellationToken cancellationToken = default)
            => Task.FromResult(new OAuthAccessTokenLease(accountId, "access-token", DateTimeOffset.UtcNow.AddHours(1),
                Metadata: new Dictionary<string, string> { ["projectId"] = "gateway-project" },
                AccountSubjectId: "subject"));

        public Task InvalidateAsync(string accountId, OAuthInvalidationReason reason, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(handler(request));
    }

    private sealed class SequencedAuthorizationHandler(params HttpStatusCode[] statuses) : HttpMessageHandler
    {
        private int _requestCount;

        public List<string?> AuthorizationValues { get; } = [];
        public List<string?> RequestPaths { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            AuthorizationValues.Add(request.Headers.Authorization?.ToString());
            RequestPaths.Add(request.RequestUri?.AbsolutePath);
            var index = Interlocked.Increment(ref _requestCount) - 1;
            var status = statuses[Math.Min(index, statuses.Length - 1)];
            var body = status switch
            {
                HttpStatusCode.Unauthorized => """{"error":{"message":"invalid test key"}}""",
                HttpStatusCode.TooManyRequests => """{"error":{"code":"rate_limit_exceeded","type":"rate_limit_error"}}""",
                _ => "data: {\"id\":\"chat-race-test\",\"object\":\"chat.completion.chunk\",\"model\":\"provider-model-upstream\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"ok\"},\"finish_reason\":null}]}\n\n" +
                     "data: {\"id\":\"chat-race-test\",\"object\":\"chat.completion.chunk\",\"model\":\"provider-model-upstream\",\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":2,\"completion_tokens\":3,\"total_tokens\":5}}\n\n" +
                     "data: [DONE]\n\n"
            };
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, status == HttpStatusCode.OK ? "text/event-stream" : "application/json")
            });
        }
    }

    private sealed class StubHttpClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private static void SetField(object target, string name, object value)
        => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);
}
