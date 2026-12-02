using System.Text.Json;
using System.Text.RegularExpressions;
using LLMGateway.Core;

namespace LLMGateway.Server;

internal static class CodexCompactionEvidence
{
    private const string ReleaseScope = "Release; input revision not recorded";
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(50);
    private static readonly Regex ExitCode = Create(@"\A(?:Chunk ID: [^\r\n]+\r?\n)?(?:Wall time: [^\r\n]+\r?\n)?Process exited with code (?<exit>-?\d+)\s*(?:\r?\n|\z)");
    private static readonly Regex PassCount = Create(@"(?<passed>\d{1,7})\s*/\s*(?<total>\d{1,7})|Passed:\s*(?<passed>\d{1,7}).{0,96}?Total:\s*(?<total>\d{1,7})|\u5df2\u901a\u8fc7\s*[:\uff1a]\s*(?<passed>\d{1,7}).{0,96}?\u603b\u8ba1\s*[:\uff1a]\s*(?<total>\d{1,7})");
    private static readonly Regex ReleaseConfig = Create("""(?:^|\s)(?:-c|--configuration)(?:\s+|=)["']?Release\b""");
    private static readonly Regex TestCommand = Create(@"^\s*dotnet(?:\.exe)?\s+test\b");
    private static readonly Regex BuildCommand = Create(@"^\s*dotnet(?:\.exe)?\s+build\b");
    private static readonly Regex InstallerCommand = Create(@"^\s*(?:pwsh(?:\.exe)?\s+-File\s+)?[.\\/]*eng[\\/]Build-Installer\.ps1\b");

