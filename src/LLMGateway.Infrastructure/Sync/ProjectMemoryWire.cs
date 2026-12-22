using LLMGateway.Core.ProjectContext;
using System.Text;
using System.Text.Json;

namespace LLMGateway.Infrastructure.Sync;

// Deliberately not registered with SyncAsync: the per-record revision/receipt ledger is a prerequisite.
internal static class ProjectMemoryWire
{
    internal sealed record Entry(string Id, string ProjectId, string? Content, string[] Tags, long? CreatedUtcTicks)
    {
        internal bool IsTombstone => Content is null;
    }

    internal const int MaxBytes = 2 * 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static InvalidDataException Invalid() => new("Invalid project memory envelope.");

    internal static bool IsProtectedTag(string tag) =>
        string.Equals(string.Concat(tag.Where(c => !char.IsWhiteSpace(c))), "development-standard",
            StringComparison.OrdinalIgnoreCase);

    private static bool ValidId(string? id) => id is { Length: 32 } &&
        id.All(c => c is >= 'a' and <= 'f' or >= '0' and <= '9');

    private static void Fields(JsonElement obj, params string[] names)
    {
        if (obj.ValueKind != JsonValueKind.Object) throw Invalid();
        var remaining = new HashSet<string>(names, StringComparer.Ordinal);
        foreach (var p in obj.EnumerateObject()) if (!remaining.Remove(p.Name)) throw Invalid();
        if (remaining.Count != 0) throw Invalid();
    }

    internal static IReadOnlyList<Entry> Decode(ReadOnlyMemory<byte> bytes)
    {
        if (bytes.Length is 0 or > MaxBytes) throw Invalid();
        try
        {
            _ = Utf8.GetCharCount(bytes.Span);
            using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 6 });
            var root = doc.RootElement;
            Fields(root, "version", "records");
            if (root.GetProperty("version").GetInt32() != 1) throw Invalid();
            var records = root.GetProperty("records");
            if (records.GetArrayLength() > 4096) throw Invalid();
            var result = new List<Entry>();
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var r in records.EnumerateArray())
            {
                var state = r.GetProperty("state").GetString();
                if (state == "archived") Fields(r, "id", "projectId", "state");
                else if (state == "live") Fields(r, "id", "projectId", "state", "content", "tags", "createdUtcTicks");
                else throw Invalid();
                var id = r.GetProperty("id").GetString();
                var parent = r.GetProperty("projectId").GetString();
                if (!ValidId(id) || !ValidId(parent) || !ids.Add(id!)) throw Invalid();
                if (state == "archived") { result.Add(new(id!, parent!, null, [],null)); continue; }
                var content = r.GetProperty("content").GetString();
                if (string.IsNullOrWhiteSpace(content) || Utf8.GetByteCount(content) > ProjectContextConstants.MaxMemoryContentBytes) throw Invalid();
                var values = r.GetProperty("tags");
                if (values.GetArrayLength() > ProjectContextConstants.MaxMemoryTags) throw Invalid();
                var tags = new List<string>();
                foreach (var value in values.EnumerateArray())
                {
                    var t = value.GetString();
                    if (string.IsNullOrWhiteSpace(t) || t != t.Trim() || t.Length > ProjectContextConstants.MaxMemoryTagLength ||
                        t.Any(char.IsControl) || IsProtectedTag(t) || tags.Contains(t, StringComparer.OrdinalIgnoreCase)) throw Invalid();
                    tags.Add(t);
                }
                var created = r.GetProperty("createdUtcTicks").GetInt64();
                if (created <= 0 || created > DateTime.MaxValue.Ticks) throw Invalid();
                result.Add(new(id!, parent!, content, tags.ToArray(),created));
            }
            return result;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException or
            FormatException or KeyNotFoundException or OverflowException) { throw Invalid(); }
    }
}
