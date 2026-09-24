using System.Net;
using System.Text;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Infrastructure.ToDo;

namespace LLMGateway.Tests;

public sealed class MicrosoftToDoAccountServiceTests : IDisposable
{
    private readonly string _temporaryRoot = Path.Combine(Path.GetTempPath(), "LLMGateway.Tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Missing_project_client_id_does_not_start_login_or_change_existing_credentials()
    {
        var repository = await CreateRepositoryAsync();
        await SeedCredentialsAsync(repository, "legacy-client", "old-refresh", "old-list");
        var oauth = new FakeOAuthClient();
        var service = CreateService(repository, defaultClientId: null, oauth);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => service.SignInWithDefaultClientAsync());

        Assert.Contains("尚未配置项目方", exception.Message, StringComparison.Ordinal);
        Assert.Equal(0, oauth.AuthorizeCallCount);
        await AssertSavedCredentialsAsync(repository, "legacy-client", "old-refresh", "old-list");
    }

    [Fact]
    public async Task Failed_custom_login_preserves_active_credentials_but_remembers_custom_client_id()
    {
        var repository = await CreateRepositoryAsync();
        await SeedCredentialsAsync(repository, "legacy-client", "old-refresh", "old-list");
        var oauth = new FakeOAuthClient
        {
            Authorize = (_, _) => throw new OperationCanceledException("User cancelled.")
        };
        var service = CreateService(repository, "project-client", oauth);

        await Assert.ThrowsAsync<OperationCanceledException>(() => service.SignInWithCustomClientAsync(" custom-client "));

        Assert.Equal("custom-client", await service.GetCustomClientIdAsync());
        await AssertSavedCredentialsAsync(repository, "legacy-client", "old-refresh", "old-list");
    }

    [Fact]
    public async Task Successful_login_replaces_credentials_atomically_and_clears_previous_task_list()
    {
        var repository = await CreateRepositoryAsync();
        await SeedCredentialsAsync(repository, "legacy-client", "old-refresh", "old-list");
        var oauth = new FakeOAuthClient
        {
            AuthorizedTokens = NewTokens("new-access", "new-refresh")
        };
        var service = CreateService(repository, "project-client", oauth);

        await service.SignInWithDefaultClientAsync();

        Assert.Equal("project-client", oauth.AuthorizedClientId);
        await AssertSavedCredentialsAsync(repository, "project-client", "new-refresh", string.Empty);
        Assert.True(await service.HasSavedCredentialsAsync());
    }

    [Fact]
    public async Task Existing_refresh_token_uses_its_original_client_id_not_the_new_project_default()
    {
        var repository = await CreateRepositoryAsync();
        await SeedCredentialsAsync(repository, "legacy-client", "legacy-refresh", "list-1");
        var oauth = new FakeOAuthClient
        {
            RefreshedTokens = NewTokens("refreshed-access", "rotated-refresh")
        };
        using var graph = new HttpClient(new GraphHandler());
        var service = CreateService(repository, "project-client", oauth, graph);

        var lists = await service.GetTaskListsAsync();

        Assert.Equal("legacy-client", oauth.RefreshedClientId);
        Assert.Equal("legacy-refresh", oauth.RefreshedToken);
        Assert.Equal(new MicrosoftToDoTaskList("list-1", "Tasks"), Assert.Single(lists));
        Assert.Equal("protected:rotated-refresh", await repository.GetAppSettingAsync(MicrosoftToDoAccountService.ProtectedRefreshTokenSetting));
    }

