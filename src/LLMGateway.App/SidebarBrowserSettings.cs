using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LLMGateway.App;

internal enum SidebarBrowserStartupMode
{
    QuickStart,
    HomePage,
    RestoreLastSession
}

internal enum SidebarBrowserBookmarkScope
{
    Global,
    Project
}

internal sealed record SidebarBrowserBookmark(
    string Title,
    string Url,
    SidebarBrowserBookmarkScope Scope,
    string? ProjectId = null);

internal sealed record SidebarBrowserHistoryEntry(
    string Title,
    string Url,
    DateTimeOffset VisitedAt);

internal sealed record SidebarBrowserStartupResolution(
    SidebarBrowserStartupMode Mode,
    Uri? TargetUri,
    IReadOnlyList<SidebarBrowserTab> Tabs,
    string? ActiveTabId);

internal sealed class SidebarBrowserSettings
{
    public const int MaxHistoryEntries = 50;
    public const double MinimumZoomFactor = 0.25;
    public const double MaximumZoomFactor = 5.0;

    private static readonly JsonSerializerOptions JsonOptions = CreateJsonOptions();

    public SidebarBrowserStartupMode StartupMode { get; set; } = SidebarBrowserStartupMode.QuickStart;

    public string HomePageUrl { get; set; } = string.Empty;

    public Dictionary<string, string> ProjectHomePages { get; set; } = new(StringComparer.Ordinal);

    public Dictionary<string, SidebarBrowserStartupMode> ProjectStartupModes { get; set; } = new(StringComparer.Ordinal);

    public List<SidebarBrowserTab> RecentTabs { get; set; } = [];

    public string? RecentActiveTabId { get; set; }

    public bool ToolbarPinnedByDefault { get; set; }

    public string SearchUrlTemplate { get; set; } = SidebarBrowserAddress.DefaultSearchUrlTemplate;

    public List<SidebarBrowserBookmark> Bookmarks { get; set; } = [];

    public List<SidebarBrowserHistoryEntry> History { get; set; } = [];

    public double DefaultZoomFactor { get; set; } = 1.0;

