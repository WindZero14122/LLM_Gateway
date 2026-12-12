using System.Text.Json;

namespace LLMGateway.Server;

/// <summary>
/// Retains only output item and completion frames needed to build a replay
/// snapshot. The downstream tracker invokes this after the corresponding bytes
/// have been written successfully. Each snapshot reflects all frames observed
/// so far, matching the endpoint's write-chunk storage boundary.
/// </summary>
internal sealed class ResponsesReplayAccumulator
{
    // Every output_item.done event occupies more than 32 wire bytes. The
    // upstream response reader's body limit therefore bounds this list without
    // allocating a second copy of each JSON element to calculate its byte size.
    private const int MaximumCapturedItems = (int)(UpstreamResponseReader.MaxResponseBodyBytes / 32);
    private readonly List<JsonElement> _streamedOutputItems = [];
    private JsonElement? _completedResponse;
    private bool _released;

    internal ResponsesReplaySnapshot? SnapshotAtCompletion
        => _completedResponse is { } response
            ? new ResponsesReplaySnapshot(response, _streamedOutputItems.ToArray(), Streaming: true)
            : null;

    internal bool RejectedForSize { get; private set; }

    internal void ObserveFrame(JsonElement root)
    {
        if (_released || RejectedForSize || root.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        var type = ReadString(root, "type");
        if (type == "response.output_item.done")
        {
            if (root.TryGetProperty("item", out var item) && item.ValueKind == JsonValueKind.Object)
            {
                TryCaptureOutputItem(item);
            }

            return;
        }

        if (type == "response.completed" &&
            root.TryGetProperty("response", out var response) &&
            response.ValueKind == JsonValueKind.Object &&
            ReadString(response, "status") == "completed")
        {
            TryCaptureCompletedResponse(response);
        }
    }

    private void TryCaptureOutputItem(JsonElement item)
    {
        if (_streamedOutputItems.Count >= MaximumCapturedItems)
        {
            RejectedForSize = true;
            _streamedOutputItems.Clear();
            return;
        }

        _streamedOutputItems.Add(item.Clone());
    }

    private void TryCaptureCompletedResponse(JsonElement response)
    {
        _completedResponse = response.Clone();
    }

    internal void Release()
    {
        _streamedOutputItems.Clear();
        _completedResponse = null;
        _released = true;
    }

    private static string? ReadString(JsonElement value, string name)
        => value.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;
}
