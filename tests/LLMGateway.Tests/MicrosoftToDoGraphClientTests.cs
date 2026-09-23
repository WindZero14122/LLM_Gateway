using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using LLMGateway.Infrastructure.ToDo;

namespace LLMGateway.Tests;

public sealed class MicrosoftToDoGraphClientTests
{
    [Fact]
    public async Task ListTaskLists_UsesGraphV1BearerAndJsonHeaders_AndParsesLists()
    {
        HttpRequestMessage? captured = null;
        using var http = new HttpClient(new StubHandler((request, _) =>
        {
            captured = request;
            return Task.FromResult(JsonResponse(HttpStatusCode.OK, """
                {"value":[{"id":"list-1","displayName":"Tasks"}]}
                """));
        }));
        var client = new MicrosoftToDoGraphClient(http, "access-token-value");

        var lists = await client.ListTaskListsAsync();

        Assert.Equal("https://graph.microsoft.com/v1.0/me/todo/lists?$top=100", captured!.RequestUri!.AbsoluteUri);
        Assert.Equal("GET", captured.Method.Method);
        Assert.Equal("Bearer", captured.Headers.Authorization!.Scheme);
        Assert.Equal("access-token-value", captured.Headers.Authorization.Parameter);
        Assert.Contains(captured.Headers.Accept, header => header.MediaType == "application/json");
        Assert.Equal(new MicrosoftToDoTaskList("list-1", "Tasks"), Assert.Single(lists));
    }

    [Fact]
    public async Task ListTaskLists_FollowsOnlyBoundedGraphPagination()
    {
        var requestedUris = new List<string>();
        using var http = new HttpClient(new StubHandler((request, _) =>
        {
            requestedUris.Add(request.RequestUri!.AbsoluteUri);
            var body = requestedUris.Count == 1
                ? """{"value":[{"id":"a","displayName":"A"}],"@odata.nextLink":"https://graph.microsoft.com/v1.0/me/todo/lists?$skiptoken=next"}"""
                : """{"value":[{"id":"b","displayName":"B"}]}""";
            return Task.FromResult(JsonResponse(HttpStatusCode.OK, body));
        }));
        var client = new MicrosoftToDoGraphClient(http, "token");

        var lists = await client.ListTaskListsAsync();

        Assert.Equal(2, requestedUris.Count);
        Assert.Contains("$skiptoken=next", requestedUris[1]);
        Assert.Equal(["a", "b"], lists.Select(static item => item.Id));
    }

