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
        var handler = new Handler(request =>
        {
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

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> callback) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(callback(request));
    }
}
