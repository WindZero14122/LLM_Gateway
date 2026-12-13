using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Core.OAuth;
using LLMGateway.Core.Usage;
using LLMGateway.Infrastructure;
using LLMGateway.Providers;
using LLMGateway.Providers.Antigravity;
using LLMGateway.Server;
using LLMGateway.Server.OAuth;
using LLMGateway.Server.Testing;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;

namespace LLMGateway.Tests;

public sealed class CodexChatCompletionsAdapterTests
{
    [Fact]
    public async Task Non_stream_chat_request_is_executed_as_responses_and_converted_back()
    {
        var executor = new FakeExecutor(_ => """
            {
              "id":"resp_1",
              "created_at":1700000000,
              "status":"completed",
              "output":[{"type":"message","content":[{"type":"output_text","text":"hello"}]}],
              "usage":{"input_tokens":3,"output_tokens":1,"total_tokens":4}
            }
            """);
        var adapter = CreateAdapter(executor);
        var context = new DefaultHttpContext { Response = { Body = new MemoryStream() } };
        context.Request.Headers["session-id"] = "stable-cli-session";
        var provider = new Provider("oauth", "GPT OAuth", string.Empty, ProviderKind.CodexOAuth);

        var result = await adapter.ExecuteAsync(
            context,
            provider,
            "{\"model\":\"public-model\",\"messages\":[{\"role\":\"user\",\"content\":\"Hi\"}]}",
            "gpt-upstream",
            streaming: false);

        context.Response.Body.Position = 0;
        var body = await new StreamReader(context.Response.Body).ReadToEndAsync();
        using var response = JsonDocument.Parse(body);
        using var upstream = JsonDocument.Parse(executor.Payloads.Single());

        Assert.Equal(200, result.StatusCode);
        Assert.Equal("hello", response.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString());
        Assert.Equal("gpt-upstream", upstream.RootElement.GetProperty("model").GetString());
        Assert.False(upstream.RootElement.TryGetProperty("messages", out _));
        Assert.Equal(4, result.Tokens.TotalTokens);
        Assert.Equal("stable-cli-session", executor.LastSessionId);
        Assert.Equal(
            OAuthAccountScopeKey.FromCodexIdentity("chatgpt-account", "subject"),
            result.OAuthAccountScopeKey);
    }

    [Fact]
    public async Task Streaming_responses_events_are_written_as_chat_sse()
    {
        var executor = new FakeExecutor(_ => "data: {\"type\":\"response.output_text.delta\",\"delta\":\"hello\"}\n\ndata: {\"type\":\"response.completed\",\"response\":{\"id\":\"resp_1\",\"status\":\"completed\"}}\n\n");
        var adapter = CreateAdapter(executor);
        var context = new DefaultHttpContext { Response = { Body = new MemoryStream() } };
        var provider = new Provider("oauth", "GPT OAuth", string.Empty, ProviderKind.CodexOAuth);

        var result = await adapter.ExecuteAsync(
            context,
            provider,
            "{\"model\":\"public-model\",\"stream\":true,\"messages\":[{\"role\":\"user\",\"content\":\"Hi\"}]}",
            "gpt-upstream",
            streaming: true);

        context.Response.Body.Position = 0;
        var body = await new StreamReader(context.Response.Body).ReadToEndAsync();
        Assert.Equal(200, result.StatusCode);
        Assert.Contains("chat.completion.chunk", body, StringComparison.Ordinal);
        Assert.Contains("hello", body, StringComparison.Ordinal);
        Assert.Contains("data: [DONE]", body, StringComparison.Ordinal);
        Assert.True(result.TimeToFirstMeaningfulOutputMilliseconds is not null);
    }

