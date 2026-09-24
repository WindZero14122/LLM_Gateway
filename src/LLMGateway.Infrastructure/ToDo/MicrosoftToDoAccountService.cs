using LLMGateway.Infrastructure.Persistence;

namespace LLMGateway.Infrastructure.ToDo;

/// <summary>Shared Microsoft To Do account and task-list access for Settings and inspiration export.</summary>
public sealed class MicrosoftToDoAccountService
{
    public const string ClientIdSetting = "MicrosoftToDo.ClientId";
    public const string CustomClientIdSetting = "MicrosoftToDo.CustomClientId";
    public const string ProtectedRefreshTokenSetting = "MicrosoftToDo.ProtectedRefreshToken";
    public const string TaskListIdSetting = "MicrosoftToDo.ListId";

    private static readonly HttpClient SharedGraphHttpClient = new(new SocketsHttpHandler
    {
        UseCookies = false,
        AllowAutoRedirect = false
    })
    {
        Timeout = TimeSpan.FromSeconds(30)
    };

    private readonly SqliteGatewayConfigurationRepository _settings;
    private readonly IReversibleSecretProtector _secretProtector;
    private readonly Func<IMicrosoftToDoOAuthClient> _oauthClientFactory;
    private readonly HttpClient _graphHttpClient;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private readonly SemaphoreSlim _interactiveLoginLock = new(1, 1);
    private string? _accessToken;
    private DateTimeOffset _accessTokenExpiresAt;

    public MicrosoftToDoAccountService(
        SqliteGatewayConfigurationRepository settings,
        IReversibleSecretProtector secretProtector,
        string? defaultClientId = null,
        Func<IMicrosoftToDoOAuthClient>? oauthClientFactory = null,
        HttpClient? graphHttpClient = null)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _secretProtector = secretProtector ?? throw new ArgumentNullException(nameof(secretProtector));
        DefaultClientId = defaultClientId?.Trim() ?? string.Empty;
        _oauthClientFactory = oauthClientFactory ?? (() => new MicrosoftToDoOAuthClient());
        _graphHttpClient = graphHttpClient ?? SharedGraphHttpClient;
    }

    /// <summary>The public project application ID compiled into the desktop app; empty until configured by the project owner.</summary>
    public string DefaultClientId { get; }

    /// <summary>The client ID bound to the currently saved refresh token, including legacy installations.</summary>
    public Task<string?> GetClientIdAsync() => _settings.GetAppSettingAsync(ClientIdSetting);

    public Task<string?> GetCustomClientIdAsync() => _settings.GetAppSettingAsync(CustomClientIdSetting);

    public Task<string?> GetSelectedTaskListIdAsync() => _settings.GetAppSettingAsync(TaskListIdSetting);

    public async Task<bool> HasSavedCredentialsAsync()
        => !string.IsNullOrWhiteSpace(await _settings.GetAppSettingAsync(ProtectedRefreshTokenSetting));

    public Task SaveCustomClientIdAsync(string clientId)
    {
        ArgumentNullException.ThrowIfNull(clientId);
        var trimmed = clientId.Trim();
        if (trimmed.Length > 256 || trimmed.Any(char.IsControl))
            throw new ArgumentException("Microsoft Entra Client ID 格式无效。", nameof(clientId));
        return _settings.SetAppSettingAsync(CustomClientIdSetting, trimmed);
    }

    public async Task SignInWithDefaultClientAsync(CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(DefaultClientId))
            throw new InvalidOperationException("此版本尚未配置项目方 Microsoft Entra 应用；请稍后更新，或在高级设置中使用自定义应用登录。");

        await SignInAsync(DefaultClientId, cancellationToken).ConfigureAwait(false);
    }

    public async Task SignInWithCustomClientAsync(
        string clientId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        var trimmed = clientId.Trim();
        await SaveCustomClientIdAsync(trimmed).ConfigureAwait(false);
        await SignInAsync(trimmed, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Completes browser authorization before replacing the active account credentials.</summary>
    public async Task SignInAsync(string clientId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        var requestedClientId = clientId.Trim();

        await _interactiveLoginLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            MicrosoftToDoOAuthTokens tokens;
            using (var oauth = _oauthClientFactory())
                tokens = await oauth.AuthorizeAsync(requestedClientId, cancellationToken).ConfigureAwait(false);

            await _tokenLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await _settings.SetAppSettingsAsync(new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [ClientIdSetting] = requestedClientId,
                    [ProtectedRefreshTokenSetting] = _secretProtector.Protect(tokens.RefreshToken),
                    [TaskListIdSetting] = string.Empty
                }, cancellationToken).ConfigureAwait(false);

                _accessToken = tokens.AccessToken;
                _accessTokenExpiresAt = tokens.ExpiresAt;
            }
            finally
            {
                _tokenLock.Release();
            }
        }
        finally
        {
            _interactiveLoginLock.Release();
        }
    }

    public async Task<IReadOnlyList<MicrosoftToDoTaskList>> GetTaskListsAsync(CancellationToken cancellationToken = default)
    {
        var token = await GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(token))
            throw new InvalidOperationException("请先在主窗口“设置”页登录 Microsoft To Do。");
        return await new MicrosoftToDoGraphClient(_graphHttpClient, token)
            .ListTaskListsAsync(cancellationToken).ConfigureAwait(false);
    }

    public Task SaveSelectedTaskListAsync(string taskListId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskListId);
        return _settings.SetAppSettingAsync(TaskListIdSetting, taskListId);
    }

    public async Task SignOutAsync()
    {
        await _tokenLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await _settings.SetAppSettingsAsync(new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [ClientIdSetting] = string.Empty,
                [ProtectedRefreshTokenSetting] = string.Empty,
                [TaskListIdSetting] = string.Empty
            }).ConfigureAwait(false);

            _accessToken = null;
            _accessTokenExpiresAt = DateTimeOffset.MinValue;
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
        var token = await GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(token))
            throw new InvalidOperationException("To Do 登录已过期；请到主窗口“设置”页重新登录。");
        return await new MicrosoftToDoGraphClient(_graphHttpClient, token)
            .CreateTaskAsync(taskListId, title, body, importance, status, cancellationToken).ConfigureAwait(false);
    }

    private async Task<string?> GetAccessTokenAsync(CancellationToken cancellationToken = default)
    {
        await _tokenLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_accessToken is not null && _accessTokenExpiresAt > DateTimeOffset.UtcNow.AddMinutes(2))
                return _accessToken;

            var clientId = await _settings.GetAppSettingAsync(ClientIdSetting, cancellationToken).ConfigureAwait(false);
            var protectedRefreshToken = await _settings.GetAppSettingAsync(ProtectedRefreshTokenSetting, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(protectedRefreshToken))
                return null;

            var refreshToken = _secretProtector.Unprotect(protectedRefreshToken);
            MicrosoftToDoOAuthTokens tokens;
            using (var oauth = _oauthClientFactory())
                tokens = await oauth.RefreshAsync(clientId, refreshToken, cancellationToken).ConfigureAwait(false);

            await _settings.SetAppSettingAsync(
                ProtectedRefreshTokenSetting,
                _secretProtector.Protect(tokens.RefreshToken),
                cancellationToken).ConfigureAwait(false);
            _accessToken = tokens.AccessToken;
            _accessTokenExpiresAt = tokens.ExpiresAt;
            return _accessToken;
        }
        finally
        {
            _tokenLock.Release();
        }
    }
}
