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

internal sealed record CodexOAuthRuntimeState(
    CodexOAuthOptions OAuthOptions,
    CodexCompatibilityProfile CompatibilityProfile,
    CodexCompatibilityProfile ModelCatalogProfile)
{
    public static CodexOAuthRuntimeState Unconfigured { get; } = new(
        CodexOAuthOptions.Unconfigured(),
        CodexCompatibilityProfile.Unconfigured(),
        CodexCompatibilityProfile.Unconfigured());
}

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
    private readonly GatewayRuntimeSnapshotStore _snapshots;
    private readonly SemaphoreSlim _reloadLock = new(1, 1);
    public static IReadOnlyList<string> SettingKeys { get; } = Array.AsReadOnly(new[]
    {
        CodexOAuthSettingKeys.UseBuiltInDefaults,
        CodexOAuthSettingKeys.AuthorizationEndpoint,
        CodexOAuthSettingKeys.TokenEndpoint,
        CodexOAuthSettingKeys.ClientId,
        CodexOAuthSettingKeys.ClientSecret,
        CodexOAuthSettingKeys.UserInfoEndpoint,
        CodexOAuthSettingKeys.DeviceAuthorizationEndpoint,
        CodexOAuthSettingKeys.Scope,
        CodexOAuthSettingKeys.ResponsesEndpoint,
        CodexOAuthSettingKeys.Originator,
        CodexOAuthSettingKeys.UserAgent,
        CodexOAuthSettingKeys.ClientVersion,
        CodexOAuthSettingKeys.ProtocolRevision,
        CodexOAuthSettingKeys.ProtocolProfileId
    });

    public CodexOAuthRuntimeConfiguration(
        IConfiguration configuration,
        IStoredGatewayConfigurationRepository repository,
        IReversibleSecretProtector secretProtector,
        ILogger<CodexOAuthRuntimeConfiguration> logger,
        GatewayRuntimeSnapshotStore? snapshots = null)
    {
        _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _secretProtector = secretProtector ?? throw new ArgumentNullException(nameof(secretProtector));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _snapshots = snapshots ?? new GatewayRuntimeSnapshotStore(new HttpContextAccessor());
    }

    public CodexOAuthOptions OAuthOptions
    {
        get => _snapshots.Current.CodexOAuth.OAuthOptions;
    }

    public CodexCompatibilityProfile CompatibilityProfile
    {
        get => _snapshots.Current.CodexOAuth.CompatibilityProfile;
    }

    public bool IsOAuthConfigured => OAuthOptions.IsConfigured;

    public CodexCompatibilityProfile ModelCatalogProfile
    {
        get => _snapshots.Current.CodexOAuth.ModelCatalogProfile;
    }

    public bool IsCompatibilityProfileConfigured => CompatibilityProfile.Enabled;

    public CodexOAuthConfigurationStatus GetStatus()
    {
        var state = _snapshots.Current.CodexOAuth;
        return new CodexOAuthConfigurationStatus(
            state.OAuthOptions.IsConfigured,
            state.OAuthOptions.IsConfigured && state.OAuthOptions.DeviceAuthorizationEndpoint is not null,
            state.OAuthOptions.IsConfigured,
            state.CompatibilityProfile.Enabled,
            !string.IsNullOrWhiteSpace(state.OAuthOptions.ClientSecret));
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
        await _reloadLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var values = await _repository.GetAppSettingsAsync(SettingKeys, cancellationToken).ConfigureAwait(false);
            _snapshots.ReplaceCodexOAuth(Prepare(values));
        }
        finally
        {
            _reloadLock.Release();
        }
    }

    internal CodexOAuthRuntimeState Prepare(IReadOnlyDictionary<string, string?> persistedSettings)
    {
        ArgumentNullException.ThrowIfNull(persistedSettings);
        var useBuiltInDefaults = ReadBooleanSetting(persistedSettings, CodexOAuthSettingKeys.UseBuiltInDefaults, "UseBuiltInDefaults", true);
        string? Read(string key, string suffix) => useBuiltInDefaults ? null : ReadSetting(persistedSettings, key, suffix);
        var clientSecret = useBuiltInDefaults ? null : ReadClientSecret(persistedSettings);
        var oauthOptions = CreateOAuthOptions(
            Read(CodexOAuthSettingKeys.AuthorizationEndpoint, "AuthorizationEndpoint"),
            Read(CodexOAuthSettingKeys.TokenEndpoint, "TokenEndpoint"),
            Read(CodexOAuthSettingKeys.ClientId, "ClientId"),
            clientSecret,
            Read(CodexOAuthSettingKeys.UserInfoEndpoint, "UserInfoEndpoint"),
            Read(CodexOAuthSettingKeys.DeviceAuthorizationEndpoint, "DeviceAuthorizationEndpoint"),
            Read(CodexOAuthSettingKeys.Scope, "Scope"));
        var compatibilityProfile = CreateCompatibilityProfile(
            Read(CodexOAuthSettingKeys.ResponsesEndpoint, "ResponsesEndpoint"),
            Read(CodexOAuthSettingKeys.Originator, "Originator"),
            Read(CodexOAuthSettingKeys.UserAgent, "UserAgent"),
            Read(CodexOAuthSettingKeys.ClientVersion, "ClientVersion"),
            Read(CodexOAuthSettingKeys.ProtocolRevision, "ProtocolRevision"),
            Read(CodexOAuthSettingKeys.ProtocolProfileId, "ProtocolProfileId")) with
            { UseDetectedClientVersion = useBuiltInDefaults };
        var modelCatalogProfile = useBuiltInDefaults
            ? compatibilityProfile with
            {
                ClientVersion = CodexOAuthDefaults.ModelsClientVersion,
                UserAgent = "codex_cli_rs/" + CodexOAuthDefaults.ModelsClientVersion
            }
            : compatibilityProfile;
        return new CodexOAuthRuntimeState(oauthOptions, compatibilityProfile, modelCatalogProfile);
    }

    private string? ReadSetting(
        IReadOnlyDictionary<string, string?> persistedSettings,
        string persistedKey,
        string configurationKeySuffix)
    {
        return persistedSettings.TryGetValue(persistedKey, out var persisted) && persisted is not null
            ? persisted
            : _configuration[ConfigurationPrefix + configurationKeySuffix];
    }

    private bool ReadBooleanSetting(
        IReadOnlyDictionary<string, string?> persistedSettings,
        string persistedKey,
        string configurationKeySuffix,
        bool defaultValue)
    {
        var value = ReadSetting(persistedSettings, persistedKey, configurationKeySuffix);
        return bool.TryParse(value, out var parsed) ? parsed : defaultValue;
    }

    private string? ReadClientSecret(IReadOnlyDictionary<string, string?> persistedSettings)
    {
        if (!persistedSettings.TryGetValue(CodexOAuthSettingKeys.ClientSecret, out var persisted) || persisted is null)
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
