using System.Text.Json;

namespace LLMGateway.App;

internal sealed record SidebarBrowserTab(string Id, string Title, string Url, bool IsPinned = false);

internal sealed record SidebarBrowserTabStoreSnapshot(
    List<SidebarBrowserTab> Tabs,
    string? ActiveTabId);

internal sealed class SidebarBrowserTabStore
{
    public const int MaxTabs = 8;
    private const int MaxTitleLength = 256;
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    private readonly List<SidebarBrowserTab> _tabs = [];
    private readonly IReadOnlyList<SidebarBrowserTab> _tabsView;

    public SidebarBrowserTabStore()
        : this(createInitialTab: true)
    {
    }

    private SidebarBrowserTabStore(bool createInitialTab)
    {
        _tabsView = _tabs.AsReadOnly();
        if (createInitialTab) TryCreateTab(out _);
    }

    public IReadOnlyList<SidebarBrowserTab> Tabs => _tabsView;

    public string? ActiveTabId { get; private set; }

    public SidebarBrowserTab? ActiveTab
        => _tabs.FirstOrDefault(tab => string.Equals(tab.Id, ActiveTabId, StringComparison.Ordinal));

    public bool TryCreateTab(
        out SidebarBrowserTab? tab,
        string? url = null,
        string? title = null,
        bool activate = true)
    {
        tab = null;
        if (_tabs.Count >= MaxTabs) return false;

        var normalizedUrl = NormalizeTabUrl(url, out var valid);
        if (!valid) return false;

        tab = new SidebarBrowserTab(
            Guid.NewGuid().ToString("N"),
            NormalizeTitle(title),
            normalizedUrl);
        _tabs.Add(tab);
        if (activate || ActiveTabId is null) ActiveTabId = tab.Id;
        return true;
    }

    public bool TryActivate(string? tabId)
    {
        if (string.IsNullOrWhiteSpace(tabId) || !_tabs.Any(tab =>
                string.Equals(tab.Id, tabId, StringComparison.Ordinal))) return false;
        ActiveTabId = tabId;
        return true;
    }

    public bool TryClose(string? tabId, out SidebarBrowserTab? closedTab)
    {
        closedTab = null;
        var index = _tabs.FindIndex(tab => string.Equals(tab.Id, tabId, StringComparison.Ordinal));
        if (index < 0) return false;

        closedTab = _tabs[index];
        var wasActive = string.Equals(ActiveTabId, closedTab.Id, StringComparison.Ordinal);
        _tabs.RemoveAt(index);
        if (wasActive)
            ActiveTabId = _tabs.Count == 0 ? null : _tabs[Math.Min(index, _tabs.Count - 1)].Id;
        return true;
    }

    public bool TryUpdateTab(
        string? tabId,
        string? title = null,
        string? url = null,
        bool? isPinned = null)
    {
        var index = _tabs.FindIndex(tab => string.Equals(tab.Id, tabId, StringComparison.Ordinal));
        if (index < 0) return false;

        var current = _tabs[index];
        var normalizedUrl = current.Url;
        if (url is not null)
        {
            normalizedUrl = NormalizeTabUrl(url, out var valid);
            if (!valid) return false;
        }

        _tabs[index] = current with
        {
            Title = title is null ? current.Title : NormalizeTitle(title),
            Url = normalizedUrl,
            IsPinned = isPinned ?? current.IsPinned
        };
        return true;
    }

    public SidebarBrowserTabStoreSnapshot Capture()
        => new(_tabs.ToList(), ActiveTabId);

    public string ToJson()
        => JsonSerializer.Serialize(Capture(), JsonOptions);

    public static SidebarBrowserTabStore Restore(
        IEnumerable<SidebarBrowserTab>? tabs,
        string? activeTabId)
    {
        var store = new SidebarBrowserTabStore(createInitialTab: false);
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tab in tabs ?? [])
        {
            if (store._tabs.Count == MaxTabs) break;
            if (tab is null || string.IsNullOrWhiteSpace(tab.Id) || !seenIds.Add(tab.Id)) continue;

            var normalizedUrl = NormalizeTabUrl(tab.Url, out var valid);
            if (!valid) continue;
            store._tabs.Add(new SidebarBrowserTab(
                tab.Id,
                NormalizeTitle(tab.Title),
                normalizedUrl,
                tab.IsPinned));
        }

        store.ActiveTabId = store._tabs.Any(tab =>
            string.Equals(tab.Id, activeTabId, StringComparison.Ordinal))
            ? activeTabId
            : store._tabs.FirstOrDefault()?.Id;
        return store;
    }

    public static SidebarBrowserTabStore FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new SidebarBrowserTabStore();
        try
        {
            var snapshot = JsonSerializer.Deserialize<SidebarBrowserTabStoreSnapshot>(json, JsonOptions);
            return snapshot is null
                ? new SidebarBrowserTabStore()
                : Restore(snapshot.Tabs, snapshot.ActiveTabId);
        }
        catch (JsonException)
        {
            return new SidebarBrowserTabStore();
        }
    }

    private static string NormalizeTabUrl(string? url, out bool valid)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            valid = true;
            return string.Empty;
        }

        if (SidebarBrowserAddress.TryParseWebAddressInput(url, out var address) && address is not null)
        {
            valid = true;
            return address.AbsoluteUri;
        }

        valid = false;
        return string.Empty;
    }

    private static string NormalizeTitle(string? title)
    {
        var normalized = string.IsNullOrWhiteSpace(title) ? "Quick Start" : title.Trim();
        return normalized.Length <= MaxTitleLength ? normalized : normalized[..MaxTitleLength];
    }
}
