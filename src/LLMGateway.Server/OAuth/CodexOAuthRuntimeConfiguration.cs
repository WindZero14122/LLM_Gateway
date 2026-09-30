using System.Security.Cryptography;
using System.Text.Json.Serialization;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Providers.Codex;

namespace LLMGateway.Server.OAuth;

/// <summary>
/// Names of the database-backed Codex settings. Values other than the client
/// secret are stored as ordinary configuration text; the client secret is
/// stored under the same key only after DPAPI protection by the desktop UI.
/// The normal OpenAI/Codex flow uses built-in protocol defaults when these
/// optional override keys have never been saved.
/// </summary>
public static class CodexOAuthSettingKeys
{
    public const string UseBuiltInDefaults = "OAuth.Codex.UseBuiltInDefaults";
    public const string AuthorizationEndpoint = "OAuth.Codex.AuthorizationEndpoint";
    public const string TokenEndpoint = "OAuth.Codex.TokenEndpoint";
    public const string ClientId = "OAuth.Codex.ClientId";
    public const string ClientSecret = "OAuth.Codex.ClientSecret";
    public const string UserInfoEndpoint = "OAuth.Codex.UserInfoEndpoint";
    public const string DeviceAuthorizationEndpoint = "OAuth.Codex.DeviceAuthorizationEndpoint";
    public const string Scope = "OAuth.Codex.Scope";
    public const string ResponsesEndpoint = "OAuth.Codex.ResponsesEndpoint";
    public const string Originator = "OAuth.Codex.Originator";
    public const string UserAgent = "OAuth.Codex.UserAgent";
    public const string ClientVersion = "OAuth.Codex.ClientVersion";
    public const string ProtocolRevision = "OAuth.Codex.ProtocolRevision";
    public const string ProtocolProfileId = "OAuth.Codex.ProtocolProfileId";
}

/// <summary>Redacted effective-state view safe for the loopback admin endpoint.</summary>
public sealed record CodexOAuthConfigurationStatus(
    [property: JsonPropertyName("oauthClientConfigured")]
    bool OAuthClientConfigured,
    [property: JsonPropertyName("deviceCodeConfigured")]
    bool DeviceCodeConfigured,
    [property: JsonPropertyName("identityConfigured")]
    bool IdentityConfigured,
    [property: JsonPropertyName("responsesConfigured")]
    bool ResponsesConfigured,
    [property: JsonPropertyName("clientSecretConfigured")]
    bool ClientSecretConfigured);

/// <summary>
/// Runtime OAuth configuration shared by the login and Responses execution
/// paths. Reload swaps complete immutable snapshots so a request never sees
/// a partially updated endpoint/client-id pair.
/// </summary>
public sealed class CodexOAuthRuntimeConfiguration : ICodexConfigurationAccessor
{
    private const string ConfigurationPrefix = "OAuth:Codex:";
    private readonly IConfiguration _configuration;
    private readonly IStoredGatewayConfigurationRepository _repository;
    private readonly IReversibleSecretProtector _secretProtector;
    private readonly ILogger<CodexOAuthRuntimeConfiguration> _logger;
    private readonly object _sync = new();
    private CodexOAuthOptions _oauthOptions = CodexOAuthOptions.Unconfigured();
    private CodexCompatibilityProfile _compatibilityProfile = CodexCompatibilityProfile.Unconfigured();
    private CodexCompatibilityProfile _modelCatalogProfile = CodexCompatibilityProfile.Unconfigured();

