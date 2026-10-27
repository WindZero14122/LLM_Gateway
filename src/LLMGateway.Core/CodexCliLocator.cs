using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace LLMGateway.Core;

/// <summary>
/// Locates the Codex CLI that best matches the user's active desktop session.
/// The desktop app publishes its hashed CLI through <c>CODEX_CLI_PATH</c>; the
/// PATH entry and the standard installation can lag behind that build.
/// </summary>
public static class CodexCliLocator
{
    public static string? Find(
        Func<string, string?> environment,
        Func<string, bool> fileExists,
        Func<string, IReadOnlyList<string>>? enumerateDirectories = null,
        Func<string?>? registeredDesktopCliPath = null)
    {
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(fileExists);

        foreach (var candidate in EnumerateCandidates(environment, enumerateDirectories ?? EnumerateDirectories,
                     registeredDesktopCliPath))
        {
            if (fileExists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    private static IEnumerable<string> EnumerateCandidates(
        Func<string, string?> environment,
        Func<string, IReadOnlyList<string>> enumerateDirectories,
        Func<string?>? registeredDesktopCliPath)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var configured = Clean(environment("CODEX_CLI_PATH"));
        if (configured is not null && seen.Add(configured))
        {
            yield return configured;
        }

        var localAppData = Clean(environment("LOCALAPPDATA"))
            ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            // The desktop app keeps the active CLI in a content-hashed directory
            // under LocalAppData\OpenAI\Codex\bin. This build can be newer than the
            // standalone PATH installation, so prefer it before the legacy path.
            IReadOnlyList<string> directories;
            try
            {
                directories = enumerateDirectories(Path.Combine(localAppData, "OpenAI", "Codex", "bin"));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                directories = Array.Empty<string>();
            }

            foreach (var directory in directories)
            {
                var candidate = Path.Combine(directory, "codex.exe");
                if (seen.Add(candidate))
                {
                    yield return candidate;
                }
            }
        }

        var registeredCli = Clean(registeredDesktopCliPath?.Invoke());
        if (registeredCli is not null && seen.Add(registeredCli))
            yield return registeredCli;

        var path = environment("PATH");
        if (!string.IsNullOrWhiteSpace(path))
        {
            foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                string candidate;
                try
                {
                    candidate = Path.Combine(directory.Trim('"'), "codex.exe");
                }
                catch (ArgumentException)
                {
                    continue;
                }

                if (seen.Add(candidate))
                {
                    yield return candidate;
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            var standardPath = Path.Combine(localAppData, "Programs", "OpenAI", "Codex", "bin", "codex.exe");
            if (seen.Add(standardPath))
            {
                yield return standardPath;
            }
        }
    }

    private static IReadOnlyList<string> EnumerateDirectories(string root)
        => Directory.Exists(root)
            ? Directory.EnumerateDirectories(root)
                .OrderByDescending(static directory => Directory.GetLastWriteTimeUtc(directory))
                .ToArray()
            : Array.Empty<string>();

    private static string? Clean(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim().Trim('"');
        return string.IsNullOrWhiteSpace(trimmed) ? null : trimmed;
    }
}