    internal static ResumeCheckpoint Extract(JsonElement input, IReadOnlyList<ResumeCheckpoint> previous, ResumeCheckpoint? model)
    {
        var prior = previous.LastOrDefault();
        var user = new Queue<string>();
        var assistant = new Queue<string>();
        var gates = new Dictionary<(string Key, string Scope), ResumeGate>();
        var calls = new Dictionary<string, (string Type, string? Command)>(StringComparer.Ordinal);
        var repeatedCalls = new HashSet<string>(StringComparer.Ordinal);
        var matched = new HashSet<string>(StringComparer.Ordinal);
        foreach (var gate in prior?.Gates ?? []) Set(gate);
        foreach (var gate in model?.Gates ?? [])
        {
            var reported = gate with { Evidence = new ResumeEvidence("model-reported", gate.Evidence.Detail) };
            if (!gates.ContainsKey((reported.Key, reported.Scope))) Set(reported);
        }

        if (input.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in input.EnumerateArray())
            {
                var type = Read(item, "type");
                if (type is "message" or null)
                {
                    var role = Read(item, "role");
                    if (role is not ("user" or "assistant")) continue;
                    var text = Message(item);
                    if (text.Length == 0 || IsReplayProjection(text)) continue;
                    Push(role == "user" ? user : assistant, text, role == "user" ? 8 : 4);
                    if (role == "assistant") AddReportedGates(text);
                    continue;
                }
                if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("call_id", out var callId) || callId.ValueKind != JsonValueKind.String ||
                    callId.GetString() is not { Length: > 0 and <= 256 } id) continue;
                if (type is "function_call" or "custom_tool_call")
                {
                    var name = Read(item, "name");
                    var command = name is "exec_command" or "shell_command" ? Command(Read(item, type == "function_call" ? "arguments" : "input")) : null;
                    if (!calls.TryAdd(id, (type, command))) repeatedCalls.Add(id);
                }
                else if (type is "function_call_output" or "custom_tool_call_output" &&
                         calls.TryGetValue(id, out var call) && type == call.Type + "_output" && call.Command is not null && !repeatedCalls.Contains(id) &&
                         matched.Add(id) && Read(item, "output") is { } output)
                {
                    var gate = Observe(call.Command, output);
                    if (gate is not null) Set(gate);
                }
            }
        }

        var recentUser = user.Reverse().ToArray();
        var latestUser = recentUser.FirstOrDefault(static text => text.Length >= 12);
        var recentAssistant = assistant.Reverse().ToArray();
        var latestAssistant = recentAssistant.FirstOrDefault();
        var goal = First(model?.Goal, prior?.Goal, latestUser);
        var phase = First(model?.Phase, prior?.Phase, latestAssistant is null ? null : "In progress; see the most recent reported milestone");
        var nextStep = First(model?.NextStep, FindNextStep(latestAssistant), prior?.NextStep);
        var constraints = recentUser.Where(IsConstraint).Concat(prior?.Constraints ?? [])
            .Concat(model?.Constraints ?? []).Distinct(StringComparer.Ordinal).Take(40).ToArray();
        var decisions = (model?.Decisions ?? []).Concat(prior?.Decisions ?? []).Distinct(StringComparer.Ordinal).Take(40).ToArray();
        var latestUserContext = latestUser is null || latestUser == goal ? Array.Empty<string>() : ["Latest user message: " + latestUser];
        var context = latestUserContext.Concat(recentAssistant.Select(static text => "Assistant reported: " + text)).Concat(model?.Context ?? [])
            .Concat(prior?.Context ?? []).Distinct(StringComparer.Ordinal).Take(48).ToArray();
        if (nextStep.Length == 0 && (goal.Length > 0 || context.Length > 0 || gates.Count > 0))
            nextStep = "Continue the active task. Check only the results or artifacts needed for the next unfinished step.";
        return new ResumeCheckpoint(goal, phase, nextStep, constraints, decisions, gates.Values.Reverse().ToArray(), context,
            model?.HandoffSummary ?? prior?.HandoffSummary);

        void Set(ResumeGate gate)
        {
            var key = (gate.Key, gate.Scope);
            if (gates.TryGetValue(key, out var existing) && existing.Evidence.Source == "paired tool result" &&
                gate.Evidence.Source != "paired tool result") return;
            gates[key] = gate;
        }

        void AddReportedGates(string text)
        {
            foreach (var sentence in text.Split(['\n', '.', ';', '\u3002', '\uff1b'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                var keys = GatesInReport(sentence).ToArray();
                if (keys.Length == 0) continue;
                var count = TestCount(sentence);
                var pending = Has(sentence, "not confirmed", "not run", "not passed", "not verified", "pending", "next", "will ", "to run",
                    "\u5c1a\u672a", "\u672a\u9a8c\u8bc1", "\u5f85\u786e\u8ba4", "\u63a5\u4e0b\u6765", "\u51c6\u5907");
                var failed = Has(sentence, "failed", "blocked", "PRI210", "\u5931\u8d25", "\u963b\u585e", "\u963b\u4f4f");
                var succeeded = Has(sentence, "passed", "succeeded", "\u901a\u8fc7", "\u751f\u6210");
                var status = pending || keys.Length != 1 ? "unknown" : failed ? "failed" : succeeded ? "passed" : "unknown";
                foreach (var key in keys)
                    Set(new ResumeGate(key, ReleaseScope, status, new ResumeEvidence("assistant-reported",
                        count is null ? sentence : $"{count}; {sentence}")));
            }
        }
    }

    private static ResumeGate? Observe(string command, string output)
    {
        try
        {
            if (command.IndexOfAny([';', '|', '&', '\n', '\r']) >= 0) return null;
            var key = InstallerCommand.IsMatch(command) ? "installer-build" : !ReleaseConfig.IsMatch(command) ? null :
                TestCommand.IsMatch(command) ? Has(command, "--filter", "--list-tests", "--testcasefilter") ? null : "release-tests" :
                !BuildCommand.IsMatch(command) ? null :
                Has(command, "LLMGateway.App.csproj", "LLMGateway.App\\", "LLMGateway.App/") ? "app-release-build" :
                Has(command, "LLMGateway.sln") ? "solution-release-build" : null;
            if (key is null) return null;
            var exit = ExitCode.Match(output[..Math.Min(output.Length, 512)]);
            if (!exit.Success || !int.TryParse(exit.Groups["exit"].Value, out var code)) return null;
            var detail = $"Process exit code {code}";
            var sample = output.Length <= 16384 ? output : output[..4096] + "\n" + output[^12288..];
            if (key == "release-tests" && TestCount(sample) is { } count) detail += $"; {count}";
            var pri = key == "app-release-build" && Has(sample, "LLMGateway.pri") && code == 0;
            return new ResumeGate(key, ReleaseScope, code == 0 ? "passed" : "failed",
                new ResumeEvidence("paired tool result", detail, pri ? "LLMGateway.pri (reported by tool)" : null));
        }
        catch (RegexMatchTimeoutException) { return null; }
    }

    private static IEnumerable<string> GatesInReport(string text)
    {
        if (Has(text, "isolated smoke", "\u9694\u79bb\u542f\u52a8\u5192\u70df", "\u9694\u79bb\u5192\u70df")) yield return "isolated-smoke";
        if (Has(text, "solution build", "solution release build", "\u89e3\u51b3\u65b9\u6848\u7ea7\u6784\u5efa")) yield return "solution-release-build";
        if (Has(text, "app release", "app build", "app \u6784\u5efa")) yield return "app-release-build";
        if (Has(text, "release tests", "release \u6d4b\u8bd5")) yield return "release-tests";
    }

    private static string? TestCount(string sample)
    {
        try
        {
            var count = PassCount.Match(sample);
            return count.Success ? count.Groups["passed"].Value + "/" + count.Groups["total"].Value : null;
        }
        catch (RegexMatchTimeoutException) { return null; }
    }

    private static string? Command(string? arguments)
    {
        if (arguments is not { Length: > 0 and <= 4096 }) return null;
        try
        {
            using var document = JsonDocument.Parse(arguments);
            return Read(document.RootElement, "cmd") ?? Read(document.RootElement, "command");
        }
        catch (JsonException) { return null; }
    }

    private static string Message(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("content", out var value)) return "";
        var text = value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : value.ValueKind == JsonValueKind.Array
            ? string.Join("\n", value.EnumerateArray().Take(8).Select(static part => Read(part, "text")).OfType<string>()
                .Select(static text => CodexResumeCheckpoint.Clip(text, 3200))) : "";
        return CodexResumeCheckpoint.Clip(text, 4096);
    }

    private static bool IsReplayProjection(string text) => text.StartsWith(CodexCompactionText.SummaryPrefix, StringComparison.Ordinal) ||
        text.StartsWith(CodexResumeCheckpoint.ReplayPrefix, StringComparison.Ordinal) ||
        Has(text, CodexCompactionText.ReplayMarkerPrefix, CodexCompactionText.MergedReplayMarkerPrefix, "CONTEXT CHECKPOINT COMPACTION");

    private static bool IsConstraint(string text) => Has(text, "do not", "don't", "must", "only ", "never", "\u4e0d\u8981", "\u7981\u6b62", "\u53ea\u80fd", "\u5fc5\u987b");

    private static string? FindNextStep(string? text) => text?.Split(['.', ';', '\u3002', '\uff1b'], StringSplitOptions.TrimEntries)
        .LastOrDefault(static sentence => Has(sentence, "next", "will ", "\u63a5\u4e0b\u6765", "\u7136\u540e", "\u51c6\u5907"));

    private static void Push(Queue<string> queue, string text, int limit)
    {
        if (queue.Count == limit) queue.Dequeue();
        queue.Enqueue(text);
    }

    private static string? Read(JsonElement value, string key) => value.ValueKind == JsonValueKind.Object &&
        value.TryGetProperty(key, out var field) && field.ValueKind == JsonValueKind.String ? field.GetString() : null;

    private static bool Has(string text, params string[] values) => values.Any(value => text.Contains(value, StringComparison.OrdinalIgnoreCase));
    private static string First(params string?[] values) => values.FirstOrDefault(static value => !string.IsNullOrWhiteSpace(value)) ?? "";
    private static Regex Create(string pattern) => new(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchTimeout);
}
