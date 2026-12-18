using System.Text.RegularExpressions;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Infrastructure;

namespace LLMGateway.App;

/// <summary>
/// Explicit, reversible integration with the current Windows user's Codex profile.
/// Constructing or querying status is read-only; configuration is changed only by Apply/Restore.
/// </summary>
public sealed class CodexIntegrationManager
{
    public const string RestoreButtonLabel = "恢复原始配置";
    public const string RestoreDescription = "恢复 Codex 原来的模型设置；本机加密保存的密钥文件会保留，之后可用于重新连接。";

    private const string AuthScriptContents = """
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
try {
    # Windows PowerShell 5.1 does not load System.Security by default, so
    # ProtectedData must be resolved from that assembly before first use.
    Add-Type -AssemblyName System.Security | Out-Null
    [System.Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
    $envelopePath = Join-Path $PSScriptRoot 'api-key.dpapi'
    $envelope = [System.IO.File]::ReadAllText($envelopePath).Trim()
    if (-not $envelope.StartsWith('dpapi:v1:', [System.StringComparison]::Ordinal)) { throw 'invalid' }
    $cipher = [System.Convert]::FromBase64String($envelope.Substring('dpapi:v1:'.Length))
    $clear = [System.Security.Cryptography.ProtectedData]::Unprotect(
        $cipher,
        $null,
        [System.Security.Cryptography.DataProtectionScope]::CurrentUser)
    try {
        [System.Console]::Out.Write([System.Text.Encoding]::UTF8.GetString($clear))
    }
    finally {
        [System.Array]::Clear($clear, 0, $clear.Length)
        [System.Array]::Clear($cipher, 0, $cipher.Length)
    }
}
catch {
    [System.Console]::Error.WriteLine('LLM Gateway credential retrieval failed.')
    exit 1
}
""";

    private readonly Func<string> _profileDirectoryProvider;
    private readonly Func<CodexUserConfigNativeContext, string>? _nativeContextChanged;

    public CodexIntegrationManager(Func<CodexUserConfigNativeContext, string>? nativeContextChanged = null)
        : this(ResolveProfileDirectory, nativeContextChanged)
    {
    }

    internal CodexIntegrationManager(Func<string> profileDirectoryProvider,
        Func<CodexUserConfigNativeContext, string>? nativeContextChanged = null)
    {
        _profileDirectoryProvider = profileDirectoryProvider ?? throw new ArgumentNullException(nameof(profileDirectoryProvider));
        _nativeContextChanged = nativeContextChanged;
    }

    public CodexIntegrationStatus GetStatus()
    {
        var paths = GetPaths();
        try
        {
            string? config = null;
            var configExists = File.Exists(paths.ConfigPath);
            if (configExists)
            {
                config = ReadConfig(paths.ConfigPath).Text;
            }
            var configState = CodexUserConfigEditor.Inspect(config);
            var approvalConfiguration = configExists
                ? CodexApprovalConfigurationInspector.Inspect(config)
                : new CodexApprovalConfigurationDiagnostic(null, null, null, false, false, false);
            var assetsExist = File.Exists(paths.CatalogPath) &&
                              File.Exists(paths.ProtectedKeyPath) &&
                              File.Exists(paths.AuthScriptPath) &&
                              WindowsDpapiSecretProtector.IsProtectedEnvelope(File.ReadAllText(paths.ProtectedKeyPath, Encoding.UTF8).Trim()) &&
                              File.ReadAllText(paths.AuthScriptPath, Encoding.UTF8) == AuthScriptContents;
            if (assetsExist)
            {
                try { ValidateCatalog(File.ReadAllText(paths.CatalogPath, Encoding.UTF8)); }
                catch (ArgumentException) { assetsExist = false; }
            }
            return new CodexIntegrationStatus(
                configState,
                assetsExist,
                paths.ProfileDirectory,
                paths.ConfigPath,
                paths.CatalogPath,
                paths.BackupPath,
                approvalConfiguration)
            {
                CanRepairConfiguration = configState == CodexUserConfigStatus.Invalid &&
                    CodexUserConfigEditor.TryRepairMissingContextWindowAnchor(config, out _)
            };
        }
        catch
        {
            return new CodexIntegrationStatus(
                CodexUserConfigStatus.Invalid,
                false,
                paths.ProfileDirectory,
                paths.ConfigPath,
                paths.CatalogPath,
                paths.BackupPath,
                new CodexApprovalConfigurationDiagnostic(null, null, null, false, false, false));
        }
    }

