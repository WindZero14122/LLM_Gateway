# Provider scrollbar geometry smoke

The PR gate requires two independent WinUI runs:

1. `Smoke-PublishedApp.ps1 -CheckProviderScrollbarEdge` starts the ordinary published app on the disposable Windows runner with a new migrated profile, confirms the exact provider fixture, navigates via UI Automation, checks the native list against the main client edge, and uses the list's real scroll pattern to reach its end.
2. `Smoke-ProviderScrollbarGeometry.ps1` runs a purpose-built WinUI flavor with the same compiled `MainPage.xaml`, application resource dictionaries, and event handlers as the ordinary application. It reads the native scrollbar and thumb directly from the XAML visual tree, because scrollbar automation peers may not be present for WinUI's transient scrollbar. It verifies wide and narrow measurements, an expanded and compact sidebar, original content inset, no bottom strip, and motion to the last card without loading any existing settings, enabling a listener, or changing templates/scroll policies.

The same isolated window also checks the native Settings language selector at 720 DIP: keyboard focus, live updates for all three options, and the written SQLite preference. Pass `-CheckInterfaceLanguageOnly` to `eng/Smoke-ProviderScrollbarGeometry.ps1` to run this path on its own. The geometry executable is compiled only when `ProviderScrollbarGeometrySmoke=true`; the normal delivery has no test entry point. Its report contains DIPs and codes, not profile paths or data. Build flags and invocation are in the provider scrollbar Windows workflow.
