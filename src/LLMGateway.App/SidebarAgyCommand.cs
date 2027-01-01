namespace LLMGateway.App;

internal static class SidebarAgyCommand
{
    internal static bool TryGetArguments(string command, out string arguments)
    {
        arguments = string.Empty;
        var trimmed = command.AsSpan().Trim();
        var separator = trimmed.IndexOfAny(' ', '\t');
        var name = separator < 0 ? trimmed : trimmed[..separator];
        if (!name.Equals("agy", StringComparison.OrdinalIgnoreCase) &&
            !name.Equals("agy.exe", StringComparison.OrdinalIgnoreCase))
            return false;

        if (separator < 0) return true;

        // Expressions and shell operators still belong to PowerShell.
        var tail = trimmed[separator..].TrimStart();
        var inQuotes = false;
        for (var i = 0; i < tail.Length; i++)
        {
            var c = tail[i];
            if (c == '"')
            {
                if (i > 0 && tail[i - 1] is '\\' or '"') return false;
                inQuotes = !inQuotes;
            }
            else if (c is not (' ' or '\t') && (char.IsControl(c) || "'`$#&|;<>@(){}[],".Contains(c)))
                return false;
        }

        if (inQuotes) return false;
        arguments = tail.ToString();
        return true;
    }

    internal static string? ResolveExecutable()
    {
        foreach (var entry in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator))
        {
            var folder = Environment.ExpandEnvironmentVariables(entry.Trim().Trim('"'));
            if (!Path.IsPathFullyQualified(folder)) continue;
            var executable = Path.Combine(folder, "agy.exe");
            if (File.Exists(executable)) return executable;
        }

        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(local)) return null;
        foreach (var relative in new[] { @"agy\bin\agy.exe", @"Programs\agy\bin\agy.exe", @"Google\antigravity\bin\agy.exe" })
        {
            var installed = Path.Combine(local, relative);
            if (File.Exists(installed)) return installed;
        }

        return null;
    }
}