    /// <summary>Repairs only a missing, unambiguous context recovery marker.</summary>
    public string RepairConfiguration()
    {
        var paths = GetPaths();
        var (current, encoding) = ReadConfig(paths.ConfigPath);
        if (!CodexUserConfigEditor.TryRepairMissingContextWindowAnchor(current, out var updated))
            throw new InvalidOperationException("当前配置无法一键修复。网关没有替换配置。");

        // Store a new backup of what is being replaced, never the first-connect backup.
        var backupPath = paths.ConfigPath + ".llm-gateway-repair-" + Guid.NewGuid().ToString("N") + ".bak";
        AtomicWriteConfig(paths.ConfigPath, updated, encoding, expectedExists: true, expectedText: current, replacementBackupPath: backupPath);
        var backup = ReadConfig(backupPath);
        var actual = ReadConfig(paths.ConfigPath);
        if (!string.Equals(backup.Text, current, StringComparison.Ordinal) ||
            !backup.Encoding.GetPreamble().AsSpan().SequenceEqual(encoding.GetPreamble()) ||
            !string.Equals(actual.Text, updated, StringComparison.Ordinal) ||
            CodexUserConfigEditor.Inspect(actual.Text) != CodexUserConfigStatus.Applied)
            throw new InvalidOperationException($"修复时配置发生变化，请核对当前文件和备份 {Path.GetFileName(backupPath)}。");

        return backupPath;
    }

    /// <summary>Reads native root context overrides without requiring a Gateway connection.</summary>
    public CodexUserConfigNativeContext GetNativeContext()
    {
        var paths = GetPaths();
        var config = File.Exists(paths.ConfigPath) ? ReadConfig(paths.ConfigPath).Text : string.Empty;
        var status = CodexUserConfigEditor.Inspect(config);
        if (status == CodexUserConfigStatus.Invalid)
            throw new InvalidOperationException("Codex root settings are invalid; native context values were not read.");
        return CodexUserConfigEditor.ReadNativeContext(config);
    }

    /// <summary>Updates or removes the native root context window while disconnected.</summary>
    public CodexUserConfigNativeContext ApplyNativeContext(int? modelContextWindow)
    {
        var paths = GetPaths();
        var configExisted = File.Exists(paths.ConfigPath);
        (string Text, Encoding Encoding)? snapshot = configExisted ? ReadConfig(paths.ConfigPath) : null;
        var current = snapshot?.Text ?? string.Empty;
        if (CodexUserConfigEditor.Inspect(current) is not CodexUserConfigStatus.NotApplied)
            throw new InvalidOperationException("Disconnect the Gateway and resolve any Codex config conflicts before changing the native context window.");
        var updated = modelContextWindow is { } value
            ? CodexUserConfigEditor.ApplyContextWindowOnly(current, value)
            : CodexUserConfigEditor.RemoveContextWindowOverride(current);
        if (!configExisted || current.Length == 0)
        {
            var directory = Path.GetDirectoryName(paths.ConfigPath) ?? throw new InvalidOperationException("The Codex profile directory is unavailable.");
            Directory.CreateDirectory(directory);
        }
        AtomicWriteConfig(paths.ConfigPath, updated, snapshot?.Encoding ?? new UTF8Encoding(false), configExisted, current);
        var result = CodexUserConfigEditor.ReadNativeContext(updated);
        _nativeContextChanged?.Invoke(result);
        return result;
    }

    /// <summary>
    /// Drops the legacy Gateway-managed compact override after a successful
    /// read so Codex follows its current model default and 90% policy.
    /// </summary>
    public CodexUserConfigNativeContext NormalizeLegacyNativeContext()
    {
        var paths = GetPaths();
        if (!File.Exists(paths.ConfigPath)) return new CodexUserConfigNativeContext(null, null, false);
        var snapshot = ReadConfig(paths.ConfigPath);
        var current = snapshot.Text;
        if (CodexUserConfigEditor.Inspect(current) != CodexUserConfigStatus.Applied)
            return CodexUserConfigEditor.ReadNativeContext(current);
        var values = CodexUserConfigEditor.ReadNativeContext(current);
        if (values.IsManaged is false)
            return values;
        var updated = CodexUserConfigEditor.RemoveCompactOverride(current);
        if (string.Equals(updated, current, StringComparison.Ordinal))
            return values;
        AtomicWriteConfig(paths.ConfigPath, updated, snapshot.Encoding, expectedExists: true, expectedText: current);
        var result = CodexUserConfigEditor.ReadNativeContext(updated);
        _nativeContextChanged?.Invoke(result);
        return result;
    }

    /// <summary>Writes a native first-party subagent default without treating it as a Gateway-catalog model.</summary>
    public void ApplyNativeSubagent(CodexSubagentTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        ApplySubagentCore(target, requireGatewayCatalog: false);
    }

