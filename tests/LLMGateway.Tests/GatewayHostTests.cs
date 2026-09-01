using LLMGateway.Server;

namespace LLMGateway.Tests;

public sealed class GatewayHostTests
{
    [Theory]
    [InlineData(null, 8317)]
    [InlineData("", 8317)]
    [InlineData("70000", 8317)]
    [InlineData("0", 8317)]
    [InlineData("18080", 18080)]
    public void ParsePort_uses_default_for_invalid_values(string? value, int expected)
        => Assert.Equal(expected, GatewayHost.ParsePort(value));

    [Fact]
    public void BuildUrls_use_the_configured_port()
    {
        Assert.Equal("http://127.0.0.1:18080", GatewayHost.BuildListenUrl(18080));
        Assert.Equal("http://127.0.0.1:18080/v1", GatewayHost.BuildApiBaseUrl(18080));
        Assert.Equal("http://127.0.0.1:18080/mcp", GatewayHost.BuildMcpEndpointUrl(18080));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(65536)]
    public void BuildListenUrl_rejects_invalid_ports(int port)
        => Assert.Throws<ArgumentOutOfRangeException>(() => GatewayHost.BuildListenUrl(port));
}
