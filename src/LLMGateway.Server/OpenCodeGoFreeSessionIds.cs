using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace LLMGateway.Server;

/// <summary>Provides bounded, process-local OpenCode session affinity for Go free-tier requests.</summary>
internal static class OpenCodeGoFreeSessionIds
{
    private const int MaximumEntries = 10_000;
    private static readonly TimeSpan Lifetime = TimeSpan.FromHours(24);
    private static readonly Regex ValidId = new(
        "^ses_([0-9a-fA-F]{12})([0-9A-Za-z]{14})$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly object Gate = new();
    private static readonly Dictionary<string, Entry> Entries = new(StringComparer.Ordinal);
    private const long TimeMask = 0xFFFFFFFFFFFF;
    private static long _lastTimestamp;
    private static int _counter;

    public static string Get(string providerId, string endpoint, string? sessionId, string? requestId)
    {
        if (IsValid(sessionId)) return sessionId!;

        var seed = !string.IsNullOrWhiteSpace(sessionId)
            ? "session:" + sessionId.Trim()
            : "request:" + (string.IsNullOrWhiteSpace(requestId) ? Guid.NewGuid().ToString("N") : requestId.Trim());
        var cacheKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(providerId + "\0" + endpoint + "\0" + seed)));
        var now = DateTimeOffset.UtcNow;

        lock (Gate)
        {
            if (Entries.TryGetValue(cacheKey, out var cached) && cached.ExpiresAt > now)
            {
                Entries[cacheKey] = cached with { ExpiresAt = now + Lifetime };
                return cached.Id;
            }

            RemoveExpired(now);
            if (Entries.Count >= MaximumEntries)
            {
                var oldest = Entries.MinBy(pair => pair.Value.ExpiresAt).Key;
                Entries.Remove(oldest);
            }

            var id = CreateId(now);
            Entries[cacheKey] = new Entry(id, now + Lifetime);
            return id;
        }
    }

    internal static bool IsValid(string? value)
    {
        if (value is null) return false;
        var match = ValidId.Match(value);
        if (!match.Success) return false;
        // The 48-bit OpenCode ID payload truncates the timestamp*0x1000 value;
        // after that truncation its decoded time cannot be compared to Unix epoch
        // without reconstructing the wrap. Validate the documented wire shape only.
        return true;
    }

    private static string CreateId(DateTimeOffset now)
    {
        Span<byte> timeBytes = stackalloc byte[6];
        var currentTimestamp = now.ToUnixTimeMilliseconds();
        if (currentTimestamp != _lastTimestamp)
        {
            _lastTimestamp = currentTimestamp;
            _counter = 0;
        }
        var encodedTimestamp = ((currentTimestamp << 12) + ++_counter) & TimeMask;
        for (var i = timeBytes.Length - 1; i >= 0; i--)
        {
            timeBytes[i] = (byte)(encodedTimestamp & 0xff);
            encodedTimestamp >>= 8;
        }

        const string alphabet = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";
        Span<byte> random = stackalloc byte[14];
        RandomNumberGenerator.Fill(random);
        Span<char> suffix = stackalloc char[14];
        for (var i = 0; i < random.Length; i++) suffix[i] = alphabet[random[i] % alphabet.Length];
        return "ses_" + Convert.ToHexString(timeBytes).ToLowerInvariant() + new string(suffix);
    }

    private static void RemoveExpired(DateTimeOffset now)
    {
        foreach (var key in Entries.Where(pair => pair.Value.ExpiresAt <= now).Select(pair => pair.Key).ToArray())
            Entries.Remove(key);
    }

    private sealed record Entry(string Id, DateTimeOffset ExpiresAt);
}
