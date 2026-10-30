namespace LLMGateway.Server;

/// <summary>Owns legacy and portable replay state for one Gateway host lifetime.</summary>
public sealed class ResponsesReplayStores
{
    public ResponsesConversationReplayStore DirectLegacy { get; } = new();

    public ResponsesConversationReplayStore RaceLegacy { get; } = new();

    public ResponsesConversationReplayStore Portable { get; } = new();

    internal int CleanupExpiredEntries()
        => DirectLegacy.CleanupExpiredEntries()
           + RaceLegacy.CleanupExpiredEntries()
           + Portable.CleanupExpiredEntries();
}