    [Theory]
    [InlineData(true, null)]
    [InlineData(true, "false")]
    [InlineData(true, "true")]
    [InlineData(true, "\"true\"")]
    [InlineData(false, null)]
    [InlineData(false, "false")]
    [InlineData(false, "true")]
    public async Task Chat_over_responses_only_emits_trailing_usage_for_explicit_opt_in(bool oauth, string? option)
    {
        const string sse = """
            data: {"type":"response.output_text.delta","delta":"hello"}

            data: {"type":"response.completed","response":{"id":"resp_1","status":"completed","usage":{"input_tokens":103,"input_tokens_details":{"cached_tokens":99},"output_tokens":17,"output_tokens_details":{"reasoning_tokens":12},"total_tokens":120}}}

            data: {"type":"response.completed","response":{"id":"duplicate","usage":{"total_tokens":1}}}

            data: [DONE]

            """;
        var provider = oauth
            ? new Provider("oauth", "OAuth", string.Empty, ProviderKind.CodexOAuth)
            : new Provider("api", "Responses", "https://provider.example/v1", protocol: UpstreamProtocol.Responses);
        var model = new ProviderModel("pm", provider.Id, "private-upstream", publicModelId: "public-model");
        var catalog = new GatewayCatalog();
        catalog.ReplaceAll([provider], [model], [ExposedModel.Direct("public-model", "Public", new DirectModelMapping(model.Id))]);
        var ledger = new InMemoryUsageLedger();
        var executor = new FakeExecutor(_ => sse);
        var proxy = CreateProxy(catalog, provider, model, executor, ledger, upstreamClient: new NativeSseUpstream(sse));
        var options = option is null ? "" : ",\"stream_options\":{\"include_usage\":" + option + "}";
        var context = NewChatContext("{\"model\":\"public-model\",\"messages\":[{\"role\":\"user\",\"content\":\"Hi\"}],\"stream\":true" + options + "}");

        await proxy.ForwardAsync(context);

        Assert.Equal(200, context.Response.StatusCode);
        if (oauth) Assert.DoesNotContain("stream_options", Assert.Single(executor.Payloads));
        var attempt = Assert.Single(Assert.Single(await ledger.GetRecentAsync()).Attempts);
        Assert.Equal(new UsageTokens(103, 99, null, 17, 12, 120), attempt.Tokens);
        context.Response.Body.Position = 0;
        var frames = new List<ServerSentEvent>();
        await foreach (var frame in ServerSentEvents.ReadAsync(context.Response.Body)) frames.Add(frame);
        Assert.Same(frames[^1], Assert.Single(frames, f => f.IsDone));
        var chunks = frames.SkipLast(1).Select(f => JsonSerializer.Deserialize<JsonElement>(f.Data)).ToArray();
        Assert.All(chunks, chunk => Assert.Equal("public-model", chunk.GetProperty("model").GetString()));
        var include = option == "true";
        Assert.Equal(include ? 4 : 3, chunks.Length);
        var finish = chunks[2];
        Assert.Equal("stop", finish.GetProperty("choices")[0].GetProperty("finish_reason").GetString());
        if (!include)
        {
            Assert.All(chunks, chunk => Assert.False(chunk.TryGetProperty("usage", out _)));
            return;
        }

        Assert.All(chunks[..^1], chunk => Assert.Equal(JsonValueKind.Null, chunk.GetProperty("usage").ValueKind));
        var last = chunks[^1];
        Assert.Equal("chat.completion.chunk", last.GetProperty("object").GetString());
        Assert.Equal("resp_1", last.GetProperty("id").GetString());
        Assert.Equal(finish.GetProperty("created").GetInt64(), last.GetProperty("created").GetInt64());
        Assert.Empty(last.GetProperty("choices").EnumerateArray());
        var usage = last.GetProperty("usage");
        Assert.Equal(103, usage.GetProperty("prompt_tokens").GetInt32());
        Assert.Equal(99, usage.GetProperty("prompt_tokens_details").GetProperty("cached_tokens").GetInt32());
        Assert.Equal(17, usage.GetProperty("completion_tokens").GetInt32());
        Assert.Equal(12, usage.GetProperty("completion_tokens_details").GetProperty("reasoning_tokens").GetInt32());
        Assert.Equal(120, usage.GetProperty("total_tokens").GetInt32());
    }

