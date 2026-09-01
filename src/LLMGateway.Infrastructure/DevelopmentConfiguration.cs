using System.Text.Json;
using System.Text.Json.Serialization;
using LLMGateway.Core;

namespace LLMGateway.Infrastructure;

/// <summary>
/// A provider configuration deliberately contains only a protected API key.
/// Plain provider keys must be passed to <see cref="JsonFileDevelopmentConfigurationStore.SetProviderApiKey"/>,
/// which protects them before writing this model.
/// </summary>
public sealed record ProviderConfiguration(
    string ProviderId,
    string BaseUrl,
    string ProtectedApiKey,
    string? DefaultModel = null,
    bool Enabled = true);

/// <summary>Small, file-serializable development configuration.</summary>
public sealed class DevelopmentConfiguration
{
    public string? LocalApiKeyHash { get; set; }

    public List<ProviderConfiguration> Providers { get; set; } = new();
}

public interface IDevelopmentConfigurationStore
{
    DevelopmentConfiguration Load();

    void Save(DevelopmentConfiguration configuration);
}

/// <summary>
/// JSON configuration store for local development. Writes are atomic and the
/// serialized model has no prompt, response, or plaintext provider-key fields.
/// </summary>
public class JsonFileDevelopmentConfigurationStore : IDevelopmentConfigurationStore, IProviderCredentialResolver
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        AllowTrailingCommas = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    private readonly string _filePath;
    private readonly IReversibleSecretProtector? _protector;
    private readonly object _sync = new();

    public JsonFileDevelopmentConfigurationStore(
        string filePath,
        IReversibleSecretProtector? protector = null)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new ArgumentException("A configuration file path is required.", nameof(filePath));
        }

        _filePath = Path.GetFullPath(filePath);
        _protector = protector;
        var directory = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }
    }

    public JsonFileDevelopmentConfigurationStore(
        IDataDirectoryProvider dataDirectoryProvider,
        IReversibleSecretProtector? protector = null,
        string fileName = "development.json")
        : this(
            (dataDirectoryProvider ?? throw new ArgumentNullException(nameof(dataDirectoryProvider)))
                .GetFilePath(fileName),
            protector)
    {
    }

    public string FilePath => _filePath;

    public DevelopmentConfiguration Load()
    {
        lock (_sync)
        {
            if (!File.Exists(_filePath))
            {
                return new DevelopmentConfiguration();
            }

            try
            {
                using var stream = new FileStream(
                    _filePath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read,
                    bufferSize: 4096,
                    options: FileOptions.SequentialScan);

                return JsonSerializer.Deserialize<DevelopmentConfiguration>(stream, SerializerOptions)
                    ?? new DevelopmentConfiguration();
            }
            catch (JsonException exception)
            {
                // Do not include file content in the exception. It may contain
                // an encrypted value or another administrator-managed secret.
                throw new InvalidDataException("The development configuration is not valid JSON.", exception);
            }
        }
    }

    public void Save(DevelopmentConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        Validate(configuration);

        lock (_sync)
        {
            var directory = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var temporaryPath = _filePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = new FileStream(
                           temporaryPath,
                           FileMode.CreateNew,
                           FileAccess.Write,
                           FileShare.None,
                           bufferSize: 4096,
                           options: FileOptions.WriteThrough))
                {
                    JsonSerializer.Serialize(stream, configuration, SerializerOptions);
                    stream.Flush(flushToDisk: true);
                }

                File.Move(temporaryPath, _filePath, overwrite: true);
            }
            finally
            {
                if (File.Exists(temporaryPath))
                {
                    File.Delete(temporaryPath);
                }
            }
        }
    }

    /// <summary>
    /// Protects a provider key and stores only the resulting envelope.
    /// </summary>
    public ProviderConfiguration SetProviderApiKey(
        string providerId,
        string baseUrl,
        string plaintextApiKey,
        string? defaultModel = null,
        bool enabled = true)
    {
        if (_protector is null)
        {
            throw new InvalidOperationException("A secret protector is required to set a provider API key.");
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        ArgumentException.ThrowIfNullOrWhiteSpace(baseUrl);
        ArgumentException.ThrowIfNullOrWhiteSpace(plaintextApiKey);

        var provider = new ProviderConfiguration(
            providerId,
            baseUrl,
            _protector.Protect(plaintextApiKey),
            defaultModel,
            enabled);

        var configuration = Load();
        configuration.Providers.RemoveAll(item =>
            string.Equals(item.ProviderId, providerId, StringComparison.OrdinalIgnoreCase));
        configuration.Providers.Add(provider);
        Save(configuration);
        return provider;
    }

    public bool TryGetProvider(string providerId, out ProviderConfiguration? provider)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        provider = Load().Providers.Find(item =>
            string.Equals(item.ProviderId, providerId, StringComparison.OrdinalIgnoreCase));
        return provider is not null;
    }

    /// <summary>Decrypts a key only for immediate use by a provider client.</summary>
    public string GetProviderApiKey(string providerId)
    {
        if (_protector is null)
        {
            throw new InvalidOperationException("A secret protector is required to read a provider API key.");
        }

        if (!TryGetProvider(providerId, out var provider) || provider is null)
        {
            throw new KeyNotFoundException("The requested provider is not configured.");
        }

        return _protector.Unprotect(provider.ProtectedApiKey);
    }

    public void SetLocalApiKeyHash(string storedHash)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storedHash);
        var configuration = Load();
        configuration.LocalApiKeyHash = storedHash;
        Save(configuration);
    }

    private static void Validate(DevelopmentConfiguration configuration)
    {
        if (configuration.Providers is null)
        {
            throw new ArgumentException("Provider configuration cannot be null.", nameof(configuration));
        }

        foreach (var provider in configuration.Providers)
        {
            if (provider is null ||
                string.IsNullOrWhiteSpace(provider.ProviderId) ||
                string.IsNullOrWhiteSpace(provider.BaseUrl) ||
                !WindowsDpapiSecretProtector.IsProtectedEnvelope(provider.ProtectedApiKey))
            {
                throw new ArgumentException("Provider configuration must contain a valid DPAPI envelope.", nameof(configuration));
            }
        }

        if (configuration.LocalApiKeyHash is { Length: > 0 } localHash &&
            !LocalApiKeyService.IsHash(localHash))
        {
            throw new ArgumentException("The local API key hash must be a SHA-256 hash.", nameof(configuration));
        }
    }
}

/// <summary>Short alias for the JSON development configuration store.</summary>
public sealed class FileDevelopmentConfigurationStore : JsonFileDevelopmentConfigurationStore
{
    public FileDevelopmentConfigurationStore(
        string filePath,
        IReversibleSecretProtector? protector = null)
        : base(filePath, protector)
    {
    }

    public FileDevelopmentConfigurationStore(
        IDataDirectoryProvider dataDirectoryProvider,
        IReversibleSecretProtector? protector = null,
        string fileName = "development.json")
        : base(dataDirectoryProvider, protector, fileName)
    {
    }
}
