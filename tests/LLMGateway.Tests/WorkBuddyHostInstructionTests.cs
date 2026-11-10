using System.Text.Json.Nodes;
using LLMGateway.Providers.WorkBuddy;

namespace LLMGateway.Tests;

public sealed class WorkBuddyHostInstructionTests
{
    private const string Identity = "You are an AI agent powered by DeepSeek Harness.";
    private const string PathRule = "Tokens prefixed with @ are paths the user explicitly referenced. Relative paths resolve from the workspace root; absolute paths identify files or directories on the host. A trailing slash marks a directory: list it when its contents matter. Anything else is a file: use the read tool when its contents are needed, and do not claim to have inspected it before reading. @\"...\" quotes a path containing spaces.";

    [Theory]
    [InlineData("\n", false)]
    [InlineData("\r\n", true)]
    public void Known_dsh_system_instruction_is_portable_and_preserves_every_other_message(string newline, bool parts)
    {
        var system = Identity + newline + newline + PathRule + newline + newline + "Keep sandbox approval and permissions unchanged.";
        var input = new JsonObject
        {
            ["messages"] = new JsonArray(
                new JsonObject { ["role"] = "system", ["content"] = parts ? new JsonArray(new JsonObject { ["type"] = "text", ["text"] = system }) : JsonValue.Create(system) },
                new JsonObject { ["role"] = "user", ["content"] = system },
                new JsonObject { ["role"] = "assistant", ["content"] = PathRule },
                new JsonObject { ["role"] = "tool", ["tool_call_id"] = "call-path", ["content"] = system }),
            ["tools"] = new JsonArray(new JsonObject { ["type"] = "function", ["function"] = new JsonObject { ["name"] = "read", ["description"] = PathRule, ["parameters"] = new JsonObject { ["type"] = "object" } } })
        };
        var result = WorkBuddyRequestAdapter.NormalizeRequestDetailed(input.ToJsonString());
        var output = JsonNode.Parse(result.Json)!;
        var content = parts ? output["messages"]![0]!["content"]![0]!["text"]!.GetValue<string>() : output["messages"]![0]!["content"]!.GetValue<string>();
        Assert.DoesNotContain(PathRule, content);
        Assert.Contains("putting @ before its path", content);
        Assert.Contains("relative references against the workspace root", content);
        Assert.Contains("absolute references as host paths", content);
        Assert.Contains("final slash denotes a directory", content);
        Assert.Contains("read it when its contents are needed", content);
        Assert.Contains("Only claim to have inspected a file after reading it", content);
        Assert.Contains("@\"...\"", content);
        Assert.EndsWith(newline + newline + "Keep sandbox approval and permissions unchanged.", content);
        for (var i = 1; i < 4; i++) Assert.True(JsonNode.DeepEquals(input["messages"]![i], output["messages"]![i]));
        Assert.True(JsonNode.DeepEquals(input["tools"], output["tools"]));
        Assert.Equal(1, result.InstructionRuleHits["dsh_path_reference"]);
        Assert.Equal(result.Json, WorkBuddyRequestAdapter.NormalizeRequest(result.Json));
    }

    [Theory]
    [InlineData("no-dsh")]
    [InlineData("changed-rule")]
    [InlineData("quote")]
    [InlineData("backticks")]
    [InlineData("tildes")]
    public void Unrecognized_or_quoted_instructions_are_preserved(string profile)
    {
        var text = profile switch
        {
            "no-dsh" => PathRule,
            "changed-rule" => Identity + "\n\n" + PathRule + " Additional user instruction.",
            "quote" => Identity + "\n\n> " + PathRule,
            "backticks" => Identity + "\n\n```text\n" + PathRule + "\n```",
            _ => Identity + "\n\n~~~text\n" + PathRule + "\n~~~"
        };
        var hits = new Dictionary<string, int>();
        Assert.Equal(text, WorkBuddyHostInstructionAdapter.AdaptDshSystem(text, hits));
        Assert.Empty(hits);
    }
}