    public Dictionary<string, double> DomainZoomFactors { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public bool UseMobileUserAgent { get; set; }

    public string ToJson()
        => JsonSerializer.Serialize(Normalize(this), JsonOptions);

    public static SidebarBrowserSettings FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new SidebarBrowserSettings();

        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return new SidebarBrowserSettings();

            var settings = new SidebarBrowserSettings();
            if (TryGetProperty(document.RootElement, nameof(StartupMode), out var startupMode))
                settings.StartupMode = ReadEnum(startupMode, SidebarBrowserStartupMode.QuickStart);
            if (TryGetProperty(document.RootElement, nameof(HomePageUrl), out var homePageUrl))
                settings.HomePageUrl = ReadString(homePageUrl, settings.HomePageUrl);
            if (TryGetProperty(document.RootElement, nameof(ProjectHomePages), out var projectHomePages))
                settings.ProjectHomePages = ReadValue(projectHomePages, settings.ProjectHomePages);
            if (TryGetProperty(document.RootElement, nameof(ProjectStartupModes), out var projectStartupModes))
                settings.ProjectStartupModes = ReadProjectStartupModes(projectStartupModes);
            if (TryGetProperty(document.RootElement, nameof(RecentTabs), out var recentTabs))
                settings.RecentTabs = ReadValue(recentTabs, settings.RecentTabs);
            if (TryGetProperty(document.RootElement, nameof(RecentActiveTabId), out var activeTabId))
                settings.RecentActiveTabId = ReadNullableString(activeTabId);
            if (TryGetProperty(document.RootElement, nameof(ToolbarPinnedByDefault), out var pinned))
                settings.ToolbarPinnedByDefault = ReadBoolean(pinned, settings.ToolbarPinnedByDefault);
            if (TryGetProperty(document.RootElement, nameof(SearchUrlTemplate), out var searchTemplate))
                settings.SearchUrlTemplate = ReadString(searchTemplate, settings.SearchUrlTemplate);
            if (TryGetProperty(document.RootElement, nameof(Bookmarks), out var bookmarks))
                settings.Bookmarks = ReadValue(bookmarks, settings.Bookmarks);
            if (TryGetProperty(document.RootElement, nameof(History), out var history))
                settings.History = ReadValue(history, settings.History);
            if (TryGetProperty(document.RootElement, nameof(DefaultZoomFactor), out var defaultZoom))
                settings.DefaultZoomFactor = ReadDouble(defaultZoom, settings.DefaultZoomFactor);
            if (TryGetProperty(document.RootElement, nameof(DomainZoomFactors), out var domainZooms))
                settings.DomainZoomFactors = ReadValue(domainZooms, settings.DomainZoomFactors);
            if (TryGetProperty(document.RootElement, nameof(UseMobileUserAgent), out var mobileUserAgent))
                settings.UseMobileUserAgent = ReadBoolean(mobileUserAgent, settings.UseMobileUserAgent);

            return Normalize(settings);
        }
        catch (JsonException)
        {
            return new SidebarBrowserSettings();
        }
    }

    public void RecordHistory(string? url, string? title, DateTimeOffset visitedAt)
    {
        if (!SidebarBrowserAddress.TryParseWebAddressInput(url ?? string.Empty, out var address) || address is null)
            return;

        var updatedHistory = new[]
            {
                new SidebarBrowserHistoryEntry(NormalizeTitle(title, address.Host), address.AbsoluteUri, visitedAt)
            }
            .Concat(History ?? []);
        History = NormalizeHistory(updatedHistory);
    }

    public double GetZoomFactor(string? url)
    {
        if (SidebarBrowserAddress.TryParseWebAddressInput(url ?? string.Empty, out var address) && address is not null &&
            DomainZoomFactors is not null && DomainZoomFactors.TryGetValue(address.IdnHost, out var domainZoom))
            return NormalizeZoom(domainZoom);
        return NormalizeZoom(DefaultZoomFactor);
    }

    public static SidebarBrowserStartupResolution ResolveStartupTarget(
        SidebarBrowserSettings? settings,
        string? currentProjectId)
    {
        var normalized = Normalize(settings);
        var projectId = currentProjectId?.Trim();
        if (!string.IsNullOrWhiteSpace(projectId) &&
            normalized.ProjectStartupModes.TryGetValue(projectId, out var projectMode))
        {
            return projectMode switch
            {
                SidebarBrowserStartupMode.QuickStart => QuickStart(),
                SidebarBrowserStartupMode.HomePage => ResolveHomePage(
                    normalized.ProjectHomePages.GetValueOrDefault(projectId, string.Empty)),
                SidebarBrowserStartupMode.RestoreLastSession => ResolveLastSession(normalized),
                _ => QuickStart()
            };
        }

        if (!string.IsNullOrWhiteSpace(projectId) &&
            normalized.ProjectHomePages.TryGetValue(projectId, out var projectHomePage) &&
            SidebarBrowserAddress.TryParseWebAddressInput(projectHomePage, out var projectUri) && projectUri is not null)
            return HomePage(projectUri);

        return normalized.StartupMode switch
        {
            SidebarBrowserStartupMode.HomePage => ResolveHomePage(normalized.HomePageUrl),
            SidebarBrowserStartupMode.RestoreLastSession => ResolveLastSession(normalized),
            _ => QuickStart()
        };
    }

    private static SidebarBrowserSettings Normalize(SidebarBrowserSettings? source)
    {
        source ??= new SidebarBrowserSettings();
        var normalized = new SidebarBrowserSettings
        {
            StartupMode = Enum.IsDefined(source.StartupMode)
                ? source.StartupMode
                : SidebarBrowserStartupMode.QuickStart,
            HomePageUrl = NormalizeUrl(source.HomePageUrl),
            ToolbarPinnedByDefault = source.ToolbarPinnedByDefault,
            SearchUrlTemplate = SidebarBrowserAddress.IsValidSearchUrlTemplate(source.SearchUrlTemplate)
                ? source.SearchUrlTemplate.Trim()
                : SidebarBrowserAddress.DefaultSearchUrlTemplate,
            DefaultZoomFactor = NormalizeZoom(source.DefaultZoomFactor),
            UseMobileUserAgent = source.UseMobileUserAgent
        };

        foreach (var (projectId, url) in source.ProjectHomePages ?? [])
        {
            var normalizedProjectId = projectId?.Trim();
            var normalizedUrl = NormalizeUrl(url);
            if (!string.IsNullOrWhiteSpace(normalizedProjectId) && normalizedUrl.Length > 0)
                normalized.ProjectHomePages[normalizedProjectId] = normalizedUrl;
        }

        foreach (var (projectId, mode) in source.ProjectStartupModes ?? [])
        {
            var normalizedProjectId = projectId?.Trim();
            if (!string.IsNullOrWhiteSpace(normalizedProjectId) && Enum.IsDefined(mode))
                normalized.ProjectStartupModes[normalizedProjectId] = mode;
        }

        var tabStore = SidebarBrowserTabStore.Restore(source.RecentTabs, source.RecentActiveTabId);
        normalized.RecentTabs = tabStore.Tabs.ToList();
        normalized.RecentActiveTabId = tabStore.ActiveTabId;

        normalized.Bookmarks = NormalizeBookmarks(source.Bookmarks);
        normalized.History = NormalizeHistory(source.History);

        foreach (var (domain, zoom) in source.DomainZoomFactors ?? [])
        {
            if (TryNormalizeDomain(domain, out var normalizedDomain))
                normalized.DomainZoomFactors[normalizedDomain] = NormalizeZoom(zoom);
        }

        return normalized;
    }

    private static SidebarBrowserStartupResolution ResolveHomePage(string url)
    {
        if (SidebarBrowserAddress.TryParseWebAddressInput(url, out var address) && address is not null)
            return HomePage(address);
        return QuickStart();
    }

    private static SidebarBrowserStartupResolution HomePage(Uri address)
        => new(SidebarBrowserStartupMode.HomePage, address, Array.Empty<SidebarBrowserTab>(), null);

    private static SidebarBrowserStartupResolution ResolveLastSession(SidebarBrowserSettings settings)
    {
        var tabs = settings.RecentTabs;
        return tabs.Count > 0
            ? new SidebarBrowserStartupResolution(
                SidebarBrowserStartupMode.RestoreLastSession,
                null,
                tabs.ToArray(),
                settings.RecentActiveTabId)
            : QuickStart();
    }

    private static SidebarBrowserStartupResolution QuickStart()
        => new(SidebarBrowserStartupMode.QuickStart, null, Array.Empty<SidebarBrowserTab>(), null);

    private static List<SidebarBrowserBookmark> NormalizeBookmarks(IEnumerable<SidebarBrowserBookmark>? bookmarks)
    {
        var normalized = new List<SidebarBrowserBookmark>();
        foreach (var bookmark in bookmarks ?? [])
        {
            if (bookmark is null || !Enum.IsDefined(bookmark.Scope) ||
                !SidebarBrowserAddress.TryParseWebAddressInput(bookmark.Url ?? string.Empty, out var address) || address is null)
                continue;

            var projectId = bookmark.Scope == SidebarBrowserBookmarkScope.Project
                ? bookmark.ProjectId?.Trim()
                : null;
            if (bookmark.Scope == SidebarBrowserBookmarkScope.Project && string.IsNullOrWhiteSpace(projectId)) continue;
            normalized.Add(new SidebarBrowserBookmark(
                NormalizeTitle(bookmark.Title, address.Host),
                address.AbsoluteUri,
                bookmark.Scope,
                projectId));
        }
        return normalized;
    }

    private static List<SidebarBrowserHistoryEntry> NormalizeHistory(IEnumerable<SidebarBrowserHistoryEntry>? history)
    {
        var normalized = new List<SidebarBrowserHistoryEntry>();
        var seenUrls = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in (history ?? []).Where(entry => entry is not null).OrderByDescending(entry => entry.VisitedAt))
        {
            if (!SidebarBrowserAddress.TryParseWebAddressInput(entry.Url ?? string.Empty, out var address) || address is null ||
                !seenUrls.Add(address.AbsoluteUri)) continue;

            normalized.Add(new SidebarBrowserHistoryEntry(
                NormalizeTitle(entry.Title, address.Host),
                address.AbsoluteUri,
                entry.VisitedAt));
            if (normalized.Count == MaxHistoryEntries) break;
        }
        return normalized;
    }

    private static string NormalizeUrl(string? url)
        => SidebarBrowserAddress.TryParseWebAddressInput(url ?? string.Empty, out var address) && address is not null
            ? address.AbsoluteUri
            : string.Empty;

    private static string NormalizeTitle(string? title, string fallback)
        => string.IsNullOrWhiteSpace(title) ? fallback : title.Trim();

    private static double NormalizeZoom(double zoom)
        => double.IsFinite(zoom)
            ? Math.Clamp(zoom, MinimumZoomFactor, MaximumZoomFactor)
            : 1.0;

    private static bool TryNormalizeDomain(string? domain, out string normalizedDomain)
    {
        normalizedDomain = string.Empty;
        var value = domain?.Trim();
        if (string.IsNullOrWhiteSpace(value) || value.Contains('/') || value.Contains('\\') ||
            value.Contains('@') || value.Contains('?') || value.Contains('#')) return false;

        var isIpLiteral = IPAddress.TryParse(value.Trim('[', ']'), out _);
        if (!isIpLiteral && value.Contains(':')) return false;
        if (!SidebarBrowserAddress.TryParseWebAddressInput($"https://{value}/", out var address) || address is null ||
            !address.IsDefaultPort) return false;

        normalizedDomain = address.IdnHost.ToLowerInvariant();
        return true;
    }

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            WriteIndented = false
        };
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        return options;
    }

    private static bool TryGetProperty(JsonElement element, string propertyName, out JsonElement value)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (property.Name.Equals(propertyName, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    private static string ReadString(JsonElement element, string fallback)
        => element.ValueKind == JsonValueKind.String ? element.GetString() ?? fallback : fallback;

    private static string? ReadNullableString(JsonElement element)
        => element.ValueKind switch
        {
            JsonValueKind.String => element.GetString(),
            JsonValueKind.Null => null,
            _ => null
        };

    private static bool ReadBoolean(JsonElement element, bool fallback)
        => element.ValueKind is JsonValueKind.True or JsonValueKind.False ? element.GetBoolean() : fallback;

    private static double ReadDouble(JsonElement element, double fallback)
        => element.ValueKind == JsonValueKind.Number && element.TryGetDouble(out var value) ? value : fallback;

    private static T ReadEnum<T>(JsonElement element, T fallback) where T : struct, Enum
    {
        if (element.ValueKind == JsonValueKind.String &&
            Enum.TryParse<T>(element.GetString(), ignoreCase: true, out var stringValue) && Enum.IsDefined(stringValue))
            return stringValue;
        if (element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out var integerValue) &&
            Enum.IsDefined(typeof(T), integerValue)) return (T)Enum.ToObject(typeof(T), integerValue);
        return fallback;
    }

    private static T ReadValue<T>(JsonElement element, T fallback)
    {
        try
        {
            var value = element.Deserialize<T>(JsonOptions);
            return value is null ? fallback : value;
        }
        catch (JsonException)
        {
            return fallback;
        }
    }

    private static Dictionary<string, SidebarBrowserStartupMode> ReadProjectStartupModes(JsonElement element)
    {
        var modes = new Dictionary<string, SidebarBrowserStartupMode>(StringComparer.Ordinal);
        if (element.ValueKind != JsonValueKind.Object) return modes;

        foreach (var project in element.EnumerateObject())
        {
            var projectId = project.Name.Trim();
            var mode = ReadEnum(project.Value, (SidebarBrowserStartupMode)(-1));
            if (projectId.Length > 0 && Enum.IsDefined(mode)) modes[projectId] = mode;
        }
        return modes;
    }
}