    /// <summary>Installs or updates the managed settings after an explicit UI action.</summary>
    public void Apply(
        string protectedApiKeyEnvelope,
        string catalogJson,
        int gatewayPort,
        CodexSubagentSelection? subagentSelection = null)
    {
        if (!WindowsDpapiSecretProtector.IsProtectedEnvelope(protectedApiKeyEnvelope))
            throw new ArgumentException("A valid DPAPI-protected Gateway API key is required.", nameof(protectedApiKeyEnvelope));
        ValidateCatalog(catalogJson);
        if (gatewayPort is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(gatewayPort));

        var paths = GetPaths();
        Directory.CreateDirectory(paths.IntegrationDirectory);
        var configExisted = File.Exists(paths.ConfigPath);
        (string Text, Encoding Encoding)? configSnapshot = configExisted ? ReadConfig(paths.ConfigPath) : null;
        var configEncoding = configSnapshot?.Encoding ?? new UTF8Encoding(false);
        var current = configSnapshot?.Text;
        var configState = CodexUserConfigEditor.Inspect(current);
        if (configState == CodexUserConfigStatus.Invalid)
            throw new InvalidOperationException("Codex integration settings were changed or are ambiguous; no changes were applied.");

        var updated = CodexUserConfigEditor.Apply(current, paths.CatalogPath, gatewayPort, paths.AuthScriptPath, catalogJson);
        updated = ApplySubagentSelection(updated, subagentSelection, catalogJson);
        if (configState == CodexUserConfigStatus.NotApplied && File.Exists(paths.ConfigPath))
            CreateOriginalBackup(paths.ConfigPath, paths.BackupPath);

        var previousEnvelope = File.Exists(paths.ProtectedKeyPath) ? File.ReadAllText(paths.ProtectedKeyPath, Encoding.UTF8) : null;
        var previousAuthScript = File.Exists(paths.AuthScriptPath) ? File.ReadAllText(paths.AuthScriptPath, Encoding.UTF8) : null;
        var previousCatalog = File.Exists(paths.CatalogPath) ? File.ReadAllText(paths.CatalogPath, Encoding.UTF8) : null;
        var configWritten = false;
        try
        {
            AtomicWrite(paths.ProtectedKeyPath, protectedApiKeyEnvelope.Trim() + Environment.NewLine, new UTF8Encoding(false));
            AtomicWrite(paths.AuthScriptPath, AuthScriptContents, new UTF8Encoding(false));
            AtomicWrite(paths.CatalogPath, FormatCatalog(catalogJson), new UTF8Encoding(false));
            AtomicWriteConfig(paths.ConfigPath, updated, configEncoding, configExisted, current);
            configWritten = true;
            VerifyWrittenIntegration(paths, updated, catalogJson, gatewayPort);
            CheckManagedReferences(
                CodexUserConfigEditor.InspectManagedReferences(updated),
                paths.CatalogPath,
                gatewayPort);
        }
        catch
        {
            try
            {
                RestoreOptionalFile(paths.ProtectedKeyPath, previousEnvelope);
                RestoreOptionalFile(paths.AuthScriptPath, previousAuthScript);
                RestoreOptionalFile(paths.CatalogPath, previousCatalog);
                if (configWritten)
                    RollbackWrittenConfig(paths.ConfigPath, current, configEncoding, updated);
            }
            catch
            {
                throw new InvalidOperationException("The Codex integration update and rollback both failed; check integration status before use.");
            }

            throw;
        }
    }
    /// <summary>Refreshes the generated model catalog without switching Codex providers.</summary>
    public void Refresh(
        string protectedApiKeyEnvelope,
        string catalogJson,
        CodexSubagentSelection? subagentSelection = null)
    {
        if (!WindowsDpapiSecretProtector.IsProtectedEnvelope(protectedApiKeyEnvelope))
            throw new ArgumentException("A valid DPAPI-protected Gateway API key is required.", nameof(protectedApiKeyEnvelope));
        ValidateCatalog(catalogJson);
        var paths = GetPaths();
        if (!File.Exists(paths.ConfigPath))
            throw new InvalidOperationException("The Codex integration is not intact; the model catalog was not synchronized.");
        var configSnapshot = ReadConfig(paths.ConfigPath);
        var currentConfig = configSnapshot.Text;
        if (CodexUserConfigEditor.Inspect(currentConfig) != CodexUserConfigStatus.Applied)
            throw new InvalidOperationException("The Codex integration is not intact; the model catalog was not synchronized.");
        if (!File.Exists(paths.ProtectedKeyPath) ||
            !WindowsDpapiSecretProtector.IsProtectedEnvelope(File.ReadAllText(paths.ProtectedKeyPath, Encoding.UTF8).Trim()) ||
            !File.Exists(paths.AuthScriptPath) || File.ReadAllText(paths.AuthScriptPath, Encoding.UTF8) != AuthScriptContents)
            throw new InvalidOperationException("The Codex integration support files are missing or changed; the model catalog was not synchronized.");

        var previousEnvelope = File.ReadAllText(paths.ProtectedKeyPath, Encoding.UTF8);
        var previousCatalog = File.ReadAllText(paths.CatalogPath, Encoding.UTF8);
        var updatedConfig = CodexUserConfigEditor.Apply(
            currentConfig,
            paths.CatalogPath,
            CodexUserConfigEditor.ReadManagedGatewayPort(currentConfig),
            paths.AuthScriptPath,
            catalogJson);
        updatedConfig = ApplySubagentSelection(updatedConfig, subagentSelection, catalogJson);
        var configWritten = false;
        try
        {
            AtomicWrite(paths.ProtectedKeyPath, protectedApiKeyEnvelope.Trim() + Environment.NewLine, new UTF8Encoding(false));
            AtomicWrite(paths.CatalogPath, FormatCatalog(catalogJson), new UTF8Encoding(false));
            AtomicWriteConfig(paths.ConfigPath, updatedConfig, configSnapshot.Encoding, expectedExists: true, expectedText: currentConfig);
            configWritten = true;
            var gatewayPort = CodexUserConfigEditor.ReadManagedGatewayPort(updatedConfig);
            VerifyWrittenIntegration(paths, updatedConfig, catalogJson, gatewayPort);
            CheckManagedReferences(
                CodexUserConfigEditor.InspectManagedReferences(updatedConfig),
                paths.CatalogPath,
                gatewayPort);
        }
        catch
        {
            // Best-effort rollback keeps config, catalog and key on one revision.
            try
            {
                AtomicWrite(paths.ProtectedKeyPath, previousEnvelope, new UTF8Encoding(false));
                AtomicWrite(paths.CatalogPath, previousCatalog, new UTF8Encoding(false));
                if (configWritten)
                    AtomicWriteConfig(paths.ConfigPath, currentConfig, configSnapshot.Encoding, expectedExists: true, expectedText: updatedConfig);
            }
            catch
            {
                throw new InvalidOperationException("The Codex integration refresh and rollback both failed; check integration status before use.");
            }
            throw new InvalidOperationException("The Codex integration refresh failed; the previous credentials and catalog were restored.");
        }
    }

