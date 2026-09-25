namespace LLMGateway.App;

/// <summary>Whether the active sidebar page is a first-level destination or a nested view.</summary>
public enum SidebarPageLevel
{
    Primary = 0,
    Secondary = 1
}

/// <summary>
/// Navigation contract for sidebar pages. Nested views return through this
/// contract so the shared header button does not need page-specific logic.
/// </summary>
public interface ISidebarPageNavigation
{
    SidebarPageLevel PageLevel { get; }

    event Action<SidebarPageLevel>? PageLevelChanged;

    Task NavigateToPrimaryPageAsync();
}

/// <summary>
/// Common project-scope contract for sidebar pages that store project-bound
/// data. Use the shared scope IDs ("local" or "project:&lt;id&gt;") so future
/// tabs can follow the same workspace isolation rules.
/// </summary>
public interface IProjectScopeAwarePage
{
    string CurrentProjectScopeId { get; }

    Task<bool> SwitchProjectScopeAsync(string projectScopeId);
}
