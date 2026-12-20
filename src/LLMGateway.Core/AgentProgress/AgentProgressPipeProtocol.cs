using System.Buffers.Binary;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LLMGateway.Core.AgentProgress;

public sealed record AgentProgressChildFinish(Guid Id, Guid Capability);

public sealed record AgentProgressEnvelope(Guid Reporter = default, AgentProgressCommand? Command = null,
    AgentProgressChildFinish? ChildFinish = null);

[SupportedOSPlatform("windows")]
public static class AgentProgressPipeProtocol
{
    private const int MaximumPayloadBytes = 1024;
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.General)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };

    public static string CurrentAccountPipeName()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User ?? throw new InvalidOperationException("No local owner identity.");
        return PipeNameFor(user);
    }

    private static string PipeNameFor(SecurityIdentifier user)
    {
        var discriminator = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(user.Value))).ToLowerInvariant();
        return "LLMGateway.AgentProgress.v1." + discriminator[..24];
    }

    internal static Task<NamedPipeClientStream> ConnectToCurrentAccountPipeAsync(CancellationToken cancellationToken)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User ?? throw new UnauthorizedAccessException("No local user identity.");
        var owner = identity.Owner ?? throw new UnauthorizedAccessException("No local token owner.");
        // On Windows, the framework's CurrentUserOnly compares the pipe owner to
        // TokenOwner, which may be a group. Our broker belongs to the actual
        // TokenUser, never that group. Always verify TokenUser on the connected
        // handle; retain the framework check when its expected SID agrees.
        return ConnectToOwnedLocalPipeAsync(PipeNameFor(user), user, owner == user, cancellationToken);
    }

    internal static async Task<NamedPipeClientStream> ConnectToOwnedLocalPipeAsync(string pipeName,
        SecurityIdentifier expectedUser, bool useFrameworkOwnerCheck, CancellationToken cancellationToken)
    {
        var options = PipeOptions.Asynchronous;
        if (useFrameworkOwnerCheck) options |= PipeOptions.CurrentUserOnly;
        var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, options, TokenImpersonationLevel.Identification);
        try
        {
            await pipe.ConnectAsync(cancellationToken).ConfigureAwait(false);
            RequireConnectedOwner(pipe, expectedUser);
            return pipe;
        }
        catch
        {
            pipe.Dispose();
            throw;
        }
    }

    internal static void RequireConnectedOwner(NamedPipeClientStream pipe, SecurityIdentifier expectedUser)
    {
        // Do not reopen by name, send a frame, or retry without authentication
        // if the owner query is unavailable or yields a different SID.
        if (pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier owner || owner != expectedUser)
            throw new UnauthorizedAccessException("The local activity pipe is not owned by this Windows user.");
    }

    public static async Task<AgentProgressResult> SendAsync(AgentProgressEnvelope request, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            await using var pipe = await ConnectToCurrentAccountPipeAsync(timeout.Token).ConfigureAwait(false);
            await WriteAsync(pipe, request, timeout.Token).ConfigureAwait(false);
            var response = new byte[1];
            await pipe.ReadExactlyAsync(response, timeout.Token).ConfigureAwait(false);
            var result = (AgentProgressResult)response[0];
            return Enum.IsDefined(result) ? result : AgentProgressResult.Unavailable;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return AgentProgressResult.Unavailable;
        }
        catch (IOException) { return AgentProgressResult.Unavailable; }
        catch (UnauthorizedAccessException) { return AgentProgressResult.Unavailable; }
    }

    public static async Task WriteAsync(Stream stream, AgentProgressEnvelope envelope, CancellationToken cancellationToken)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(envelope, Options);
        if (bytes.Length > MaximumPayloadBytes) throw new InvalidDataException("Invalid progress frame.");
        var prefix = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(prefix, bytes.Length);
        await stream.WriteAsync(prefix, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
    }

    public static async Task<AgentProgressEnvelope?> ReadAsync(Stream stream, CancellationToken cancellationToken)
    {
        var prefix = new byte[4];
        await stream.ReadExactlyAsync(prefix, cancellationToken).ConfigureAwait(false);
        int length = BinaryPrimitives.ReadInt32LittleEndian(prefix);
        if (length < 2 || length > MaximumPayloadBytes) return null;
        var payload = new byte[length];
        await stream.ReadExactlyAsync(payload, cancellationToken).ConfigureAwait(false);
        return Decode(payload);
    }

    public static async Task<AgentProgressEnvelope?> ReadCliInputAsync(Stream input, CancellationToken cancellationToken)
    {
        var payload = new byte[MaximumPayloadBytes + 1];
        int length = 0;
        while (length < payload.Length)
        {
            int received = await input.ReadAsync(payload.AsMemory(length), cancellationToken).ConfigureAwait(false);
            if (received == 0) return Decode(payload.AsSpan(0, length));
            length += received;
        }
        return null;
    }

    private static AgentProgressEnvelope? Decode(ReadOnlySpan<byte> payload)
    {
        try
        {
            var reader = new Utf8JsonReader(payload, new JsonReaderOptions { MaxDepth = 2 });
            using var document = JsonDocument.ParseValue(ref reader);
            if (reader.Read()) return null;
            var root = document.RootElement;
            if (!UniqueObject(root)) return null;
            if (root.TryGetProperty("ChildFinish", out var child) && child.ValueKind != JsonValueKind.Null)
            {
                if (!UniqueObject(child)) return null;
                var finish = root.Deserialize<AgentProgressEnvelope>(Options);
                return finish is { Reporter: var owner, Command: null, ChildFinish: not null } && owner == Guid.Empty
                    ? finish : null;
            }
            if (!root.TryGetProperty("Command", out var command) || !UniqueObject(command)
                || !CanonicalEnum<AgentProgressAction>(command, "Action", required: true)
                || !CanonicalEnum<AgentProgressCategory>(command, "Category")
                || !CanonicalEnum<AgentProgressRole>(command, "Role")
                || !CanonicalEnum<AgentProgressStage>(command, "Stage")
                || !CanonicalEnum<AgentProgressModel>(command, "RequestedModel")
                || !CanonicalEnum<AgentProgressEffort>(command, "RequestedEffort")
                || !CanonicalRequestedModelId(command))
                return null;
            return root.Deserialize<AgentProgressEnvelope>(Options);
        }
        catch (JsonException) { return null; }
        catch (InvalidOperationException) { return null; }
    }

    private static bool CanonicalRequestedModelId(JsonElement command) =>
        !command.TryGetProperty("RequestedModelId", out var id) || id.ValueKind == JsonValueKind.Null ||
        id.ValueKind == JsonValueKind.String && AgentProgressModelId.Normalize(id.GetString()) is not null;

    private static bool CanonicalEnum<T>(JsonElement node, string key, bool required = false) where T : struct, Enum
    {
        if (!node.TryGetProperty(key, out var property) || property.ValueKind == JsonValueKind.Null)
            return !required;
        return property.ValueKind == JsonValueKind.String &&
            Enum.TryParse<T>(property.GetString(), out var value) &&
            property.ValueEquals(Enum.GetName(value));
    }

    private static bool UniqueObject(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object) return false;
        var names = new HashSet<string>(StringComparer.Ordinal);
        return element.EnumerateObject().All(property => names.Add(property.Name));
    }
}