    /// <summary>Refreshes the catalog using the existing DPAPI envelope for compatibility.</summary>
    public void Refresh(string catalogJson)
    {
        var paths = GetPaths();
        if (!File.Exists(paths.ProtectedKeyPath))
            throw new InvalidOperationException("The protected Gateway API key is missing; provide the current key to refresh.");
        var protectedEnvelope = File.ReadAllText(paths.ProtectedKeyPath, Encoding.UTF8).Trim();
        Refresh(protectedEnvelope, catalogJson);
    }

    /// <summary>Restores prior root settings and removes only checksum-validated managed config blocks.</summary>
    public void Restore()
    {
        var paths = GetPaths();
        if (!File.Exists(paths.ConfigPath))
            throw new InvalidOperationException("The Codex config file is missing; there is nothing safe to restore.");
        var (current, configEncoding) = ReadConfig(paths.ConfigPath);
        var subagentInspection = CodexSubagentConfigEditor.Inspect(current);
        if (subagentInspection.Status == CodexSubagentConfigStatus.Invalid)
            throw new InvalidOperationException("The managed Codex subagent settings were changed or are ambiguous; no configuration was restored.");
        var withoutManagedSubagent = subagentInspection.Status == CodexSubagentConfigStatus.Applied
            ? CodexSubagentConfigEditor.Restore(current)
            : current;
        var restored = CodexUserConfigEditor.Restore(withoutManagedSubagent);
        AtomicWriteConfig(paths.ConfigPath, restored, configEncoding, expectedExists: true, expectedText: current);
        // Integration sidecars remain local and DPAPI-protected for explicit re-apply.
        // The original config and its recoverable .bak are never removed.
    }


    /// <summary>Reads the current state of Gateway-managed subagent settings in config.toml.</summary>
    public CodexSubagentIntegrationStatus GetSubagentStatus(string? workspaceRoot = null)
    {
        var paths = GetPaths();
        try
        {
            var config = File.Exists(paths.ConfigPath) ? ReadConfig(paths.ConfigPath).Text : null;
            var inspection = CodexSubagentConfigEditor.Inspect(config);
            var (hasOverride, overrideDescription) = DetectWorkspaceAgentOverride(paths.ProfileDirectory, workspaceRoot);

            return new CodexSubagentIntegrationStatus(
                inspection,
                hasOverride,
                overrideDescription);
        }
        catch
        {
            return new CodexSubagentIntegrationStatus(
                new CodexSubagentConfigInspection(
                    CodexSubagentConfigStatus.Invalid,
                    false, null, null, null, null, null, null, false, null),
                false,
                null);
        }
    }

    /// <summary>Reads root native context values and whether the managed block owns them.</summary>
    public CodexUserConfigNativeContext GetNativeContextStatus()
    {
        var paths = GetPaths();
        var config = File.Exists(paths.ConfigPath) ? ReadConfig(paths.ConfigPath).Text : string.Empty;
        if (CodexUserConfigEditor.Inspect(config) == CodexUserConfigStatus.Invalid)
            throw new InvalidOperationException("Codex root settings are invalid; native context values were not read.");
        return CodexUserConfigEditor.ReadNativeContext(config);
    }

    /// <summary>Applies Gateway-managed subagent default settings to config.toml.</summary>
    public void ApplySubagent(CodexSubagentTarget target)
        => ApplySubagentCore(target, requireGatewayCatalog: true);

