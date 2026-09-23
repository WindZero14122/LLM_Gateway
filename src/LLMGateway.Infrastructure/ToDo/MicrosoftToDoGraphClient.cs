using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LLMGateway.Infrastructure.ToDo;

/// <summary>
/// Small, bounded Microsoft Graph client for Microsoft To Do. Authentication and
/// token lifecycle are deliberately owned by the caller.
/// </summary>
public sealed class MicrosoftToDoGraphClient
{
    private static readonly Uri GraphBaseUri = new("https://graph.microsoft.com/v1.0/");
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
    private const int MaxResponseBytes = 1024 * 1024;
    private const int MaxListPages = 10;
    private const int PageSize = 100;
    private const int MaxTitleLength = 255;
    private const int MaxBodyLength = 100_000;

    private readonly HttpClient _httpClient;
    private readonly string _accessToken;

    public MicrosoftToDoGraphClient(HttpClient httpClient, string accessToken)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);
        _accessToken = accessToken;
    }

    public async Task<IReadOnlyList<MicrosoftToDoTaskList>> ListTaskListsAsync(
        CancellationToken cancellationToken = default)
    {
        var lists = new List<MicrosoftToDoTaskList>();
        var nextUri = new Uri(GraphBaseUri, $"me/todo/lists?$top={PageSize}");

        for (var page = 0; page < MaxListPages; page++)
        {
            using var response = await SendAsync(HttpMethod.Get, nextUri, null, cancellationToken).ConfigureAwait(false);
            var payload = await ReadResponseAsync(response, cancellationToken).ConfigureAwait(false);
            EnsureSuccess(response, payload);

            GraphListPage? result;
            try
            {
                result = JsonSerializer.Deserialize<GraphListPage>(payload, JsonOptions);
            }
            catch (JsonException exception)
            {
                throw new InvalidDataException("Microsoft Graph returned an invalid task-list response.", exception);
            }

            if (result?.Value is null)
            {
                throw new InvalidDataException("Microsoft Graph task-list response is missing the value array.");
            }

            foreach (var item in result.Value)
            {
                if (string.IsNullOrWhiteSpace(item.Id))
                {
                    throw new InvalidDataException("Microsoft Graph returned a task list without an ID.");
                }

                lists.Add(new MicrosoftToDoTaskList(item.Id, item.DisplayName ?? string.Empty));
            }

            if (string.IsNullOrWhiteSpace(result.NextLink))
            {
                return lists;
            }

            if (page == MaxListPages - 1)
            {
                throw new InvalidDataException($"Microsoft Graph task-list pagination exceeded the {MaxListPages}-page limit.");
            }

            nextUri = ValidateNextLink(result.NextLink);
        }

        return lists;
    }

    public async Task<MicrosoftToDoTask> CreateTaskAsync(
        string listId,
        string title,
        string body,
        MicrosoftToDoImportance importance,
        MicrosoftToDoStatus status,
        CancellationToken cancellationToken = default)
    {
        ValidateIdentifier(listId, nameof(listId));
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        ArgumentNullException.ThrowIfNull(body);
        if (title.Length > MaxTitleLength)
        {
            throw new ArgumentOutOfRangeException(nameof(title), $"Title must not exceed {MaxTitleLength} characters.");
        }

        if (body.Length > MaxBodyLength)
        {
            throw new ArgumentOutOfRangeException(nameof(body), $"Body must not exceed {MaxBodyLength} characters.");
        }

        if (!Enum.IsDefined(importance))
        {
            throw new ArgumentOutOfRangeException(nameof(importance));
        }

        if (!Enum.IsDefined(status))
        {
            throw new ArgumentOutOfRangeException(nameof(status));
        }

        var uri = new Uri(GraphBaseUri, $"me/todo/lists/{Uri.EscapeDataString(listId)}/tasks");
        var requestBody = new CreateTaskRequest(
            title,
            body.Length == 0 ? null : new TaskBody("text", body),
            ToGraphImportance(importance),
            ToGraphStatus(status));

        using var response = await SendAsync(HttpMethod.Post, uri, requestBody, cancellationToken).ConfigureAwait(false);
        var payload = await ReadResponseAsync(response, cancellationToken).ConfigureAwait(false);
        EnsureSuccess(response, payload);

        GraphTask? created;
        try
        {
            created = JsonSerializer.Deserialize<GraphTask>(payload, JsonOptions);
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("Microsoft Graph returned an invalid created-task response.", exception);
        }

        if (string.IsNullOrWhiteSpace(created?.Id))
        {
            throw new InvalidDataException("Microsoft Graph created-task response is missing a valid ID.");
        }

        return new MicrosoftToDoTask(created.Id, created.Title ?? title, created.Status ?? ToGraphStatus(status));
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method,
        Uri uri,
        object? body,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _accessToken);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null)
        {
            request.Content = new StringContent(JsonSerializer.Serialize(body, JsonOptions), Encoding.UTF8, "application/json");
        }

        return await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<byte[]> ReadResponseAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var contentLength = response.Content.Headers.ContentLength;
        var initialCapacity = contentLength is >= 0 ? (int)Math.Min(contentLength.Value, MaxResponseBytes) : 0;
        using var output = new MemoryStream(initialCapacity);
        var buffer = new byte[8192];
        while (true)
        {
            var remaining = MaxResponseBytes + 1 - (int)output.Length;
            if (remaining <= 0)
            {
                throw new InvalidDataException($"Microsoft Graph response exceeded the {MaxResponseBytes}-byte limit.");
            }

            var read = await stream.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, remaining)), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return output.ToArray();
            }

            output.Write(buffer, 0, read);
            if (output.Length > MaxResponseBytes)
            {
                throw new InvalidDataException($"Microsoft Graph response exceeded the {MaxResponseBytes}-byte limit.");
            }
        }
    }

    private static void EnsureSuccess(HttpResponseMessage response, byte[] payload)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        string? errorCode = null;
        string? errorMessage = null;
        try
        {
            using var document = JsonDocument.Parse(payload);
            if (document.RootElement.TryGetProperty("error", out var error))
            {
                if (error.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String)
                {
                    errorCode = code.GetString();
                }

                if (error.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String)
                {
                    errorMessage = message.GetString();
                }
            }
        }
        catch (JsonException)
        {
            // Keep the exception bounded and avoid echoing arbitrary response bodies.
        }

        throw new MicrosoftToDoGraphException(response.StatusCode, errorCode, errorMessage);
    }

    private static Uri ValidateNextLink(string nextLink)
    {
        if (!Uri.TryCreate(nextLink, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps
            || !string.Equals(uri.Host, GraphBaseUri.Host, StringComparison.OrdinalIgnoreCase)
            || !uri.IsDefaultPort
            || !(string.Equals(uri.AbsolutePath, "/v1.0/me/todo/lists", StringComparison.Ordinal)
                || uri.AbsolutePath.StartsWith("/v1.0/me/todo/lists/", StringComparison.Ordinal)))
        {
            throw new InvalidDataException("Microsoft Graph returned an unsafe task-list pagination link.");
        }

        return uri;
    }

    private static void ValidateIdentifier(string value, string parameterName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, parameterName);
        if (value.Length > 512)
        {
            throw new ArgumentException("The task-list ID is invalid.", parameterName);
        }
    }

    private static string ToGraphImportance(MicrosoftToDoImportance importance) => importance switch
    {
        MicrosoftToDoImportance.Low => "low",
        MicrosoftToDoImportance.Normal => "normal",
        MicrosoftToDoImportance.High => "high",
        _ => throw new ArgumentOutOfRangeException(nameof(importance))
    };

    private static string ToGraphStatus(MicrosoftToDoStatus status) => status switch
    {
        MicrosoftToDoStatus.NotStarted => "notStarted",
        MicrosoftToDoStatus.InProgress => "inProgress",
        MicrosoftToDoStatus.Completed => "completed",
        MicrosoftToDoStatus.WaitingOnOthers => "waitingOnOthers",
        MicrosoftToDoStatus.Deferred => "deferred",
        _ => throw new ArgumentOutOfRangeException(nameof(status))
    };

    private sealed record GraphListPage(List<GraphTaskList>? Value, [property: JsonPropertyName("@odata.nextLink")] string? NextLink);
    private sealed record GraphTaskList(string? Id, string? DisplayName);
    private sealed record GraphTask(string? Id, string? Title, string? Status);
    private sealed record CreateTaskRequest(string Title, TaskBody? Body, string Importance, string Status);
    private sealed record TaskBody(string ContentType, string Content);
}

public sealed record MicrosoftToDoTaskList(string Id, string DisplayName);

public sealed record MicrosoftToDoTask(string Id, string Title, string Status);

public enum MicrosoftToDoImportance
{
    Low,
    Normal,
    High
}

public enum MicrosoftToDoStatus
{
    NotStarted,
    InProgress,
    Completed,
    WaitingOnOthers,
    Deferred
}

public sealed class MicrosoftToDoGraphException(HttpStatusCode statusCode, string? graphCode, string? graphMessage)
    : HttpRequestException(
        FormatMessage(statusCode, graphCode, graphMessage),
        null,
        statusCode)
{
    public string? GraphCode { get; } = graphCode;

    private static string FormatMessage(HttpStatusCode statusCode, string? graphCode, string? graphMessage)
    {
        var message = $"Microsoft Graph request failed with HTTP {(int)statusCode}";
        if (!string.IsNullOrWhiteSpace(graphCode))
        {
            message += $" ({graphCode})";
        }

        if (!string.IsNullOrWhiteSpace(graphMessage))
        {
            var safeMessage = graphMessage.Length > 500 ? graphMessage[..500] : graphMessage;
            message += $": {safeMessage}";
        }

        return message + ".";
    }
}