    public CodexOAuthRuntimeConfiguration(
        IConfiguration configuration,
        IStoredGatewayConfigurationRepository repository,
        IReversibleSecretProtector secretProtector,
        ILogger<CodexOAuthRuntimeConfiguration> logger)
    {
        _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _secretProtector = secretProtector ?? throw new ArgumentNullException(nameof(secretProtector));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public CodexOAuthOptions OAuthOptions
    {
        get
        {
            lock (_sync)
            {
                return _oauthOptions;
            }
        }
    }

    public CodexCompatibilityProfile CompatibilityProfile
    {
        get
        {
            lock (_sync)
            {
                return _compatibilityProfile;
            }
        }
    }

    public bool IsOAuthConfigured => OAuthOptions.IsConfigured;

    public CodexCompatibilityProfile ModelCatalogProfile
    {
        get { lock (_sync) { return _modelCatalogProfile; } }
    }

    public bool IsCompatibilityProfileConfigured => CompatibilityProfile.Enabled;

    public CodexOAuthConfigurationStatus GetStatus()
    {
        lock (_sync)
        {
            return new CodexOAuthConfigurationStatus(
                _oauthOptions.IsConfigured,
                _oauthOptions.IsConfigured && _oauthOptions.DeviceAuthorizationEndpoint is not null,
                _oauthOptions.IsConfigured,
                _compatibilityProfile.Enabled,
                !string.IsNullOrWhiteSpace(_oauthOptions.ClientSecret));
        }
    }

    /// <summary>
    /// Uses the built-in OpenAI/Codex snapshot by default so legacy manual
    /// fields cannot change the normal login path. Advanced mode reads
    /// persisted overrides first and falls back to appsettings/environment
    /// values. An explicitly persisted empty string intentionally clears the
    /// fallback instead of silently reviving an old process configuration.
    /// </summary>
    public async Task ReloadAsync(CancellationToken cancellationToken = default)
    {
        var useBuiltInDefaults = await ReadBooleanSettingAsync(
            CodexOAuthSettingKeys.UseBuiltInDefaults,
            "UseBuiltInDefaults",
            true,
            cancellationToken).ConfigureAwait(false);

        var authorizationEndpoint = useBuiltInDefaults ? null : await ReadSettingAsync(CodexOAuthSettingKeys.AuthorizationEndpoint, "AuthorizationEndpoint", cancellationToken).ConfigureAwait(false);
        var tokenEndpoint = useBuiltInDefaults ? null : await ReadSettingAsync(CodexOAuthSettingKeys.TokenEndpoint, "TokenEndpoint", cancellationToken).ConfigureAwait(false);
        var clientId = useBuiltInDefaults ? null : await ReadSettingAsync(CodexOAuthSettingKeys.ClientId, "ClientId", cancellationToken).ConfigureAwait(false);
        var clientSecret = useBuiltInDefaults ? null : await ReadClientSecretAsync(cancellationToken).ConfigureAwait(false);
        var userInfoEndpoint = useBuiltInDefaults ? null : await ReadSettingAsync(CodexOAuthSettingKeys.UserInfoEndpoint, "UserInfoEndpoint", cancellationToken).ConfigureAwait(false);
        var deviceAuthorizationEndpoint = useBuiltInDefaults ? null : await ReadSettingAsync(CodexOAuthSettingKeys.DeviceAuthorizationEndpoint, "DeviceAuthorizationEndpoint", cancellationToken).ConfigureAwait(false);
        var scope = useBuiltInDefaults ? null : await ReadSettingAsync(CodexOAuthSettingKeys.Scope, "Scope", cancellationToken).ConfigureAwait(false);
        var responsesEndpoint = useBuiltInDefaults ? null : await ReadSettingAsync(CodexOAuthSettingKeys.ResponsesEndpoint, "ResponsesEndpoint", cancellationToken).ConfigureAwait(false);
        var originator = useBuiltInDefaults ? null : await ReadSettingAsync(CodexOAuthSettingKeys.Originator, "Originator", cancellationToken).ConfigureAwait(false);
        var userAgent = useBuiltInDefaults ? null : await ReadSettingAsync(CodexOAuthSettingKeys.UserAgent, "UserAgent", cancellationToken).ConfigureAwait(false);
        var clientVersion = useBuiltInDefaults ? null : await ReadSettingAsync(CodexOAuthSettingKeys.ClientVersion, "ClientVersion", cancellationToken).ConfigureAwait(false);
        var revision = useBuiltInDefaults ? null : await ReadSettingAsync(CodexOAuthSettingKeys.ProtocolRevision, "ProtocolRevision", cancellationToken).ConfigureAwait(false);
        var profileId = useBuiltInDefaults ? null : await ReadSettingAsync(CodexOAuthSettingKeys.ProtocolProfileId, "ProtocolProfileId", cancellationToken).ConfigureAwait(false);

        var oauthOptions = CreateOAuthOptions(
            authorizationEndpoint,
            tokenEndpoint,
            clientId,
            clientSecret,
            userInfoEndpoint,
            deviceAuthorizationEndpoint,
            scope);
        var compatibilityProfile = CreateCompatibilityProfile(
            responsesEndpoint,
            originator,
            userAgent,
            clientVersion,
            revision,
            profileId);

        lock (_sync)
        {
            _oauthOptions = oauthOptions;
            _compatibilityProfile = compatibilityProfile;
            _modelCatalogProfile = useBuiltInDefaults
                ? compatibilityProfile with
                {
                    ClientVersion = CodexOAuthDefaults.ModelsClientVersion,
                    UserAgent = "codex_cli_rs/" + CodexOAuthDefaults.ModelsClientVersion
                }
                : compatibilityProfile;
        }
    }

    private async Task<string?> ReadSettingAsync(
        string persistedKey,
        string configurationKeySuffix,
        CancellationToken cancellationToken)
    {
        var persisted = await _repository.GetAppSettingAsync(persistedKey, cancellationToken).ConfigureAwait(false);
        return persisted ?? _configuration[ConfigurationPrefix + configurationKeySuffix];
    }

    private async Task<bool> ReadBooleanSettingAsync(
        string persistedKey,
        string configurationKeySuffix,
        bool defaultValue,
        CancellationToken cancellationToken)
    {
        var value = await ReadSettingAsync(persistedKey, configurationKeySuffix, cancellationToken).ConfigureAwait(false);
        return bool.TryParse(value, out var parsed) ? parsed : defaultValue;
    }

    private async Task<string?> ReadClientSecretAsync(CancellationToken cancellationToken)
    {
        var persisted = await _repository.GetAppSettingAsync(CodexOAuthSettingKeys.ClientSecret, cancellationToken).ConfigureAwait(false);
        if (persisted is null)
        {
            return _configuration[ConfigurationPrefix + "ClientSecret"];
        }

        if (string.IsNullOrWhiteSpace(persisted))
        {
            return null;
        }

        try
        {
            return _secretProtector.Unprotect(persisted);
        }
        catch (Exception exception) when (exception is ArgumentException or FormatException or CryptographicException)
        {
            _logger.LogWarning(exception, "The persisted Codex OAuth client secret could not be decrypted; OAuth remains unconfigured until it is saved again.");
            return null;
        }
    }

    private CodexOAuthOptions CreateOAuthOptions(
        string? authorizationEndpoint,
        string? tokenEndpoint,
        string? clientId,
        string? clientSecret,
        string? userInfoEndpoint,
        string? deviceAuthorizationEndpoint,
        string? scope)
    {
        var view = new DictionaryConfigurationView(new Dictionary<string, string?>
        {
            ["AuthorizationEndpoint"] = authorizationEndpoint,
            ["TokenEndpoint"] = tokenEndpoint,
            ["ClientId"] = clientId,
            ["ClientSecret"] = clientSecret,
            ["UserInfoEndpoint"] = userInfoEndpoint,
            ["DeviceAuthorizationEndpoint"] = deviceAuthorizationEndpoint,
            ["Scope"] = scope
        });

        try
        {
            return CodexOAuthConfiguration.TryCreate(view, out var options) && options is not null
                ? options
                : CodexOAuthOptions.Unconfigured();
        }
        catch (ArgumentException exception)
        {
            _logger.LogWarning(exception, "The configured Codex OAuth settings are invalid; OAuth remains unconfigured.");
            return CodexOAuthOptions.Unconfigured();
        }
    }

    private CodexCompatibilityProfile CreateCompatibilityProfile(
        string? responsesEndpoint,
        string? originator,
        string? userAgent,
        string? clientVersion,
        string? revision,
        string? profileId)
    {
        var view = new DictionaryConfigurationView(new Dictionary<string, string?>
        {
            ["ResponsesEndpoint"] = responsesEndpoint,
            ["Originator"] = originator,
            ["UserAgent"] = userAgent,
            ["ClientVersion"] = clientVersion,
            ["Revision"] = revision,
            ["ProfileId"] = profileId
        });

        try
        {
            return CodexOAuthConfiguration.TryCreateCompatibilityProfile(view, out var profile) && profile is not null
                ? profile
                : CodexCompatibilityProfile.Unconfigured();
        }
        catch (ArgumentException exception)
        {
            _logger.LogWarning(exception, "The configured Codex Responses profile is invalid; Codex execution remains disabled.");
            return CodexCompatibilityProfile.Unconfigured();
        }
    }
}
