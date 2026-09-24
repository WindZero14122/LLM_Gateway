using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Infrastructure.ToDo;

namespace LLMGateway.App;

/// <summary>Shared Microsoft To Do account and task-list access for Settings and inspiration export.</summary>
public sealed class MicrosoftToDoAccountService
{
    public const string ClientIdSetting = "MicrosoftToDo.ClientId";
    public const string ProtectedRefreshTokenSetting = "MicrosoftToDo.ProtectedRefreshToken";
    public const string TaskListIdSetting = "MicrosoftToDo.ListId";

    private static readonly HttpClient GraphHttpClient = new(new SocketsHttpHandler
    {
        UseCookies = false,
        AllowAutoRedirect = false
    })
    {
        Timeout = TimeSpan.FromSeconds(30)
    };

    private readonly SqliteGatewayConfigurationRepository _settings;
    private readonly IReversibleSecretProtector _secretProtector;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string? _accessToken;
    private DateTimeOffset _accessTokenExpiresAt;

    public MicrosoftToDoAccountService(
        SqliteGatewayConfigurationRepository settings,
        IReversibleSecretProtector secretProtector)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _secretProtector = secretProtector ?? throw new ArgumentNullException(nameof(secretProtector));
    }

    public Task<string?> GetClientIdAsync() => _settings.GetAppSettingAsync(ClientIdSetting);

    public Task<string?> GetSelectedTaskListIdAsync() => _settings.GetAppSettingAsync(TaskListIdSetting);

    public async Task SignInAsync(string clientId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        await _settings.SetAppSettingAsync(ClientIdSetting, clientId.Trim());
        using var oauth = new MicrosoftToDoOAuthClient();
        var tokens = await oauth.AuthorizeAsync(clientId.Trim(), cancellationToken);
        await StoreTokensAsync(tokens);
    }

    public async Task<IReadOnlyList<MicrosoftToDoTaskList>> GetTaskListsAsync(CancellationToken cancellationToken = default)
    {
        var token = await GetAccessTokenAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(token))
            throw new InvalidOperationException("请先在主窗口“设置”页登录 Microsoft To Do。");
        return await new MicrosoftToDoGraphClient(GraphHttpClient, token)
            .ListTaskListsAsync(cancellationToken);
    }

    public Task SaveSelectedTaskListAsync(string taskListId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskListId);
        return _settings.SetAppSettingAsync(TaskListIdSetting, taskListId);
    }

    public async Task SignOutAsync()
    {
        await _tokenLock.WaitAsync();
        try
        {
            _accessToken = null;
            _accessTokenExpiresAt = DateTimeOffset.MinValue;
            await _settings.SetAppSettingAsync(ProtectedRefreshTokenSetting, string.Empty);
            await _settings.SetAppSettingAsync(TaskListIdSetting, string.Empty);
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    public async Task<MicrosoftToDoTask> CreateTaskAsync(
        string taskListId,
        string title,
        string body,
        MicrosoftToDoImportance importance,
        MicrosoftToDoStatus status,
        CancellationToken cancellationToken = default)
    {
        var token = await GetAccessTokenAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(token))
            throw new InvalidOperationException("To Do 登录已过期；请到主窗口“设置”页重新登录。");
        return await new MicrosoftToDoGraphClient(GraphHttpClient, token)
            .CreateTaskAsync(taskListId, title, body, importance, status, cancellationToken);
    }

    private async Task<string?> GetAccessTokenAsync(CancellationToken cancellationToken = default)
    {
        await _tokenLock.WaitAsync(cancellationToken);
        try
        {
            if (_accessToken is not null && _accessTokenExpiresAt > DateTimeOffset.UtcNow.AddMinutes(2))
                return _accessToken;

            var clientId = await _settings.GetAppSettingAsync(ClientIdSetting);
            var protectedRefreshToken = await _settings.GetAppSettingAsync(ProtectedRefreshTokenSetting);
            if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(protectedRefreshToken))
                return null;

            var refreshToken = _secretProtector.Unprotect(protectedRefreshToken);
            using var oauth = new MicrosoftToDoOAuthClient();
            var tokens = await oauth.RefreshAsync(clientId, refreshToken, cancellationToken);
            await StoreTokensAsync(tokens);
            return tokens.AccessToken;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private async Task StoreTokensAsync(MicrosoftToDoOAuthTokens tokens)
    {
        _accessToken = tokens.AccessToken;
        _accessTokenExpiresAt = tokens.ExpiresAt;
        await _settings.SetAppSettingAsync(
            ProtectedRefreshTokenSetting,
            _secretProtector.Protect(tokens.RefreshToken));
    }
}
