using LLMGateway.Infrastructure;
using LLMGateway.Server;
using Microsoft.Extensions.DependencyInjection;

namespace LLMGateway.Tests;

public sealed class ResponsesProxyTimeoutTests
{
    [Fact]
    public async Task Responses_proxy_client_has_no_global_timeout()
    {
        var dataDirectoryPath = Path.Combine(Path.GetTempPath(), "LLMGateway.Tests", Guid.NewGuid().ToString("N"));
        var dataDirectories = new LocalAppDataDirectoryProvider(dataDirectory: dataDirectoryPath);

        try
        {
            await using (var app = GatewayHost.CreateHost(dataDirectories: dataDirectories))
            {
                var factory = app.Services.GetRequiredService<IHttpClientFactory>();
                using var client = factory.CreateClient("ResponsesProxy");

                Assert.Equal(Timeout.InfiniteTimeSpan, client.Timeout);
            }
        }
        finally
        {
            if (Directory.Exists(dataDirectoryPath))
            {
                Directory.Delete(dataDirectoryPath, recursive: true);
            }
        }
    }
}