    internal void ApplySubagentCore(CodexSubagentTarget target, bool requireGatewayCatalog, bool requireFirstPartyCatalog = false)
    {
        ArgumentNullException.ThrowIfNull(target);
        var paths = GetPaths();
        var configExisted = File.Exists(paths.ConfigPath);
        (string Text, Encoding Encoding)? configSnapshot = configExisted ? ReadConfig(paths.ConfigPath) : null;
        var configEncoding = configSnapshot?.Encoding ?? new UTF8Encoding(false);
        var current = configSnapshot?.Text ?? string.Empty;

        var inspection = CodexSubagentConfigEditor.Inspect(current);
        if (inspection.Status == CodexSubagentConfigStatus.Invalid)
            throw new InvalidOperationException("Codex subagent integration settings were changed or are ambiguous; no changes were applied.");

        if (!target.FollowMainModel)
        {
            if (string.IsNullOrWhiteSpace(target.ModelSlug))
                throw new ArgumentException("A subagent model is required.", nameof(target));
            if (requireGatewayCatalog)
            {
                if (CodexUserConfigEditor.Inspect(current) != CodexUserConfigStatus.Applied || !File.Exists(paths.CatalogPath))
                    throw new InvalidOperationException("Connect Codex and synchronize its Gateway model catalog before selecting a Gateway subagent model.");
                var slug = CodexModelIdAlias.ResolveCatalogSlug(target.ModelSlug, File.ReadAllText(paths.CatalogPath, Encoding.UTF8))
                    ?? throw new InvalidOperationException("The subagent model is absent from the Codex catalog; synchronize the model catalog and try again.");
                target = target with { ModelSlug = slug };
            }
            else if (requireFirstPartyCatalog)
            {
                var catalogPath = paths.CatalogPath;
                if (!File.Exists(catalogPath))
                    throw new InvalidOperationException("Synchronize the Codex model catalog before selecting a first-party subagent model.");
                var slug = CodexModelIdAlias.ResolveCatalogSlug(target.ModelSlug, File.ReadAllText(catalogPath, Encoding.UTF8));
                if (!string.Equals(slug, target.ModelSlug, StringComparison.Ordinal))
                    throw new InvalidOperationException("The selected first-party subagent model is absent from the synchronized Codex catalog; synchronize it and try again.");
            }
        }

        var updated = CodexSubagentConfigEditor.Apply(current, target);
        if (inspection.Status == CodexSubagentConfigStatus.NotApplied && configExisted)
            CreateOriginalBackup(paths.ConfigPath, paths.BackupPath);
        AtomicWriteConfig(paths.ConfigPath, updated, configEncoding, configExisted, current);
    }

    /// <summary>Restores prior subagent settings without touching root Codex settings.</summary>
    public void RestoreSubagent()
    {
        var paths = GetPaths();
        if (!File.Exists(paths.ConfigPath))
        {
            throw new InvalidOperationException("The Codex config file is missing; there is nothing safe to restore.");
        }
        var (current, configEncoding) = ReadConfig(paths.ConfigPath);
        var restored = CodexSubagentConfigEditor.Restore(current);
        AtomicWriteConfig(paths.ConfigPath, restored, configEncoding, expectedExists: true, expectedText: current);
    }

    private static (bool HasOverride, string? Description) DetectWorkspaceAgentOverride(string profileDirectory, string? workspaceRoot)
    {
        if (!string.IsNullOrWhiteSpace(workspaceRoot) && Directory.Exists(workspaceRoot))
        {
            var workspaceAgentsMd = Path.Combine(workspaceRoot, "AGENTS.md");
            if (File.Exists(workspaceAgentsMd))
            {
                try
                {
                    var text = File.ReadAllText(workspaceAgentsMd, Encoding.UTF8);
                    if (Regex.IsMatch(text, @"^\s*model\s*[:=]", RegexOptions.Multiline | RegexOptions.IgnoreCase))
                    {
                        return (true, "工作区 AGENTS.md 中指定了模型");
                    }
                }
                catch { }
            }

            var workspaceCodexConfig = Path.Combine(workspaceRoot, ".codex", "config.toml");
            if (File.Exists(workspaceCodexConfig))
            {
                try
                {
                    var text = File.ReadAllText(workspaceCodexConfig, Encoding.UTF8);
                    if (Regex.IsMatch(text, @"default_subagent_model\s*=", RegexOptions.IgnoreCase))
                    {
                        return (true, "工作区 .codex/config.toml 覆盖了默认子代理模型");
                    }
                }
                catch { }
            }
        }

        var profileAgentsDir = Path.Combine(profileDirectory, "agents");
        if (Directory.Exists(profileAgentsDir))
        {
            try
            {
                var files = Directory.GetFiles(profileAgentsDir, "*.toml");
                foreach (var file in files)
                {
                    var fileContent = File.ReadAllText(file, Encoding.UTF8);
                    if (Regex.IsMatch(fileContent, @"^\s*model\s*=", RegexOptions.Multiline | RegexOptions.IgnoreCase))
                    {
                        return (true, $"自定义代理文件 {Path.GetFileName(file)} 中指定了模型");
                    }
                }
            }
            catch { }
        }

        return (false, null);
    }

