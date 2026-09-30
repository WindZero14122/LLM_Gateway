using System.Net;
using System.Net.Http.Headers;
using System.Text;
using LLMGateway.Providers;

namespace LLMGateway.Tests;

public sealed class SenseNovaModelCatalogClientTests
{
    [Fact]
    public async Task FetchModelIdsAsync_UsesSameMinimalRequestAsGenericCatalogFetch()
    {
        var requestCount = 0;
        var handler = new Handler(request =>
        {
            requestCount++;
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("https://token.sensenova.cn/v1/models", request.RequestUri?.AbsoluteUri);
            Assert.Equal(new AuthenticationHeaderValue("Bearer", "sensenova-test-token"), request.Headers.Authorization);
            Assert.Empty(request.Headers.Accept);

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"data":[{"id":"model-b"},{"id":"model-a"}]}""", Encoding.UTF8, "application/json")
            };
        });
        using var httpClient = new HttpClient(handler);
        var sut = new SenseNovaModelCatalogClient(httpClient);

        var modelIds = await sut.FetchModelIdsAsync("https://token.sensenova.cn/v1", "sensenova-test-token");

        Assert.Equal(["model-a", "model-b"], modelIds);
        Assert.Equal(1, requestCount);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task FetchModelIdsAsync_FallsBackToOfficialModelManagementApiAfterUnauthorized(HttpStatusCode preferredStatusCode)
    {
        var requestCount = 0;
        var handler = new Handler(request =>
        {
            requestCount++;
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal(new AuthenticationHeaderValue("Bearer", "sensenova-test-token"), request.Headers.Authorization);
            return requestCount switch
            {
                1 when request.RequestUri?.AbsoluteUri == "https://token.sensenova.cn/v1/models" => new HttpResponseMessage(preferredStatusCode),
                2 when request.RequestUri?.AbsoluteUri == "https://api.sensenova.cn/v1/llm/models" => RespondToFallback(request),
                _ => throw new Xunit.Sdk.XunitException("Unexpected extra model-catalog request.")
            };
        });
        using var httpClient = new HttpClient(handler);
        var sut = new SenseNovaModelCatalogClient(httpClient);

        var modelIds = await sut.FetchModelIdsAsync("https://token.sensenova.cn/v1", "sensenova-test-token");

        Assert.Equal(2, requestCount);
        Assert.Equal(["chat-model", "legacy-model"], modelIds);

        static HttpResponseMessage RespondToFallback(HttpRequestMessage request)
        {
            Assert.Equal("application/json", request.Content?.Headers.ContentType?.MediaType);
            return Respond(HttpStatusCode.OK, """{"data":[{"id":"chat-model","permission":[{"allow_chat":true}]},{"id":"embedding-model","permission":[{"allow_chat":false}]},{"id":"legacy-model"}],"object":"LIST"}""");
        }
    }

    [Fact]
    public async Task FetchModelIdsAsync_DoesNotForwardCredentialToOfficialFallbackForCustomHost()
    {
        var requests = new List<Uri?>();
        var handler = new Handler(request =>
        {
            Assert.Equal(new AuthenticationHeaderValue("Bearer", "sensenova-test-token"), request.Headers.Authorization);
            requests.Add(request.RequestUri);
            return new HttpResponseMessage(HttpStatusCode.Forbidden);
        });
        using var httpClient = new HttpClient(handler);
        var sut = new SenseNovaModelCatalogClient(httpClient);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => sut.FetchModelIdsAsync("https://custom.example/v1", "sensenova-test-token"));

        Assert.Equal(["https://custom.example/v1/models"], requests.Select(static uri => uri?.AbsoluteUri));
    }

    [Fact]
    public async Task FetchModelIdsAsync_ReportsBothStatusCodesWhenOfficialFallbackFails()
    {
        var requestCount = 0;
        var handler = new Handler(request =>
        {
            var responseNumber = Interlocked.Increment(ref requestCount);
            if (responseNumber == 1)
            {
                return Respond(HttpStatusCode.Forbidden,
                    """{"error":{"code":"access_denied","message":"Rejected key sensenova-test-token; Authorization: Bearer primary-secret-token"},"request_id":"private-request-id","debug":"private-debug-data"}""");
            }

            Assert.Equal("application/json", request.Content?.Headers.ContentType?.MediaType);
            return Respond(HttpStatusCode.Unauthorized,
                """{"code":"invalid_token","message":"Fallback rejected Bearer fallback-secret-token","private":"must not be included"}""");
        });
        using var httpClient = new HttpClient(handler);
        var sut = new SenseNovaModelCatalogClient(httpClient);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => sut.FetchModelIdsAsync("https://token.sensenova.cn/v1", "sensenova-test-token"));

        Assert.Equal(2, requestCount);
        Assert.Contains("HTTP 403", exception.Message);
        Assert.Contains("HTTP 401", exception.Message);
        Assert.Contains("code=access_denied", exception.Message);
        Assert.Contains("Rejected key [REDACTED]", exception.Message);
        Assert.Contains("Bearer [REDACTED]", exception.Message);
        Assert.Contains("code=invalid_token", exception.Message);
        Assert.DoesNotContain("sensenova-test-token", exception.Message);
        Assert.DoesNotContain("primary-secret-token", exception.Message);
        Assert.DoesNotContain("fallback-secret-token", exception.Message);
        Assert.DoesNotContain("private-request-id", exception.Message);
        Assert.DoesNotContain("private-debug-data", exception.Message);
        Assert.DoesNotContain("must not be included", exception.Message);
    }

    [Fact]
    public async Task FetchModelIdsAsync_UnauthorizedResponseDoesNotLeakResponseBody()
    {
        var handler = new Handler(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent("private upstream diagnostic")
        });
        using var httpClient = new HttpClient(handler);
        var sut = new SenseNovaModelCatalogClient(httpClient);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => sut.FetchModelIdsAsync("https://token.sensenova.cn/v1", "sensenova-test-token"));

        Assert.Contains("HTTP 401", exception.Message);
        Assert.DoesNotContain("private upstream diagnostic", exception.Message);
    }

    [Fact]
    public async Task FetchModelIdsAsync_PreservesSafeAuthMessageAndTruncatesIt()
    {
        var longMessage = "Permission denied for Bearer upstream-secret-token. " + new string('x', 400);
        var handler = new Handler(_ => Respond(HttpStatusCode.Unauthorized,
            System.Text.Json.JsonSerializer.Serialize(new
            {
                error = new { message = longMessage },
                diagnostic = "not allowlisted"
            })));
        using var httpClient = new HttpClient(handler);
        var sut = new SenseNovaModelCatalogClient(httpClient);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => sut.FetchModelIdsAsync("https://custom.example/v1", "sensenova-test-token"));

        Assert.Contains("HTTP 401", exception.Message);
        Assert.Contains("Permission denied for Bearer [REDACTED]", exception.Message);
        Assert.DoesNotContain("upstream-secret-token", exception.Message);
        Assert.DoesNotContain("not allowlisted", exception.Message);
        Assert.DoesNotContain(new string('x', 300), exception.Message);
        Assert.EndsWith("…）。请检查 Base URL 和已保存的商汤 API Key。", exception.Message);
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> callback) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(callback(request));
    }

    private static HttpResponseMessage Respond(HttpStatusCode statusCode, string json)
        => new(statusCode)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
}
