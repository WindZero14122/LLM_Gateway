using LLMGateway.Providers.Antigravity;

namespace LLMGateway.Tests;

public sealed class AntigravityOAuthSecurityTests
{
    [Fact]
    public void Installed_app_options_do_not_print_the_oauth_client_secret()
    {
        var options = AntigravityOAuthOptions.CreateDefault();

        Assert.NotEmpty(options.ClientSecret);
        Assert.DoesNotContain(options.ClientSecret, options.ToString(), StringComparison.Ordinal);
    }
}
