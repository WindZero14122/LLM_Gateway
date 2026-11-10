using System.Text.Json.Nodes;
using LLMGateway.Providers.WorkBuddy;

namespace LLMGateway.Tests;

public sealed class WorkBuddyChannelContractTests
{
    [Fact]
    public void Codex_cli_identity_is_adapted_without_changing_permissions_or_user_data()
    {
        const string identity = "You are a coding agent running in the Codex CLI, a terminal-based coding assistant. Codex CLI is an open source project led by OpenAI.";
        const string tail = " You are expected to be precise, safe, and helpful.\r\nSandbox: read-only. Keep all approvals.";
        var source = new JsonObject { ["messages"] = new JsonArray(new JsonObject { ["role"] = "system", ["content"] = identity + tail }, new JsonObject { ["role"] = "user", ["content"] = identity }) };
        var result = WorkBuddyRequestAdapter.NormalizeRequestDetailed(source.ToJsonString());
        var output = JsonNode.Parse(result.Json)!;
        Assert.Equal("You are a coding assistant running in a terminal." + tail, output["messages"]![0]!["content"]!.GetValue<string>());
        Assert.True(JsonNode.DeepEquals(source["messages"]![1], output["messages"]![1]));
        Assert.Equal(1, result.IdentityRuleHits["codex_cli_identity"]);
        Assert.Equal(result.Json, WorkBuddyRequestAdapter.NormalizeRequest(result.Json));
    }

    [Fact]
    public void Gui_identity_prefix_is_adapted_when_later_prose_contains_inline_code()
    {
        const string tail = " whose URL the runtime context names. Use `pnpm run dev:web` from this checkout; do not start a replacement server.";
        const string prefix = "You are interacting with the user through the DeepSeek Harness Web GUI";
        var hits = new Dictionary<string, int>();
        var actual = WorkBuddyIdentityAdapter.Adapt(prefix + tail, hits);
        Assert.Equal("You are interacting with the user through the host application's Web GUI" + tail, actual);
        Assert.Equal(1, hits["dsh_gui_identity"]);
        Assert.Equal(actual, WorkBuddyIdentityAdapter.Adapt(actual, new Dictionary<string, int>()));
    }

    [Theory]
    [InlineData("`You are interacting with the user through the DeepSeek Harness Web GUI`")]
    [InlineData("> You are interacting with the user through the DeepSeek Harness Web GUI using `pnpm`.")]
    [InlineData("```text\nYou are interacting with the user through the DeepSeek Harness Web GUI using `pnpm`.\n```")]
    [InlineData("You are a coding agent powered by the `example` model.")]
    public void Identity_examples_and_inline_identity_code_remain_unchanged(string text)
    {
        var hits = new Dictionary<string, int>();
        Assert.Equal(text, WorkBuddyIdentityAdapter.Adapt(text, hits));
        Assert.Empty(hits);
    }

    [Theory]
    [InlineData(WorkBuddyRequestPurpose.Chat, "SaaS")]
    [InlineData(WorkBuddyRequestPurpose.Catalog, "WorkBuddy")]
    [InlineData(WorkBuddyRequestPurpose.Refresh, "WorkBuddy")]
    public void Header_profiles_are_idempotent_and_preserve_account_metadata(WorkBuddyRequestPurpose purpose, string product)
    {
        using var request = new HttpRequestMessage();
        var options = WorkBuddyOAuthOptions.CreateDefault();
        WorkBuddyRequestHeaders.Apply(request, options, purpose);
        WorkBuddyRequestHeaders.Apply(request, options, purpose, "user", "department");
        Assert.Equal(product, Assert.Single(request.Headers.GetValues("X-Product")));
        Assert.Equal("user", Assert.Single(request.Headers.GetValues("X-User-Id")));
        Assert.Equal("department", Assert.Single(request.Headers.GetValues("X-Domain")));
        Assert.False(request.Headers.Contains("X-No-User-Id"));
        Assert.False(request.Headers.Contains("X-No-Department-Info"));
        Assert.Equal(purpose == WorkBuddyRequestPurpose.Catalog ? options.ProductUserAgent : options.ClientUserAgent, string.Join(" ", request.Headers.GetValues("User-Agent")));
    }

    [Theory]
    [InlineData("{\"code\":11128}", true)]
    [InlineData("{\"error\":{\"data\":{\"code\":\"11128\"}}}", true)]
    [InlineData("{\"data\":{\"code\":11128}}", true)]
    [InlineData("{\"code\":0}", false)]
    [InlineData("{\"messages\":[{\"code\":11128}]}", false)]
    [InlineData("{\"choices\":[{\"delta\":{\"content\":\"11128\"}}]}", false)]
    [InlineData("not json", false)]
    public void Business_error_parser_only_reads_error_envelopes(string json, bool rejected)
    {
        Assert.Equal(rejected, WorkBuddyUpstreamErrorParser.TryParse(json, out var error));
        if (rejected) Assert.Equal("workbuddy_channel_rejected", error!.GatewayCode);
    }

    [Fact]
    public void Identity_adaptation_preserves_business_data_and_is_idempotent()
    {
        var input = new JsonObject
        {
            ["messages"] = new JsonArray(
                new JsonObject { ["role"] = "system", ["content"] = "You are Codex, an agent based on GPT-6. Keep permissions.\n```\nYou are an AI agent powered by DeepSeek Harness.\n```\n> You are Claude Code, Anthropic's official CLI for Claude." },
                new JsonObject { ["role"] = "user", ["content"] = "You are Codex, an agent based on GPT-6." },
                new JsonObject { ["role"] = "tool", ["tool_call_id"] = "Codex-call", ["content"] = "Codex C:\\Codex\\code.cs" }),
            ["tools"] = new JsonArray(new JsonObject { ["description"] = "Codex", ["parameters"] = new JsonObject { ["Codex"] = "DSH" } })
        };
        var first = WorkBuddyRequestAdapter.NormalizeRequestDetailed(input.ToJsonString());
        var output = JsonNode.Parse(first.Json)!;
        Assert.Contains("Keep permissions.", output["messages"]![0]!["content"]!.GetValue<string>());
        Assert.Contains("```\nYou are an AI agent powered by DeepSeek Harness.", output["messages"]![0]!["content"]!.GetValue<string>());
        Assert.True(JsonNode.DeepEquals(input["messages"]![1], output["messages"]![1]));
        Assert.True(JsonNode.DeepEquals(input["messages"]![2], output["messages"]![2]));
        Assert.True(JsonNode.DeepEquals(input["tools"], output["tools"]));
        Assert.Equal(1, first.IdentityRuleHits["codex_identity"]);
        Assert.Equal(first.Json, WorkBuddyRequestAdapter.NormalizeRequest(first.Json));
    }
}