    private IntegrationPaths GetPaths()
    {
        var profile = Path.GetFullPath(_profileDirectoryProvider());
        var integrationDirectory = Path.Combine(profile, "llm-gateway-integration");
        var configPath = Path.Combine(profile, "config.toml");
        return new IntegrationPaths(
            profile,
            configPath,
            configPath + ".llm-gateway.bak",
            integrationDirectory,
            Path.Combine(integrationDirectory, "models.json"),
            Path.Combine(integrationDirectory, "api-key.dpapi"),
            Path.Combine(integrationDirectory, "get-api-key.ps1"));
    }

    private static string ResolveProfileDirectory()
    {
        var configuredHome = Environment.GetEnvironmentVariable("CODEX_HOME");
        if (!string.IsNullOrWhiteSpace(configuredHome)) return configuredHome.Trim();
        var userProfile = Environment.GetEnvironmentVariable("USERPROFILE");
        if (string.IsNullOrWhiteSpace(userProfile))
            throw new InvalidOperationException("The Windows user profile path is unavailable.");
        return Path.Combine(userProfile, ".codex");
    }

    private static void ValidateCatalog(string catalogJson)
    {
        if (string.IsNullOrWhiteSpace(catalogJson)) throw new ArgumentException("A Codex model catalog is required.", nameof(catalogJson));
        try
        {
            using var document = JsonDocument.Parse(catalogJson);
            if (!document.RootElement.TryGetProperty("models", out var models) || models.ValueKind != JsonValueKind.Array)
                throw new ArgumentException("The Codex model catalog must contain a models array.", nameof(catalogJson));
            var slugs = new HashSet<string>(StringComparer.Ordinal);
            foreach (var model in models.EnumerateArray())
            {
                if (model.ValueKind != JsonValueKind.Object ||
                    !model.TryGetProperty("slug", out var slugElement) ||
                    slugElement.ValueKind != JsonValueKind.String ||
                    string.IsNullOrWhiteSpace(slugElement.GetString()) ||
                    !slugs.Add(slugElement.GetString()!))
                    throw new ArgumentException("The Codex model catalog contains an invalid or duplicate model slug.", nameof(catalogJson));
            }
        }
        catch (JsonException)
        {
            throw new ArgumentException("The Codex model catalog is not valid JSON.", nameof(catalogJson));
        }
    }

    private static string ApplySubagentSelection(
        string configText,
        CodexSubagentSelection? selection,
        string catalogJson)
    {
        if (selection is null || selection.Kind == CodexSubagentSelectionKind.Preserve)
            return configText;

        var inspection = CodexSubagentConfigEditor.Inspect(configText);
        if (inspection.Status == CodexSubagentConfigStatus.Invalid)
            throw new InvalidOperationException("Codex subagent settings were changed or are ambiguous; no changes were applied.");

        if (selection.Kind == CodexSubagentSelectionKind.Native)
        {
            return inspection.Status == CodexSubagentConfigStatus.Applied
                ? CodexSubagentConfigEditor.Restore(configText)
                : configText;
        }

        if (selection.Kind == CodexSubagentSelectionKind.FollowMain)
            return CodexSubagentConfigEditor.Apply(configText, new CodexSubagentTarget(
                FollowMainAgent: true,
                ModelFollowsMain: true,
                ReasoningFollowsMain: true,
                NativeModelSlug: selection.NativeModelSlug));

        if (selection.ModelSlug is null && selection.FollowMainModel && !selection.FollowMainReasoning)
            return CodexSubagentConfigEditor.Apply(configText, new CodexSubagentTarget(
                FollowMainAgent: false,
                ReasoningEffort: selection.ReasoningEffort,
                ModelFollowsMain: true,
                ReasoningFollowsMain: false,
                NativeModelSlug: selection.NativeModelSlug));

        if (selection.Kind is not (CodexSubagentSelectionKind.Model or CodexSubagentSelectionKind.NativeModel) ||
            string.IsNullOrWhiteSpace(selection.ModelSlug))
            throw new ArgumentException("A Gateway model slug is required for the selected subagent policy.", nameof(selection));

        var slug = ResolveSubagentModelSlug(selection, catalogJson);
        return CodexSubagentConfigEditor.Apply(
            configText,
            new CodexSubagentTarget(
                FollowMainAgent: selection.FollowMainModel && selection.FollowMainReasoning,
                ModelSlug: slug,
                ReasoningEffort: selection.ReasoningEffort,
                ModelFollowsMain: selection.FollowMainModel,
                ReasoningFollowsMain: selection.FollowMainReasoning,
                NativeModelSlug: selection.NativeModelSlug));
    }

