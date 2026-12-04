using System.Net;
using System.Text;
using LLMGateway.Core;
using LLMGateway.Core.Usage;
using LLMGateway.Providers;
using LLMGateway.Server;
using LLMGateway.Server.Testing;
using Microsoft.AspNetCore.Http;

namespace LLMGateway.Tests;

public sealed class PipelineSharedComponentsTests
{
    [Fact]
    public void Upstream_protocol_resolver_preserves_kind_overrides_and_model_overrides()
    {
        var acp = new Provider("acp", "ACP", string.Empty, ProviderKind.AcpAgent, protocol: UpstreamProtocol.Responses);
        var senseLegacy = new Provider("sl", "SenseLegacy", "https://example.test/v1", ProviderKind.SenseNovaLegacyApiKey, protocol: UpstreamProtocol.Responses);
        var senseResp = new Provider("sr", "SenseResp", "https://example.test/v1", ProviderKind.SenseNovaResponsesApiKey, protocol: UpstreamProtocol.ChatCompletions);
        var standard = new Provider("std", "Standard", "https://example.test/v1", protocol: UpstreamProtocol.ChatCompletions);

        var baseModel = new ProviderModel("m1", "std", "gpt-a");
        var overrideModel = new ProviderModel("m2", "std", "gpt-b", protocolOverride: UpstreamProtocol.AnthropicMessages);

        Assert.Equal(UpstreamProtocol.ChatCompletions, UpstreamProtocolResolver.Resolve(acp, baseModel));
        Assert.Equal(UpstreamProtocol.ChatCompletions, UpstreamProtocolResolver.Resolve(senseLegacy, baseModel));
        Assert.Equal(UpstreamProtocol.Responses, UpstreamProtocolResolver.Resolve(senseResp, baseModel));
        Assert.Equal(UpstreamProtocol.ChatCompletions, UpstreamProtocolResolver.Resolve(standard, baseModel));
        Assert.Equal(UpstreamProtocol.AnthropicMessages, UpstreamProtocolResolver.Resolve(standard, overrideModel));
    }

    [Fact]
    public void Direct_route_resolver_separates_disabled_model_provider_and_capability_failures()
    {
        var catalog = new GatewayCatalog();
        var enabledProvider = new Provider("p-ok", "OK", "https://example.test/v1", isEnabled: true);
        var disabledProvider = new Provider("p-off", "Off", "https://example.test/v1", isEnabled: false);

        var textOnly = new ProviderModel(
            "pm-text",
            "p-ok",
            "upstream-text",
            CapabilityProfile.FromStates(new Dictionary<Capability, CapabilityState>
            {
                [Capability.TextGeneration] = CapabilityState.Supported,
                [Capability.Vision] = CapabilityState.Unsupported
            }),
            isEnabled: true);
        var disabledModel = new ProviderModel("pm-off", "p-ok", "upstream-off", isEnabled: false);
        var orphanedModel = new ProviderModel("pm-orphan", "p-off", "upstream-orphan", isEnabled: true);

        var exposed = ExposedModel.Direct("pub-text", "Text", new DirectModelMapping("pm-text"));
        catalog.ReplaceAll([enabledProvider, disabledProvider], [textOnly, disabledModel, orphanedModel], [exposed]);

        var router = new FixedModelRouter(catalog);

        var disabledModelRes = DirectRouteResolver.ValidateProviderTarget(catalog, exposed, disabledModel, enabledProvider, "u");
        Assert.Equal(DirectRouteFailureReason.ProviderModelUnavailable, disabledModelRes.FailureReason);

        var capabilityRes = DirectRouteResolver.ResolveViaRouter(
            catalog, router, "pub-text", new CapabilityRequirements([Capability.Vision]), checkCapabilities: true);
        Assert.Equal(DirectRouteFailureReason.CapabilityMismatch, capabilityRes.FailureReason);

        var disabledProviderRes = DirectRouteResolver.ValidateProviderTarget(catalog, null, orphanedModel, null, "u");
        Assert.Equal(DirectRouteFailureReason.ProviderUnavailable, disabledProviderRes.FailureReason);

        var validRes = DirectRouteResolver.ResolveViaRouter(
            catalog, router, "pub-text", new CapabilityRequirements(), checkCapabilities: true);
        Assert.True(validRes.IsResolved);
        Assert.Equal("upstream-text", validRes.UpstreamModelId);
        Assert.Equal(UpstreamProtocol.ChatCompletions, validRes.EffectiveProtocol);
    }