    [Fact]
    public async Task Sign_out_clears_active_credentials_but_keeps_custom_client_preference()
    {
        var repository = await CreateRepositoryAsync();
        await SeedCredentialsAsync(repository, "custom-client", "refresh", "list-1");
        await repository.SetAppSettingAsync(MicrosoftToDoAccountService.CustomClientIdSetting, "custom-client");
        var service = CreateService(repository, "project-client", new FakeOAuthClient());

        await service.SignOutAsync();

        Assert.False(await service.HasSavedCredentialsAsync());
        Assert.Equal(string.Empty, await service.GetClientIdAsync());
        Assert.Equal(string.Empty, await service.GetSelectedTaskListIdAsync());
        Assert.Equal("custom-client", await service.GetCustomClientIdAsync());
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_temporaryRoot, recursive: true);
        }
        catch
        {
            // Test cleanup must not hide the assertion result.
        }
    }

    private async Task<SqliteGatewayConfigurationRepository> CreateRepositoryAsync()
    {
        var repository = new SqliteGatewayConfigurationRepository(
            new LocalAppDataDirectoryProvider("GatewayData", _temporaryRoot));
        await repository.InitializeAsync();
        return repository;
    }

    private static async Task SeedCredentialsAsync(
        SqliteGatewayConfigurationRepository repository,
        string clientId,
        string refreshToken,
        string taskListId)
    {
        await repository.SetAppSettingsAsync(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [MicrosoftToDoAccountService.ClientIdSetting] = clientId,
            [MicrosoftToDoAccountService.ProtectedRefreshTokenSetting] = "protected:" + refreshToken,
            [MicrosoftToDoAccountService.TaskListIdSetting] = taskListId
        });
    }

    private static async Task AssertSavedCredentialsAsync(
        SqliteGatewayConfigurationRepository repository,
        string clientId,
        string refreshToken,
        string taskListId)
    {
        var actualClientId = await repository.GetAppSettingAsync(MicrosoftToDoAccountService.ClientIdSetting);
        var actualRefreshToken = await repository.GetAppSettingAsync(MicrosoftToDoAccountService.ProtectedRefreshTokenSetting);
        var actualTaskListId = await repository.GetAppSettingAsync(MicrosoftToDoAccountService.TaskListIdSetting);
        Assert.Equal(clientId, actualClientId);
        Assert.Equal("protected:" + refreshToken, actualRefreshToken);
        Assert.Equal(taskListId, actualTaskListId);
    }

    private static MicrosoftToDoAccountService CreateService(
        SqliteGatewayConfigurationRepository repository,
        string? defaultClientId,
        FakeOAuthClient oauth,
        HttpClient? graph = null)
        => new(
            repository,
            new TestSecretProtector(),
            defaultClientId,
            () => oauth,
            graph);

    private static MicrosoftToDoOAuthTokens NewTokens(string accessToken, string refreshToken)
        => new(accessToken, refreshToken, DateTimeOffset.UtcNow.AddMinutes(10), "Tasks.ReadWrite offline_access");

    private sealed class TestSecretProtector : IReversibleSecretProtector
    {
        public string Protect(string plaintext) => "protected:" + plaintext;

        public string Unprotect(string protectedValue)
            => protectedValue.StartsWith("protected:", StringComparison.Ordinal)
                ? protectedValue["protected:".Length..]
                : throw new FormatException("Expected a protected test token.");
    }

    private sealed class FakeOAuthClient : IMicrosoftToDoOAuthClient
    {
        public Func<string, CancellationToken, Task<MicrosoftToDoOAuthTokens>>? Authorize { get; init; }
        public MicrosoftToDoOAuthTokens AuthorizedTokens { get; init; } = NewTokens("access", "refresh");
        public MicrosoftToDoOAuthTokens RefreshedTokens { get; init; } = NewTokens("refreshed", "rotated");
        public string? AuthorizedClientId { get; private set; }
        public string? RefreshedClientId { get; private set; }
        public string? RefreshedToken { get; private set; }
        public int AuthorizeCallCount { get; private set; }

        public Task<MicrosoftToDoOAuthTokens> AuthorizeAsync(string clientId, CancellationToken cancellationToken = default)
        {
            AuthorizeCallCount++;
            AuthorizedClientId = clientId;
            return Authorize?.Invoke(clientId, cancellationToken) ?? Task.FromResult(AuthorizedTokens);
        }

        public Task<MicrosoftToDoOAuthTokens> RefreshAsync(string clientId, string refreshToken, CancellationToken cancellationToken = default)
        {
            RefreshedClientId = clientId;
            RefreshedToken = refreshToken;
            return Task.FromResult(RefreshedTokens);
        }

        public void Dispose() { }
    }

    private sealed class GraphHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("refreshed-access", request.Headers.Authorization?.Parameter);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"value\":[{\"id\":\"list-1\",\"displayName\":\"Tasks\"}]}", Encoding.UTF8, "application/json")
            });
        }
    }
}