    private static string ResolveSubagentModelSlug(CodexSubagentSelection selection, string catalogJson)
    {
        if (selection.Kind == CodexSubagentSelectionKind.NativeModel)
        {
            using var catalog = JsonDocument.Parse(catalogJson);
            var models = catalog.RootElement.TryGetProperty("models", out var rows) && rows.ValueKind == JsonValueKind.Array
                ? rows.EnumerateArray().ToArray()
                : [];
            var exact = models.Count(model => model.ValueKind == JsonValueKind.Object &&
                model.TryGetProperty("slug", out var slug) && slug.ValueKind == JsonValueKind.String &&
                string.Equals(slug.GetString(), selection.ModelSlug, StringComparison.Ordinal));
            if (exact != 1)
                throw new InvalidOperationException("The selected first-party subagent model is missing or ambiguous.");
            return selection.ModelSlug!;
        }

        var slug = CodexModelIdAlias.ResolveCatalogSlug(selection.ModelSlug!, catalogJson);
        if (slug is not null) return slug;
        if (!CodexModelIdAlias.IsStableSlug(selection.ModelSlug!) ||
            !CodexModelIdAlias.TryExtractStableId(selection.ModelSlug!, out var stableId))
            throw new InvalidOperationException("The selected subagent model is absent from the synchronized Codex catalog.");
        using var document = JsonDocument.Parse(catalogJson);
        if (!document.RootElement.TryGetProperty("models", out var catalogRows) || catalogRows.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("The selected subagent model is absent from the synchronized Codex catalog.");
        var stableSlug = CodexModelIdAlias.ToStableSlug(stableId);
        var matches = catalogRows.EnumerateArray()
            .Where(model => model.ValueKind == JsonValueKind.Object &&
                model.TryGetProperty("slug", out var slugNode) && slugNode.ValueKind == JsonValueKind.String &&
                string.Equals(slugNode.GetString(), stableSlug, StringComparison.Ordinal))
            .Select(model => model.GetProperty("slug").GetString())
            .Take(2).ToArray();
        return matches.Length == 1
            ? matches[0]!
            : throw new InvalidOperationException("The selected subagent model is absent from the synchronized Codex catalog.");
    }

    private static void RestoreOptionalFile(string path, string? previousContents)
    {
        if (previousContents is null)
        {
            if (File.Exists(path)) File.Delete(path);
            return;
        }

        AtomicWrite(path, previousContents, new UTF8Encoding(false));
    }

    private static void VerifyWrittenIntegration(
        IntegrationPaths paths,
        string expectedConfig,
        string expectedCatalogJson,
        int expectedPort)
    {
        var actualConfig = ReadConfig(paths.ConfigPath).Text;
        if (!string.Equals(actualConfig, expectedConfig, StringComparison.Ordinal) ||
            CodexUserConfigEditor.Inspect(actualConfig) != CodexUserConfigStatus.Applied)
        {
            throw new IOException("The Codex configuration could not be verified after writing.");
        }

        if (CodexUserConfigEditor.ReadManagedGatewayPort(actualConfig) != expectedPort)
        {
            throw new IOException("The Codex Gateway port could not be verified after writing.");
        }

        var expectedCatalog = FormatCatalog(expectedCatalogJson);
        if (!File.Exists(paths.CatalogPath) ||
            !string.Equals(File.ReadAllText(paths.CatalogPath, Encoding.UTF8), expectedCatalog, StringComparison.Ordinal))
        {
            throw new IOException("The Codex model catalog could not be verified after writing.");
        }
    }

    private static void CheckManagedReferences(
        CodexManagedConfigReferences references,
        string expectedCatalogPath,
        int expectedPort)
    {
        if (!PathsEqual(references.CatalogPath, expectedCatalogPath) ||
            references.GatewayPort != expectedPort)
        {
            throw new IOException("The Codex managed configuration references could not be validated.");
        }
    }

    private static bool PathsEqual(string? left, string right)
    {
        if (string.IsNullOrWhiteSpace(left)) return false;
        try
        {
            return string.Equals(
                Path.GetFullPath(left),
                Path.GetFullPath(right),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static string FormatCatalog(string catalogJson)
    {
        using var document = JsonDocument.Parse(catalogJson);
        return JsonSerializer.Serialize(document.RootElement, new JsonSerializerOptions { WriteIndented = true }) + Environment.NewLine;
    }

    private static void CreateOriginalBackup(string configPath, string backupPath)
    {
        // Keep the first recoverable copy. Re-applying after Restore must not replace it.
        if (File.Exists(backupPath)) return;
        var original = File.ReadAllBytes(configPath);
        var directory = Path.GetDirectoryName(backupPath) ?? throw new InvalidOperationException("A local backup directory is required.");
        var temporaryPath = Path.Combine(directory, "." + Path.GetFileName(backupPath) + "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                stream.Write(original);
                stream.Flush(flushToDisk: true);
            }
            try { File.Move(temporaryPath, backupPath, overwrite: false); }
            catch (IOException) when (File.Exists(backupPath)) { }
        }
        finally
        {
            if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
        }
    }

    private static (string Text, Encoding Encoding) ReadConfig(string path)
    {
        var bytes = File.ReadAllBytes(path);
        if (bytes.AsSpan().StartsWith(new byte[] { 0xFF, 0xFE }) ||
            bytes.AsSpan().StartsWith(new byte[] { 0xFE, 0xFF }) ||
            bytes.AsSpan().StartsWith(new byte[] { 0x00, 0x00, 0xFE, 0xFF }) ||
            bytes.AsSpan().StartsWith(new byte[] { 0xFF, 0xFE, 0x00, 0x00 }))
            throw new InvalidOperationException("The Codex TOML file uses an unsupported text encoding.");

        var hasUtf8Bom = bytes.AsSpan().StartsWith(new byte[] { 0xEF, 0xBB, 0xBF });
        var content = hasUtf8Bom ? bytes.AsSpan(3) : bytes.AsSpan();
        try
        {
            return (new UTF8Encoding(false, true).GetString(content), new UTF8Encoding(hasUtf8Bom));
        }
        catch (DecoderFallbackException exception)
        {
            throw new InvalidOperationException("The Codex TOML file is not valid UTF-8.", exception);
        }
    }

    private static void AtomicWrite(string path, string contents, Encoding encoding)
    {
        var directory = Path.GetDirectoryName(path) ?? throw new InvalidOperationException("A local destination directory is required.");
        Directory.CreateDirectory(directory);
        var temporaryPath = Path.Combine(directory, "." + Path.GetFileName(path) + "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            using (var writer = new StreamWriter(stream, encoding))
            {
                writer.Write(contents);
                writer.Flush();
                stream.Flush(flushToDisk: true);
            }
            MoveWithRetry(temporaryPath, path);
        }
        finally
        {
            if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
        }
    }

    internal static void RollbackWrittenConfig(string path, string? previousText, Encoding encoding, string writtenText)
    {
        if (previousText is not null)
        {
            AtomicWriteConfig(path, previousText, encoding, expectedExists: true, expectedText: writtenText);
            return;
        }

        // Rename first so validation and deletion address the same file even if
        // an editor replaces config.toml concurrently. Never overwrite a new file.
        var rollbackPath = path + ".rollback-" + Guid.NewGuid().ToString("N");
        File.Move(path, rollbackPath);
        try
        {
            if (!string.Equals(ReadConfig(rollbackPath).Text, writtenText, StringComparison.Ordinal))
                throw new InvalidOperationException("Codex config.toml changed after writing; rollback will not remove manual changes.");
            File.Delete(rollbackPath);
        }
        catch
        {
            if (File.Exists(rollbackPath) && !File.Exists(path))
                File.Move(rollbackPath, path);
            // If another config now exists, retain both versions for recovery.
            throw;
        }
    }

    private static void AtomicWriteConfig(
        string path,
        string contents,
        Encoding encoding,
        bool expectedExists,
        string? expectedText,
        string? replacementBackupPath = null)
    {
        var directory = Path.GetDirectoryName(path) ?? throw new InvalidOperationException("A local destination directory is required.");
        Directory.CreateDirectory(directory);
        var temporaryPath = Path.Combine(directory, "." + Path.GetFileName(path) + "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            using (var writer = new StreamWriter(stream, encoding))
            {
                writer.Write(contents);
                writer.Flush();
                stream.Flush(flushToDisk: true);
            }

            // Re-read immediately before replacement so a concurrent manual
            // edit made while the catalog/key was being staged is not lost.
            var existsNow = File.Exists(path);
            if (existsNow != expectedExists)
                throw new InvalidOperationException("Codex config.toml changed while the integration was being prepared; no configuration was replaced.");
            if (existsNow)
            {
                var latest = ReadConfig(path);
                if (!string.Equals(latest.Text, expectedText, StringComparison.Ordinal) ||
                    latest.Encoding.CodePage != encoding.CodePage ||
                    !latest.Encoding.GetPreamble().AsSpan().SequenceEqual(encoding.GetPreamble()))
                    throw new InvalidOperationException("Codex config.toml changed while the integration was being prepared; no configuration was replaced.");
            }

            if (replacementBackupPath is not null)
                File.Replace(temporaryPath, path, replacementBackupPath);
            else
                MoveWithRetry(temporaryPath, path);
        }
        finally
        {
            if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
        }
    }


    private static void MoveWithRetry(string source, string destination)
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            try
            {
                File.Move(source, destination, overwrite: true);
                return;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                if (attempt == 9) throw;
                Thread.Sleep(30 * (attempt + 1));
            }
        }
    }
    private sealed record IntegrationPaths(
        string ProfileDirectory,
        string ConfigPath,
        string BackupPath,
        string IntegrationDirectory,
        string CatalogPath,
        string ProtectedKeyPath,
        string AuthScriptPath);
}

public sealed record CodexIntegrationStatus(
    CodexUserConfigStatus ConfigStatus,
    bool SupportFilesPresent,
    string ProfileDirectory,
    string ConfigPath,
    string CatalogPath,
    string BackupPath,
    CodexApprovalConfigurationDiagnostic ApprovalConfiguration)
{
    public bool CanRepairConfiguration { get; init; }
    public bool IsApplied => ConfigStatus == CodexUserConfigStatus.Applied;
}

public sealed record CodexSubagentIntegrationStatus(
    CodexSubagentConfigInspection Inspection,
    bool HasWorkspaceOverride,
    string? WorkspaceOverrideDescription)
{
    public CodexSubagentConfigStatus ConfigStatus => Inspection.Status;
    public bool IsApplied => ConfigStatus == CodexSubagentConfigStatus.Applied;
    public bool HasAnyOverride => Inspection.HasExternalOverride || HasWorkspaceOverride;
}