    [Fact]
    public void Sse_frame_buffer_handles_split_crlf_lf_and_parses_events()
    {
        using var buffer = new SseFrameBuffer();
        buffer.Append("event: response.output_text.delta\r\ndata: hello\r\n"u8);
        Assert.False(buffer.TryTakeFrame(out _));

        buffer.Append("\r\ndata: {\"type\":\"done\"}\n\ntail"u8);

        Assert.True(buffer.TryTakeFrame(out var firstBytes));
        var first = SseFrameBuffer.TryParseEvent(Encoding.UTF8.GetString(firstBytes));
        Assert.NotNull(first);
        Assert.Equal("response.output_text.delta", first!.Event);
        Assert.Equal("hello", first.Data);

        Assert.True(buffer.TryTakeFrame(out var secondBytes));
        var second = SseFrameBuffer.TryParseEvent(Encoding.UTF8.GetString(secondBytes));
        Assert.NotNull(second);
        Assert.Equal("{\"type\":\"done\"}", second!.Data);

        Assert.False(buffer.TryTakeFrame(out _));
        Assert.Equal("tail", Encoding.UTF8.GetString(buffer.DrainRemaining()));
        Assert.Equal(0, buffer.Length);
    }

    [Fact]
    public void Bounded_write_memory_stream_enforces_limit_with_caller_exception()
    {
        using var stream = new BoundedWriteMemoryStream(4, () => new InvalidOperationException("cap"));
        stream.Write("ab"u8);
        Assert.Throws<InvalidOperationException>(() => stream.Write("cde"u8));
        Assert.Throws<InvalidOperationException>(() => stream.SetLength(5));
    }

    [Fact]
    public async Task Bounded_write_memory_stream_enforces_limit_async()
    {
        await using var stream = new BoundedWriteMemoryStream(3, () => new InvalidDataException("over"));
        await Assert.ThrowsAsync<InvalidDataException>(() => stream.WriteAsync("abcd"u8.ToArray()).AsTask());
    }

    [Fact]
    public void OpenAi_stream_signals_distinguish_terminal_meaningful_and_error_events()
    {
        Assert.True(OpenAiStreamSignals.IsMeaningfulChatDelta("""{"choices":[{"delta":{"content":"hi"}}]}"""));
        Assert.False(OpenAiStreamSignals.IsMeaningfulChatDelta("""{"choices":[{"delta":{"role":"assistant"}}]}"""));
        Assert.True(OpenAiStreamSignals.IsTerminalChatEvent("[DONE]"));
        Assert.True(OpenAiStreamSignals.IsTerminalChatEvent("""{"choices":[{"finish_reason":"stop"}]}"""));
        Assert.False(OpenAiStreamSignals.IsTerminalChatEvent("""{"choices":[{"finish_reason":null}]}"""));
        Assert.True(OpenAiStreamSignals.IsRaceErrorEvent(new ServerSentEvent("""{"error":{"message":"bad"}}""")));
        Assert.True(OpenAiStreamSignals.IsRaceTerminalEvent(new ServerSentEvent("""{"type":"response.completed"}""", "response.completed")));
        Assert.False(OpenAiStreamSignals.IsRaceTerminalEvent(new ServerSentEvent("""{"choices":[{"finish_reason":null}]}""")));
    }