    [Fact]
    public async Task Cancelling_after_the_first_delta_does_not_flush_a_usage_chunk()
    {
        using var cancellation = new CancellationTokenSource();
        var body = new CancelAfterDeltaStream(cancellation);
        var context = new DefaultHttpContext { Response = { Body = body } };
        var adapter = CreateAdapter(new FakeExecutor(_ => """
            data: {"type":"response.output_text.delta","delta":"partial"}

            data: {"type":"response.completed","response":{"status":"completed","usage":{"total_tokens":10}}}

            """));
        var provider = new Provider("oauth", "OAuth", string.Empty, ProviderKind.CodexOAuth);
        const string request = """{"model":"m","stream":true,"stream_options":{"include_usage":true},"messages":[{"role":"user","content":"hi"}]}""";
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            adapter.ExecuteAsync(context, provider, request, "internal", true, cancellation.Token));
        var text = Encoding.UTF8.GetString(body.ToArray());
        Assert.Contains("partial", text);
        Assert.DoesNotContain("total_tokens", text);
        Assert.DoesNotContain("[DONE]", text);
    }

    private sealed class CancelAfterDeltaStream(CancellationTokenSource cancellation) : MemoryStream
    {
        public override Task FlushAsync(CancellationToken cancellationToken)
        {
            if (Encoding.UTF8.GetString(ToArray()).Contains("partial", StringComparison.Ordinal)) cancellation.Cancel();
            return base.FlushAsync(cancellationToken);
        }
    }

    [Fact]
    public async Task Fast_mode_overrides_client_service_tier_for_oauth_model()
    {
        var executor = new FakeExecutor(_ => "{\"id\":\"resp_1\",\"status\":\"completed\",\"output\":[]}");
        var adapter = CreateAdapter(executor);
        var context = new DefaultHttpContext { Response = { Body = new MemoryStream() } };
        var provider = new Provider("oauth", "GPT OAuth", string.Empty, ProviderKind.CodexOAuth);

        await adapter.ExecuteAsync(
            context,
            provider,
            "{\"model\":\"public-model\",\"service_tier\":\"default\",\"messages\":[{\"role\":\"user\",\"content\":\"Hi\"}]}",
            "gpt-upstream",
            streaming: false,
            useFastMode: true);

        using var upstream = JsonDocument.Parse(executor.Payloads.Single());
        Assert.Equal("priority", upstream.RootElement.GetProperty("service_tier").GetString());
    }

    [Fact]
    public async Task Chat_completions_usage_uses_the_account_scope_from_the_executed_lease()
    {
        var executedScope = OAuthAccountScopeKey.FromCodexIdentity("actual-lease-account", "actual-lease-subject");
        Assert.NotNull(executedScope);
        var executor = new FakeExecutor(
            _ => "{\"id\":\"resp_1\",\"status\":\"completed\",\"output\":[{\"type\":\"message\",\"content\":[{\"type\":\"output_text\",\"text\":\"hello\"}]}],\"usage\":{\"input_tokens\":2,\"output_tokens\":1,\"total_tokens\":3}}",
            executedScope);
        var catalog = new GatewayCatalog();
        var provider = new Provider("oauth", "GPT OAuth", string.Empty, ProviderKind.CodexOAuth);
        var model = new ProviderModel("oauth-model", provider.Id, "gpt-upstream", publicModelId: "public-model");
        catalog.ReplaceAll(
            [provider],
            [model],
            [ExposedModel.Direct("public-model", "Public", new DirectModelMapping(model.Id))]);
        var ledger = new InMemoryUsageLedger();
        var proxy = CreateProxy(catalog, provider, model, executor, ledger);
        var context = new DefaultHttpContext { Response = { Body = new MemoryStream() } };
        context.TraceIdentifier = "codex-chat-account-scope";
        context.RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider();
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(
            "{\"model\":\"public-model\",\"messages\":[{\"role\":\"user\",\"content\":\"Hi\"}]}"));

        await proxy.ForwardAsync(context);

        context.Response.Body.Position = 0;
        var body = await new StreamReader(context.Response.Body).ReadToEndAsync();
        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        Assert.Contains("\"content\":\"hello\"", body, StringComparison.Ordinal);
        Assert.Equal(executedScope, executor.LastExecutionCapture!.OAuthAccountScopeKey);
        var attempt = Assert.Single(Assert.Single(await ledger.GetRecentAsync()).Attempts);
        Assert.Equal(executedScope, attempt.OAuthAccountScopeKey);
    }

    [Fact]
    public async Task Chat_completions_records_each_retry_attempt_with_its_own_account_scope()
    {
        var firstScope = OAuthAccountScopeKey.FromCodexIdentity("first-account", "first-subject")!;
        var finalScope = OAuthAccountScopeKey.FromCodexIdentity("final-account", "final-subject")!;
        var executor = new FakeExecutor(
            _ => "{\"id\":\"resp_1\",\"status\":\"completed\",\"output\":[{\"type\":\"message\",\"content\":[{\"type\":\"output_text\",\"text\":\"hello\"}]}],\"usage\":{\"input_tokens\":2,\"output_tokens\":1,\"total_tokens\":3}}",
            finalScope,
            [
                new UpstreamTransportAttempt(1, 0, 30, "ResponseEnded", OAuthAccountScopeKey: firstScope),
                new UpstreamTransportAttempt(2, StatusCodes.Status200OK, 40, OAuthAccountScopeKey: finalScope)
            ]);
        var catalog = new GatewayCatalog();
        var provider = new Provider("oauth", "GPT OAuth", string.Empty, ProviderKind.CodexOAuth);
        var model = new ProviderModel("oauth-model", provider.Id, "gpt-upstream", publicModelId: "public-model",
            pricing: new ProviderModelPricing(1m, null, null, 2m, "CNY"));
        catalog.ReplaceAll(
            [provider],
            [model],
            [ExposedModel.Direct("public-model", "Public", new DirectModelMapping(model.Id))]);
        var ledger = new InMemoryUsageLedger();
        var context = new DefaultHttpContext { Response = { Body = new MemoryStream() } };
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(
            "{\"model\":\"public-model\",\"messages\":[{\"role\":\"user\",\"content\":\"Hi\"}]}"));
        context.Request.ContentLength = context.Request.Body.Length;
        var proxy = CreateProxy(catalog, provider, model, executor, ledger);

        await proxy.ForwardAsync(context);

        var attempts = Assert.Single(await ledger.GetRecentAsync()).Attempts;
        Assert.Equal(2, attempts.Count);
        Assert.Equal(firstScope, attempts[0].OAuthAccountScopeKey);
        Assert.Equal(StatusCodes.Status502BadGateway, attempts[0].StatusCode);
        Assert.Equal(finalScope, attempts[1].OAuthAccountScopeKey);
        Assert.Equal(StatusCodes.Status200OK, attempts[1].StatusCode);
        Assert.True(attempts[1].IsWinner);
    }

    [Fact]
    public async Task Chat_completions_does_not_record_an_upstream_attempt_when_quota_protection_rejected_before_send()
    {
        var executor = new FakeExecutor(
            _ => "{}",
            transportAttempts: [],
            upstreamRequestSent: false,
            statusCode: HttpStatusCode.Conflict);
        var catalog = new GatewayCatalog();
        var provider = new Provider("oauth", "GPT OAuth", string.Empty, ProviderKind.CodexOAuth);
        var model = new ProviderModel("oauth-model", provider.Id, "gpt-upstream", publicModelId: "public-model");
        catalog.ReplaceAll(
            [provider],
            [model],
            [ExposedModel.Direct("public-model", "Public", new DirectModelMapping(model.Id))]);
        var ledger = new InMemoryUsageLedger();
        var proxy = CreateProxy(catalog, provider, model, executor, ledger);
        var context = new DefaultHttpContext { Response = { Body = new MemoryStream() } };
        context.TraceIdentifier = "codex-chat-quota-rejected";
        context.RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider();
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(
            "{\"model\":\"public-model\",\"messages\":[{\"role\":\"user\",\"content\":\"Hi\"}]}"));

        await proxy.ForwardAsync(context);

        Assert.Equal(StatusCodes.Status409Conflict, context.Response.StatusCode);
        var record = Assert.Single(await ledger.GetRecentAsync());
        Assert.Empty(record.Attempts);
        Assert.Equal(LogicalRequestStatus.Failed, record.FinalStatus);
    }

    [Fact]
    public async Task Chat_completions_does_not_record_an_upstream_attempt_when_token_acquisition_fails_before_send()
    {
        var executor = new ThrowingExecutor(new OAuthTokenException("oauth_account_missing", "missing account"));
        var catalog = new GatewayCatalog();
        var provider = new Provider("oauth", "GPT OAuth", string.Empty, ProviderKind.CodexOAuth);
        var model = new ProviderModel("oauth-model", provider.Id, "gpt-upstream", publicModelId: "public-model");
        catalog.ReplaceAll(
            [provider],
            [model],
            [ExposedModel.Direct("public-model", "Public", new DirectModelMapping(model.Id))]);
        var ledger = new InMemoryUsageLedger();
        var proxy = CreateProxy(catalog, provider, model, executor, ledger);
        var context = new DefaultHttpContext { Response = { Body = new MemoryStream() } };
        context.RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider();
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(
            "{\"model\":\"public-model\",\"messages\":[{\"role\":\"user\",\"content\":\"Hi\"}]}"));

        await proxy.ForwardAsync(context);

        Assert.Equal(StatusCodes.Status503ServiceUnavailable, context.Response.StatusCode);
        var record = Assert.Single(await ledger.GetRecentAsync());
        Assert.Empty(record.Attempts);
        Assert.Equal(LogicalRequestStatus.Failed, record.FinalStatus);
    }

    [Fact]
    public async Task Chat_internal_InvalidOperationException_is_not_classified_as_invalid_request_json()
    {
        var executor = new ThrowingExecutor(new InvalidOperationException("private implementation detail"));
        var catalog = new GatewayCatalog();
        var provider = new Provider("oauth", "GPT OAuth", string.Empty, ProviderKind.CodexOAuth);
        var model = new ProviderModel("oauth-model", provider.Id, "gpt-upstream", publicModelId: "public-model");
        catalog.ReplaceAll([provider], [model], [ExposedModel.Direct("public-model", "Public", new DirectModelMapping(model.Id))]);
        var ledger = new InMemoryUsageLedger();
        var proxy = CreateProxy(catalog, provider, model, executor, ledger);
        var context = NewChatContext("{\"model\":\"public-model\",\"messages\":[{\"role\":\"user\",\"content\":\"Hi\"}]}");

        await proxy.ForwardAsync(context);

        Assert.Equal(StatusCodes.Status500InternalServerError, context.Response.StatusCode);
        var body = await ReadResponseAsync(context);
        Assert.Contains("gateway_internal_error", body, StringComparison.Ordinal);
        Assert.DoesNotContain("private implementation detail", body, StringComparison.Ordinal);
        var record = Assert.Single(await ledger.GetRecentAsync());
        Assert.Equal(StatusCodes.Status500InternalServerError, record.FinalStatusCode);
        Assert.Equal(LogicalRequestStatus.Failed, record.FinalStatus);
        Assert.Empty(record.Attempts);
    }

    [Fact]
    public async Task Chat_Codex_transport_exception_is_a_502_upstream_error()
    {
        var executor = new ThrowingExecutor(new CodexTransportException(
            "codex_transport_failed", "private transport message", 1,
            new HttpRequestException("private inner detail"),
            [new UpstreamTransportAttempt(1, 0, 17, "connection_reset")]));
        var catalog = new GatewayCatalog();
        var provider = new Provider("oauth", "GPT OAuth", string.Empty, ProviderKind.CodexOAuth);
        var model = new ProviderModel("oauth-model", provider.Id, "gpt-upstream", publicModelId: "public-model");
        catalog.ReplaceAll([provider], [model], [ExposedModel.Direct("public-model", "Public", new DirectModelMapping(model.Id))]);
        var ledger = new InMemoryUsageLedger();
        var proxy = CreateProxy(catalog, provider, model, executor, ledger);
        var context = NewChatContext("{\"model\":\"public-model\",\"messages\":[{\"role\":\"user\",\"content\":\"Hi\"}]}");

        await proxy.ForwardAsync(context);

        Assert.Equal(StatusCodes.Status502BadGateway, context.Response.StatusCode);
        var body = await ReadResponseAsync(context);
        Assert.Contains("codex_transport_failed", body, StringComparison.Ordinal);
        Assert.DoesNotContain("private transport", body, StringComparison.Ordinal);
        Assert.Equal(StatusCodes.Status502BadGateway, Assert.Single(await ledger.GetRecentAsync()).FinalStatusCode);
    }

    [Fact]
    public async Task Chat_provider_deadline_returns_504()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var catalog = new GatewayCatalog();
        var provider = new Provider("provider", "Test Provider", "https://provider.example/v1", timeoutSeconds: 1);
        var model = new ProviderModel("oauth-model", provider.Id, "gpt-upstream", publicModelId: "public-model");
        catalog.ReplaceAll([provider], [model], [ExposedModel.Direct("public-model", "Public", new DirectModelMapping(model.Id))]);
        var ledger = new InMemoryUsageLedger();
        var proxy = CreateProxy(catalog, provider, model, new ThrowingExecutor(new InvalidOperationException("unused")), ledger,
            upstreamClient: new WaitingUpstreamClient(started));
        var context = NewChatContext("{\"model\":\"public-model\",\"messages\":[{\"role\":\"user\",\"content\":\"Hi\"}]}");

        await proxy.ForwardAsync(context).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(started.Task.IsCompletedSuccessfully);
        Assert.Equal(StatusCodes.Status504GatewayTimeout, context.Response.StatusCode);
        Assert.Contains("upstream_timeout", await ReadResponseAsync(context), StringComparison.Ordinal);
        Assert.Equal(StatusCodes.Status504GatewayTimeout, Assert.Single(await ledger.GetRecentAsync()).FinalStatusCode);
    }

    [Fact]
    public async Task Chat_client_cancellation_returns_499_and_records_cancelled_attempt()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var catalog = new GatewayCatalog();
        var provider = new Provider("provider", "Test Provider", "https://provider.example/v1", timeoutSeconds: null);
        var model = new ProviderModel("provider-model", provider.Id, "upstream-model", publicModelId: "public-model");
        catalog.ReplaceAll([provider], [model], [ExposedModel.Direct("public-model", "Public", new DirectModelMapping(model.Id))]);
        var ledger = new InMemoryUsageLedger();
        var proxy = CreateProxy(catalog, provider, model, new ThrowingExecutor(new InvalidOperationException("unused")), ledger,
            upstreamClient: new WaitingUpstreamClient(started));
        using var cancellation = new CancellationTokenSource();
        var context = NewChatContext("{\"model\":\"public-model\",\"messages\":[{\"role\":\"user\",\"content\":\"Hi\"}]}");
        context.RequestAborted = cancellation.Token;

        var forward = proxy.ForwardAsync(context);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        await forward.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(StatusCodes.Status499ClientClosedRequest, context.Response.StatusCode);
        var record = Assert.Single(await ledger.GetRecentAsync());
        Assert.Equal(StatusCodes.Status499ClientClosedRequest, record.FinalStatusCode);
        Assert.Equal(LogicalRequestStatus.Cancelled, record.FinalStatus);
        Assert.True(Assert.Single(record.Attempts).WasCancelled);
    }

    [Fact]
    public async Task Chat_provider_credential_binding_mismatch_keeps_503_code()
    {
        var catalog = new GatewayCatalog();
        var provider = new Provider("provider", "Test Provider", "https://provider.example/v1");
        var model = new ProviderModel("provider-model", provider.Id, "upstream-model", publicModelId: "public-model");
        catalog.ReplaceAll([provider], [model], [ExposedModel.Direct("public-model", "Public", new DirectModelMapping(model.Id))]);
        var ledger = new InMemoryUsageLedger();
        var credentials = new ThrowingCredentialResolver(
            new ProviderCredentialUnavailableException("provider_credential_binding_mismatch"));
        var proxy = CreateProxy(catalog, provider, model, new ThrowingExecutor(new InvalidOperationException("unused")),
            ledger, credentials);
        var context = NewChatContext("{\"model\":\"public-model\",\"messages\":[{\"role\":\"user\",\"content\":\"Hi\"}]}");

        await proxy.ForwardAsync(context);

        Assert.Equal(StatusCodes.Status503ServiceUnavailable, context.Response.StatusCode);
        Assert.Contains("provider_credential_binding_mismatch", await ReadResponseAsync(context), StringComparison.Ordinal);
        var record = Assert.Single(await ledger.GetRecentAsync());
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, record.FinalStatusCode);
        Assert.Empty(record.Attempts);
    }

    [Fact]
    public async Task Chat_invalid_json_remains_a_400_client_error()
    {
        var executor = new ThrowingExecutor(new InvalidOperationException("upstream must not run"));
        var catalog = new GatewayCatalog();
        var provider = new Provider("oauth", "GPT OAuth", string.Empty, ProviderKind.CodexOAuth);
        var model = new ProviderModel("oauth-model", provider.Id, "gpt-upstream", publicModelId: "public-model");
        catalog.ReplaceAll([provider], [model], [ExposedModel.Direct("public-model", "Public", new DirectModelMapping(model.Id))]);
        var ledger = new InMemoryUsageLedger();
        var proxy = CreateProxy(catalog, provider, model, executor, ledger);
        var context = NewChatContext("{");

        await proxy.ForwardAsync(context);

        Assert.Equal(StatusCodes.Status400BadRequest, context.Response.StatusCode);
        Assert.Contains("invalid_request_body", await ReadResponseAsync(context), StringComparison.Ordinal);
        Assert.Empty(Assert.Single(await ledger.GetRecentAsync()).Attempts);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Native_chat_records_partial_usage_and_aborts_only_an_incomplete_committed_stream(bool terminal)
    {
        var catalog = new GatewayCatalog();
        var provider = new Provider("provider", "Native Chat", "https://provider.example/v1");
        var model = new ProviderModel("provider-model", provider.Id, "upstream-model", publicModelId: "public-model");
        catalog.ReplaceAll([provider], [model], [ExposedModel.Direct("public-model", "Public", new DirectModelMapping(model.Id))]);
        var ledger = new InMemoryUsageLedger();
        var body = "data: " + """{"choices":[{"delta":{"content":"partial"},"finish_reason":null}],"usage":{"prompt_tokens":5,"completion_tokens":2,"total_tokens":7}}""" + "\n\n";
        if (terminal) body += "data: [DONE]\n\n";
        var executor = new ThrowingExecutor(new InvalidOperationException("OAuth must not run"));
        var proxy = CreateProxy(catalog, provider, model, executor, ledger, upstreamClient: new NativeSseUpstream(body));
        var context = NewChatContext("""{"model":"public-model","messages":[{"role":"user","content":"Hi"}],"stream":true}""");
        context.Features.Set<IHttpResponseFeature>(new CommittedChatResponseFeature());
        var lifetime = new ChatRequestLifetimeFeature();
        context.Features.Set<IHttpRequestLifetimeFeature>(lifetime);

        await proxy.ForwardAsync(context);

        Assert.Equal(terminal ? 0 : 1, lifetime.AbortCount);
        Assert.Contains("partial", await ReadResponseAsync(context), StringComparison.Ordinal);
        var record = Assert.Single(await ledger.GetRecentAsync());
        Assert.Equal(terminal ? 200 : 502, record.FinalStatusCode);
        Assert.Equal(terminal ? LogicalRequestStatus.Succeeded : LogicalRequestStatus.Failed, record.FinalStatus);
        Assert.Equal(7L, Assert.Single(record.Attempts).Tokens.TotalTokens);
    }

    private sealed class NativeSseUpstream(string body) : IUpstreamClient
    {
        public Task<UpstreamResponse> SendAsync(UpstreamRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(new UpstreamResponse(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "text/event-stream")
            }));
    }

    private sealed class CommittedChatResponseFeature : HttpResponseFeature
    {
        public override bool HasStarted => true;
    }

    private sealed class ChatRequestLifetimeFeature : IHttpRequestLifetimeFeature
    {
        public CancellationToken RequestAborted { get; set; }
        public int AbortCount { get; private set; }
        public void Abort()
        {
            AbortCount++;
            RequestAborted = new CancellationToken(canceled: true);
        }
    }

    [Fact]
    public async Task Single_key_chat_and_native_messages_share_the_provider_queue()
    {
        var catalog = new GatewayCatalog();
        var provider = new Provider("provider", "Native Messages", "https://provider.example/v1",
            testConcurrency: 1, protocol: UpstreamProtocol.AnthropicMessages);
        var model = new ProviderModel("provider-model", provider.Id, "upstream-model", publicModelId: "public-model");
        catalog.ReplaceAll([provider], [model], [ExposedModel.Direct("public-model", "Public", new DirectModelMapping(model.Id))]);
        var gate = new TestConcurrencyGate();
        var ledger = new InMemoryUsageLedger();
        var executor = new ThrowingExecutor(new InvalidOperationException("OAuth must not run"));
        var chat = CreateProxy(catalog, provider, model, executor, ledger, providerAdmissionGate: gate);
        var audit = new NoopAuditSink();
        var upstream = new UnusedUpstreamClient();
        var credentials = new UnusedCredentialResolver();
        var runtime = (GatewayRuntimeConfiguration)RuntimeHelpers.GetUninitializedObject(typeof(GatewayRuntimeConfiguration));
        SetField(runtime, "_snapshots", new GatewayRuntimeSnapshotStore(new HttpContextAccessor()));
        var messages = new AnthropicMessagesProxy(catalog, new FixedModelRouter(catalog), credentials, upstream, ledger, audit,
            chat, new AnthropicRaceMessagesRelay(new RaceExecutionService(catalog, credentials, upstream,
                new MeaningfulOutputDetector(), audit, ledger, gate, runtime)), runtime, gate);
        using var occupied = await gate.AcquireAsync(provider.Id, 1, CancellationToken.None);
        using var cts = new CancellationTokenSource();
        var queued = Enumerable.Range(0, ProviderAdmissionGate.MaxQueuedRequestsPerProvider)
            .Select(_ => gate.TryAcquireAsync(provider.Id, 1, ProviderAdmissionGate.MaxQueuedRequestsPerProvider, cts.Token)!)
            .ToArray();
        const string body = """{"model":"public-model","messages":[{"role":"user","content":"Hi"}]}""";
        var chatContext = NewChatContext(body);
        var messagesContext = NewChatContext(body);
        try
        {
            await chat.ForwardAsync(chatContext).WaitAsync(TimeSpan.FromSeconds(4));
            await messages.ForwardAsync(messagesContext, body, "public-model").WaitAsync(TimeSpan.FromSeconds(4));

            Assert.Equal(429, chatContext.Response.StatusCode);
            Assert.Contains("provider_queue_full", await ReadResponseAsync(chatContext), StringComparison.Ordinal);
            Assert.Equal(429, messagesContext.Response.StatusCode);
            Assert.Contains("rate_limit_error", await ReadResponseAsync(messagesContext), StringComparison.Ordinal);
            Assert.Empty(Assert.Single(await ledger.GetRecentAsync()).Attempts);
        }
        finally
        {
            cts.Cancel();
            foreach (var waiter in queued)
                await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => { await waiter; });
        }
    }

    private static CodexChatCompletionsAdapter CreateAdapter(ICodexResponsesExecutor executor)
    {
        var repository = new FakeCredentialRepository();
        return new CodexChatCompletionsAdapter(executor, new CodexAccountResolver(repository));
    }

    private static ChatCompletionProxy CreateProxy(
        GatewayCatalog catalog,
        Provider provider,
        ProviderModel model,
        ICodexResponsesExecutor executor,
        InMemoryUsageLedger ledger,
        IProviderCredentialResolver? credentialResolver = null,
        IUpstreamClient? upstreamClient = null,
        TestConcurrencyGate? providerAdmissionGate = null)
    {
        var runtime = (GatewayRuntimeConfiguration)RuntimeHelpers.GetUninitializedObject(typeof(GatewayRuntimeConfiguration));
        SetField(runtime, "_snapshots", new GatewayRuntimeSnapshotStore(new HttpContextAccessor()));
        var audit = new NoopAuditSink();
        var upstream = upstreamClient ?? new UnusedUpstreamClient();
        credentialResolver ??= new UnusedCredentialResolver();
        var codex = CreateAdapter(executor);
        var antigravity = new AntigravityChatCompletionsAdapter(
            new UnusedHttpClientFactory(),
            (AntigravityOAuthAccountResolver)RuntimeHelpers.GetUninitializedObject(typeof(AntigravityOAuthAccountResolver)),
            new UnusedTokenCoordinator(),
            AntigravityOAuthOptions.CreateDefault());
        var race = new RaceExecutionService(
            catalog,
            credentialResolver,
            upstream,
            new MeaningfulOutputDetector(),
            audit,
            ledger,
            providerAdmissionGate ?? new TestConcurrencyGate(),
            runtime);
        return new ChatCompletionProxy(
            catalog,
            new FixedModelRouter(catalog),
            upstream,
            credentialResolver,
            audit,
            new MeaningfulOutputDetector(),
            ledger,
            race,
            runtime,
            new DeepSeekReasoningCache(),
            codex,
            new ChatCompletionsResponsesAdapter(upstream),
            antigravity,
            providerAdmissionGate: providerAdmissionGate);
    }

    private static DefaultHttpContext NewChatContext(string body)
    {
        var context = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider(),
            Response = { Body = new MemoryStream() }
        };
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        context.Request.ContentLength = context.Request.Body.Length;
        return context;
    }

    private static async Task<string> ReadResponseAsync(HttpContext context)
    {
        context.Response.Body.Position = 0;
        return await new StreamReader(context.Response.Body).ReadToEndAsync();
    }

    private static void SetField(object target, string name, object value)
        => target.GetType().GetField(name, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(target, value);

    private sealed class FakeExecutor(
        Func<string, string> responseFactory,
        string? accountScope = null,
        IReadOnlyList<UpstreamTransportAttempt>? transportAttempts = null,
        bool upstreamRequestSent = true,
        HttpStatusCode statusCode = HttpStatusCode.OK) : ICodexResponsesExecutor
    {
        public List<string> Payloads { get; } = [];
        public string? LastSessionId { get; private set; }
        public CodexExecutionCapture? LastExecutionCapture { get; private set; }

        public Task<UpstreamResponse> ExecuteAsync(Provider provider, string accountId, string rawJson, bool streaming,
            bool useFastMode, bool allowTransportRetry, CodexExecutionCapture? executionCapture, string? sessionId,
            CancellationToken cancellationToken = default)
        {
            LastSessionId = sessionId;
            LastExecutionCapture = executionCapture;
            if (executionCapture is not null)
            {
                executionCapture.OAuthAccountScopeKey = accountScope ??
                    OAuthAccountScopeKey.FromCodexIdentity("chatgpt-account", "subject");
                executionCapture.UpstreamRequestSent = upstreamRequestSent;
                if (!upstreamRequestSent) executionCapture.FailureReason = "codex_quota_protection_blocked";
                foreach (var attempt in transportAttempts ?? []) executionCapture.Attempts.Add(attempt);
            }
            if (!upstreamRequestSent)
            {
                return Task.FromResult(new UpstreamResponse(new HttpResponseMessage(statusCode)
                {
                    Content = new StringContent("{\"error\":{\"code\":\"codex_quota_protection_blocked\"}}", Encoding.UTF8, "application/json")
                }));
            }
            return ((ICodexResponsesExecutor)this).ExecuteAsync(provider, accountId, rawJson, streaming, useFastMode, cancellationToken);
        }

        public Task<UpstreamResponse> ExecuteAsync(
            Provider provider,
            string accountId,
            string rawJson,
            bool streaming,
            CancellationToken cancellationToken = default)
        {
            Payloads.Add(rawJson);
            var message = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseFactory(rawJson), Encoding.UTF8, streaming ? "text/event-stream" : "application/json")
            };
            return Task.FromResult(new UpstreamResponse(message));
        }
    }

    private sealed class ThrowingExecutor(Exception exception) : ICodexResponsesExecutor
    {
        public Task<UpstreamResponse> ExecuteAsync(Provider provider, string accountId, string rawJson, bool streaming,
            bool useFastMode, bool allowTransportRetry, CodexExecutionCapture? executionCapture, string? sessionId,
            CancellationToken cancellationToken = default)
            => Task.FromException<UpstreamResponse>(exception);

        public Task<UpstreamResponse> ExecuteAsync(Provider provider, string accountId, string rawJson, bool streaming,
            CancellationToken cancellationToken = default)
            => Task.FromException<UpstreamResponse>(exception);
    }

    private sealed class WaitingExecutor(TaskCompletionSource started) : ICodexResponsesExecutor
    {
        public async Task<UpstreamResponse> ExecuteAsync(Provider provider, string accountId, string rawJson,
            bool streaming, bool useFastMode, bool allowTransportRetry, CodexExecutionCapture? executionCapture,
            string? sessionId, CancellationToken cancellationToken = default)
        {
            if (executionCapture is not null) executionCapture.UpstreamRequestSent = true;
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("unreachable");
        }

        public Task<UpstreamResponse> ExecuteAsync(Provider provider, string accountId, string rawJson,
            bool streaming, CancellationToken cancellationToken = default)
            => Task.FromException<UpstreamResponse>(new NotSupportedException());
    }

    private sealed class WaitingUpstreamClient(TaskCompletionSource started) : IUpstreamClient
    {
        public async Task<UpstreamResponse> SendAsync(UpstreamRequest request, CancellationToken cancellationToken = default)
        {
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("unreachable");
        }
    }

    private sealed class NoopAuditSink : IAuditSink
    {
        public void Record(AuditEvent auditEvent) { }
    }

    private sealed class UnusedCredentialResolver : IProviderCredentialResolver
    {
        public string GetProviderApiKey(string providerId) => "unused";
    }

    private sealed class ThrowingCredentialResolver(Exception exception) : IProviderCredentialResolver
    {
        public string GetProviderApiKey(string providerId) => throw exception;
    }

    private sealed class UnusedUpstreamClient : IUpstreamClient
    {
        public Task<UpstreamResponse> SendAsync(UpstreamRequest request, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("The Codex OAuth path should not use the generic upstream client.");
    }

    private sealed class UnusedHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    private sealed class UnusedTokenCoordinator : IOAuthTokenCoordinator
    {
        public Task<OAuthAccessTokenLease> AcquireAsync(string accountId, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("The Codex OAuth path should not use the Antigravity token coordinator.");

        public Task InvalidateAsync(string accountId, OAuthInvalidationReason reason, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("The Codex OAuth path should not use the Antigravity token coordinator.");
    }

    private sealed class FakeCredentialRepository : IOAuthCredentialRepository
    {
        private static readonly OAuthAccount Account = new(
            "account",
            "oauth",
            OAuthProviderKind.Codex,
            "GPT OAuth",
            "user@example.test",
            "subject",
            true,
            OAuthAccountState.Ready,
            DateTimeOffset.UtcNow.AddHours(1),
            null,
            null,
            null,
            null,
            null,
            "{}");

        public Task<OAuthAccount?> FindAccountAsync(string accountId, CancellationToken cancellationToken = default)
            => Task.FromResult<OAuthAccount?>(Account);

        public Task<OAuthCredential?> GetCredentialAsync(string accountId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task SaveAsync(OAuthAccount account, OAuthCredential credential, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task UpdateCredentialAsync(OAuthCredential credential, long expectedRevision, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task UpdateAccountStateAsync(string accountId, OAuthAccountState state, string? errorCode = null, DateTimeOffset? cooldownUntilUtc = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task DeleteAsync(string accountId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }
}
