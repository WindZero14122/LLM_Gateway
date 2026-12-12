using System.Diagnostics;
using System.Text;
using System.Text.Json;
using LLMGateway.Providers;
using LLMGateway.Server.OAuth;

internal static class CodexRewriteBenchmark
{
    internal static int Run()
    {
        foreach (var mib in new[] { 1, 4, 16 })
        {
            const string prefix = """{"model":"public","stream":true,"input":[{"type":"message","role":"system","content":"settings"},{"type":"message","role":"user","content":""";
            var input = prefix + "\"" +
                new string('a', mib * 1024 * 1024) + "\"}],\"max_output_tokens\":100}";

            foreach (var fast in new[] { false, true })
            {
                ReadOnlyMemory<byte> Sequential() => Encoding.UTF8.GetBytes(CodexResponsesRequestNormalizer.Normalize(
                    CodexFastModeRequest.Apply(OpenAiRequestJson.ReplaceModelId(input, "upstream"), fast)));
                ReadOnlyMemory<byte> Combined()
                {
                    using var document = JsonDocument.Parse(input);
                    return CodexResponsesRequestNormalizer.RewriteMappedRequest(document.RootElement, "upstream", fast);
                }

                if (!Sequential().Span.SequenceEqual(Combined().Span))
                    throw new InvalidOperationException("The combined and sequential Codex payloads differ.");
                var sequential = Measure(Sequential);
                var combined = Measure(Combined);
                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    inputMiB = mib, fastMode = fast,
                    sequentialAllocationBytes = sequential.Bytes,
                    combinedAllocationBytes = combined.Bytes,
                    sequentialElapsedMs = sequential.ElapsedMs,
                    combinedElapsedMs = combined.ElapsedMs
                }));
            }
        }
        return 0;
    }

    private static (long Bytes, double ElapsedMs) Measure(Func<ReadOnlyMemory<byte>> rewrite)
    {
        const int repeats = 3;
        var start = Stopwatch.GetTimestamp();
        var allocated = GC.GetAllocatedBytesForCurrentThread();
        for (var iteration = 0; iteration < repeats; iteration++)
            _ = rewrite();
        return ((GC.GetAllocatedBytesForCurrentThread() - allocated) / repeats,
            Stopwatch.GetElapsedTime(start).TotalMilliseconds / repeats);
    }
}