    [Fact]
    public void Synthetic_http_context_factory_respects_header_opt_in_and_caller_partition()
    {
        var source = new DefaultHttpContext();
        source.Request.Headers.Authorization = "Bearer test-token";
        source.Request.Headers["x-api-key"] = "ant-key";
        source.Request.Headers["x-session-id"] = "sess-1";
        var caller = GatewayAuthenticationPartition.ForLocalApiKey("k1");
        GatewayAuthenticationPartitionAccessor.Set(source, caller);

        var withoutKey = SyntheticHttpContextFactory.CreateForwardedChatContext(source, "{\"model\":\"m\"}", includeApiKey: false);
        Assert.Equal("Bearer test-token", withoutKey.Request.Headers.Authorization.ToString());
        Assert.False(withoutKey.Request.Headers.ContainsKey("x-api-key"));
        Assert.Equal("sess-1", withoutKey.Request.Headers["x-session-id"].ToString());
        Assert.Equal(caller, GatewayAuthenticationPartitionAccessor.Get(withoutKey));

        var withKey = SyntheticHttpContextFactory.CreateForwardedChatContext(source, "{\"model\":\"m\"}", includeApiKey: true);
        Assert.Equal("ant-key", withKey.Request.Headers["x-api-key"].ToString());
    }

    [Fact]
    public void Upstream_send_budget_and_retry_helper_bound_attempts_and_classify_response_ended()
    {
        var budget = new UpstreamSendBudget(2);
        Assert.True(budget.HasRemaining);
        Assert.True(budget.TryBegin(out var a1));
        Assert.Equal(1, a1);
        Assert.True(budget.TryBegin(out var a2));
        Assert.Equal(2, a2);
        Assert.False(budget.HasRemaining);
        Assert.False(budget.TryBegin(out var exhausted));
        Assert.Equal(2, exhausted);

        var responseEnded = new HttpRequestException(HttpRequestError.ResponseEnded, "ended");
        var wrapped = new IOException("outer", responseEnded);
        var other = new HttpRequestException(HttpRequestError.NameResolutionError, "dns");
        Assert.True(UpstreamTransportRetryHelper.IsResponseEnded(wrapped));
        Assert.False(UpstreamTransportRetryHelper.IsResponseEnded(other));
        Assert.Equal("ResponseEnded", UpstreamTransportRetryHelper.GetHttpRequestFailureReason(responseEnded));
        Assert.Equal(TimeSpan.FromSeconds(1), UpstreamTransportRetryHelper.GetResponseEndedRetryDelay(1));
        Assert.Equal(TimeSpan.FromSeconds(2), UpstreamTransportRetryHelper.GetResponseEndedRetryDelay(5));
    }

    [Fact]
    public async Task Provider_admission_gate_enforces_queue_cap_and_releases_slot()
    {
        var gate = new TestConcurrencyGate();
        var provider = new Provider("p-admit", "Admit", "https://example.test/v1", isEnabled: true, testConcurrency: 1);

        var (first, queueFull1) = await ProviderAdmissionGate.TryAcquireAsync(provider, gate, CancellationToken.None);
        Assert.NotNull(first);
        Assert.False(queueFull1);

        var queued = new List<Task<(IDisposable? Lease, bool QueueFull)>>();
        for (var i = 0; i < ProviderAdmissionGate.MaxQueuedRequestsPerProvider; i++)
        {
            queued.Add(ProviderAdmissionGate.TryAcquireAsync(provider, gate, CancellationToken.None));
        }

        var (rejected, queueFullRejected) = await ProviderAdmissionGate.TryAcquireAsync(provider, gate, CancellationToken.None);
        Assert.Null(rejected);
        Assert.True(queueFullRejected);

        first!.Dispose();
        var pending = queued.ToList();
        while (pending.Count > 0)
        {
            var finished = await Task.WhenAny(pending);
            pending.Remove(finished);
            var item = await finished;
            Assert.False(item.QueueFull);
            Assert.NotNull(item.Lease);
            item.Lease!.Dispose();
        }
    }
}