    [Fact]
    public async Task ListTaskLists_RejectsUnsafePaginationLink()
    {
        using var http = new HttpClient(new StubHandler((_, _) => Task.FromResult(JsonResponse(
            HttpStatusCode.OK,
            """{"value":[],"@odata.nextLink":"https://attacker.example/v1.0/me/todo/lists"}"""))));
        var client = new MicrosoftToDoGraphClient(http, "token");

        var exception = await Assert.ThrowsAsync<InvalidDataException>(() => client.ListTaskListsAsync());

        Assert.Contains("unsafe", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CreateTask_SendsSelectedListAndRequestedTaskFields_AndValidatesReturnedId()
    {
        HttpRequestMessage? captured = null;
        string? sentBody = null;
        using var http = new HttpClient(new StubHandler(async (request, cancellationToken) =>
        {
            captured = request;
            sentBody = await request.Content!.ReadAsStringAsync(cancellationToken);
            return JsonResponse(HttpStatusCode.Created, """{"id":"task-42","title":"Idea","status":"inProgress"}""");
        }));
        var client = new MicrosoftToDoGraphClient(http, "provided-token");

        var created = await client.CreateTaskAsync(
            "list id/unsafe-segment",
            "Idea",
            "Task details",
            MicrosoftToDoImportance.High,
            MicrosoftToDoStatus.InProgress);

        Assert.Equal("https://graph.microsoft.com/v1.0/me/todo/lists/list%20id%2Funsafe-segment/tasks", captured!.RequestUri!.AbsoluteUri);
        Assert.Equal(HttpMethod.Post, captured.Method);
        Assert.Equal("Bearer", captured.Headers.Authorization!.Scheme);
        Assert.Equal("provided-token", captured.Headers.Authorization.Parameter);
        Assert.Equal("application/json", captured.Content!.Headers.ContentType!.MediaType);
        using var json = JsonDocument.Parse(sentBody!);
        var root = json.RootElement;
        Assert.Equal("Idea", root.GetProperty("title").GetString());
        Assert.Equal("high", root.GetProperty("importance").GetString());
        Assert.Equal("inProgress", root.GetProperty("status").GetString());
        Assert.Equal("text", root.GetProperty("body").GetProperty("contentType").GetString());
        Assert.Equal("Task details", root.GetProperty("body").GetProperty("content").GetString());
        Assert.Equal(new MicrosoftToDoTask("task-42", "Idea", "inProgress"), created);
    }

    [Fact]
    public async Task CreateTask_EmptyBodyIsOmitted()
    {
        string? sentBody = null;
        using var http = new HttpClient(new StubHandler(async (request, cancellationToken) =>
        {
            sentBody = await request.Content!.ReadAsStringAsync(cancellationToken);
            return JsonResponse(HttpStatusCode.Created, """{"id":"task-1","title":"Idea","status":"notStarted"}""");
        }));
        var client = new MicrosoftToDoGraphClient(http, "token");

        await client.CreateTaskAsync("list-1", "Idea", "", MicrosoftToDoImportance.Normal, MicrosoftToDoStatus.NotStarted);

        using var json = JsonDocument.Parse(sentBody!);
        Assert.False(json.RootElement.TryGetProperty("body", out _));
    }

    [Fact]
    public async Task CreateTask_RejectsSuccessfulResponseWithoutId()
    {
        using var http = new HttpClient(new StubHandler((_, _) => Task.FromResult(JsonResponse(
            HttpStatusCode.Created,
            """{"title":"Idea","status":"notStarted"}"""))));
        var client = new MicrosoftToDoGraphClient(http, "token");

        await Assert.ThrowsAsync<InvalidDataException>(() => client.CreateTaskAsync(
            "list-1",
            "Idea",
            "",
            MicrosoftToDoImportance.Normal,
            MicrosoftToDoStatus.NotStarted));
    }

    [Fact]
    public async Task NonSuccessResponse_ThrowsBoundedGraphExceptionWithoutToken()
    {
        using var http = new HttpClient(new StubHandler((_, _) => Task.FromResult(JsonResponse(
            HttpStatusCode.BadRequest,
            """{"error":{"code":"InvalidRequest","message":"The selected list is unavailable."}}"""))));
        var client = new MicrosoftToDoGraphClient(http, "secret-token-not-for-errors");

        var exception = await Assert.ThrowsAsync<MicrosoftToDoGraphException>(() => client.ListTaskListsAsync());

        Assert.Equal(HttpStatusCode.BadRequest, exception.StatusCode);
        Assert.Equal("InvalidRequest", exception.GraphCode);
        Assert.Contains("selected list", exception.Message);
        Assert.DoesNotContain("secret-token-not-for-errors", exception.Message);
    }

    [Fact]
    public async Task OversizedResponse_IsRejected()
    {
        var oversized = new string('x', 1024 * 1024 + 1);
        using var http = new HttpClient(new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(oversized, Encoding.UTF8, "application/json")
        })));
        var client = new MicrosoftToDoGraphClient(http, "token");

        await Assert.ThrowsAsync<InvalidDataException>(() => client.ListTaskListsAsync());
    }

    [Theory]
    [InlineData("", "title", "body")]
    [InlineData("list-1", "", "body")]
    [InlineData("list-1", "title", null)]
    public async Task CreateTask_RejectsInvalidArguments(string listId, string title, string? body)
    {
        using var http = new HttpClient(new StubHandler((_, _) => throw new Xunit.Sdk.XunitException("HTTP must not be sent for invalid arguments.")));
        var client = new MicrosoftToDoGraphClient(http, "token");

        await Assert.ThrowsAnyAsync<ArgumentException>(() => client.CreateTaskAsync(
            listId,
            title,
            body!,
            MicrosoftToDoImportance.Normal,
            MicrosoftToDoStatus.NotStarted));
    }

    [Fact]
    public async Task ListTaskLists_RejectsMissingIds()
    {
        using var http = new HttpClient(new StubHandler((_, _) => Task.FromResult(JsonResponse(
            HttpStatusCode.OK,
            """{"value":[{"displayName":"No ID"}]}"""))));
        var client = new MicrosoftToDoGraphClient(http, "token");

        await Assert.ThrowsAsync<InvalidDataException>(() => client.ListTaskListsAsync());
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode statusCode, string body)
        => new(statusCode) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => send(request, cancellationToken);
    }
}
