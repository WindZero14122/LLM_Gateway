namespace LLMGateway.Core.ProjectContext;

public static class ProjectDocumentPolicy
{
    private static readonly HashSet<string> SensitiveDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".ssh", ".aws", ".azure", ".kube", "secrets", "credentials", "certs", "certificates"
    };

    private static readonly HashSet<string> SensitiveFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".netrc", ".npmrc", ".pypirc", ".git-credentials", ".htpasswd",
        "credentials", "credentials.json", "token", "token.json", "cookies", "cookies.txt",
        "id_rsa", "id_ed25519", "id_ecdsa", "id_dsa"
    };

    private static readonly string[] SensitiveExtensions =
    [
        ".key", ".pem", ".p12", ".pfx", ".cer", ".crt", ".der", ".p7b", ".p7c",
        ".jks", ".keystore", ".db", ".sqlite", ".sqlite3", ".mdb", ".accdb"
    ];

    public static bool IsSensitiveRepositoryPath(string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
            return false;

        var segments = relativePath.Split(
            ['/', '\\'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (segments.Length == 0)
            return false;

        try
        {
            for (var index = 0; index < segments.Length; index++)
                segments[index] = segments[index].Normalize(System.Text.NormalizationForm.FormC).TrimEnd(' ', '.');
        }
        catch (ArgumentException)
        {
            return true;
        }

        if (segments.Any(SensitiveDirectoryNames.Contains))
            return true;

        var fileName = segments[^1];
        if (fileName.Equals(".env", StringComparison.OrdinalIgnoreCase) ||
            (fileName.StartsWith(".env.", StringComparison.OrdinalIgnoreCase) &&
             !fileName.Equals(".env.example", StringComparison.OrdinalIgnoreCase) &&
             !fileName.Equals(".env.sample", StringComparison.OrdinalIgnoreCase) &&
             !fileName.Equals(".env.template", StringComparison.OrdinalIgnoreCase)) ||
            fileName.EndsWith(".env", StringComparison.OrdinalIgnoreCase) ||
            SensitiveFileNames.Contains(fileName))
        {
            return true;
        }

        return SensitiveExtensions.Any(extension => fileName.EndsWith(extension, StringComparison.OrdinalIgnoreCase));
    }

    public static bool IsAllowedForExposure(ContextDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return !IsSensitiveRepositoryPath(document.RelativePath);
    }
}
