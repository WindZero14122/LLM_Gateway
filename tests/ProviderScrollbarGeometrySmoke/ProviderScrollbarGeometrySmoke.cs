using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using LLMGateway.App.Controls;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using Microsoft.UI.Windowing;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.Graphics;

namespace LLMGateway.App;

// Included only by the ProviderScrollbarGeometrySmoke MSBuild flavor. This App
// keeps the production resource dictionaries but never calls App.OnLaunched.
internal sealed class ProviderScrollbarGeometrySmoke : App
{
    private const string FixturePrefix = "scrollbar-fixture-";
    private readonly List<string> _measurements = [];
    private Window? _fixtureWindow;
    private string _stage = "startup";

    [STAThread]
    private static void Main()
    {
        var root = Environment.GetEnvironmentVariable("LLMGATEWAY_GEOMETRY_SMOKE_ROOT");
        if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root) ||
            !Directory.Exists(root) || !Path.GetFileName(root).StartsWith("provider-scrollbar-geometry-run-", StringComparison.Ordinal) ||
            Directory.EnumerateFileSystemEntries(root).Any())
        {
            Environment.ExitCode = 2;
            return;
        }

        // Require a newly created scratch root supplied by the test launcher even
        // if this executable is started directly. Do not run the production entry.
        var dataRoot = Path.Combine(root, "data");
        Directory.CreateDirectory(dataRoot);
        Environment.SetEnvironmentVariable(LocalAppDataDirectoryProvider.DataDirectoryEnvironmentVariable, dataRoot);
        foreach (var scope in new[] { "USERPROFILE", "HOME", "LOCALAPPDATA", "APPDATA", "CODEX_HOME", "TEMP", "TMP" })
        {
            var path = Path.Combine(root, scope);
            Directory.CreateDirectory(path);
            Environment.SetEnvironmentVariable(scope, path);
        }

        var result = Path.Combine(root, "result.json");
        try
        {
            WinRT.ComWrappersSupport.InitializeComWrappers();
            Application.Start(initialization =>
            {
                SynchronizationContext.SetSynchronizationContext(
                    new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
                _ = new ProviderScrollbarGeometrySmoke(result, dataRoot);
            });
        }
        catch (Exception error)
        {
            File.WriteAllText(result, JsonSerializer.Serialize(new
            {
                passed = false,
                stage = "before fixture window",
                error = error.GetType().Name,
                detail = SafeExceptionDetail(error)
            }));
            Environment.ExitCode = 1;
        }
    }

    private readonly string _result;
    private readonly string _dataRoot;

    private ProviderScrollbarGeometrySmoke(string result, string dataRoot)
    {
        _result = result;
        _dataRoot = dataRoot;
        UnhandledException += (_, args) =>
        {
            args.Handled = true;
            Finish(args.Exception);
        };
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var token = timeout.Token;
            _stage = "seeding isolated provider fixture";
            var directories = new LocalAppDataDirectoryProvider("ProviderScrollbarGeometry", _dataRoot);
            var repository = new SqliteGatewayConfigurationRepository(directories);
            await repository.InitializeAsync(token);
            // Do not use desktop registry, credentials, update, WebDAV or gateway startup paths.
            await repository.SetAppSettingAsync("AutoStart", "false", token);
            await repository.SetAppSettingAsync("Sync.WebDav.AutoSyncEnabled", "false", token);
            await repository.SetAppSettingAsync(ElementMarkerSettings.SettingKey, "false", token);
            var syntheticKey = new WindowsDpapiSecretProtector().Protect("provider-geometry-fixture-key");
            for (var row = 1; row <= 40; row++)
            {
                await repository.UpsertProviderAsync(new StoredProvider(
                    FixtureId(row), $"Scrollbar fixture {row:00}", "http://127.0.0.1:1/v1", syntheticKey, false, row), token);
            }

            _stage = "initializing isolated Settings preferences";
            await InitializeGeometryFixtureSettingsAsync(directories, repository, token);
            Require(MainWindowBackgroundPreferences.IsLoaded && ElementMarkerPreferences.IsLoaded &&
                !ElementMarkerPreferences.IsEnabled,
                "The fixture's scratch appearance and disabled marker preferences did not initialize.");

            // Same compiled MainPage.xaml, NavigationView, ListView, template and
            // resize handler as release, unaltered. The plain test window does not
            // own any main-window tray/background behavior; the published smoke
            // independently checks the true app window and its UIA scrolling.
            _stage = "opening production MainPage in an isolated native window";
            var page = new MainPage(directories, startGatewayOnLoad: false);
            var window = new Window { Content = page, Title = "Provider scrollbar geometry (isolated)" };
            _fixtureWindow = window;
            window.Activate();
            await WaitFor(() => page.IsLoaded, "MainPage did not load.", token);
            var nav = Named<NavigationView>(page, "RootNavView");
            nav.IsPaneOpen = true;
            if (Environment.GetEnvironmentVariable("LLMGATEWAY_GEOMETRY_LANGUAGE_ONLY") == "1")
            {
                await CheckInterfaceLanguageAsync(window, page, nav, repository, token);
                Finish(null);
                return;
            }
            nav.SelectedItem = nav.MenuItems
                .OfType<NavigationViewItem>().Single(item => AutomationProperties.GetAutomationId(item) == "NavItemProviders");

            await WaitFor(() => Find<ListView>(page, "ProviderList") is { Items.Count: >= 40 },
                "The real provider page did not load the fixture batch.", token);
            var list = Named<ListView>(page, "ProviderList");
            Require(list.Items.OfType<ProviderCard>().Count(card =>
                card.Source.Id.StartsWith(FixturePrefix, StringComparison.Ordinal) && !card.Source.Enabled) == 40,
                "The production page is not showing all 40 disabled fixture rows.");

            // Ask for client sizes that fit the runner's actual work area.
            // Still exercise both sides of the product's 900-DIP breakpoint:
            // a desktop too small to prove the wide case fails explicitly.
            var scale = page.XamlRoot.RasterizationScale;
            var workArea = DisplayArea.GetFromWindowId(window.AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea;
            var wide = Math.Min(1060, (int)Math.Floor(workArea.Width / scale) - 24);
            var height = Math.Min(640, (int)Math.Floor(workArea.Height / scale) - 48);
            _measurements.Add(FormattableString.Invariant(
                $"Display rasterization={scale:F2}; work area={workArea.Width}x{workArea.Height} px; wide client={wide}x{height} DIP"));
            Require(wide >= 920 && height >= 500, "The actual work area cannot host the required wide provider layout.");
            var narrowHeight = Math.Min(580, height);

            await CheckGeometryAsync("wide expanded", window, page, nav, list, wide, height, true, 28, 28, ElementTheme.Dark, token);
            await CheckHeadingAndKeyRowAsync("wide expanded", page, nav, 28, 28, ElementTheme.Dark, token);
            await CheckSidebarTabChoicesAsync(window, page, nav, token);
            await CheckGeometryAsync("narrow expanded", window, page, nav, list, 720, narrowHeight, true, 16, 20, ElementTheme.Light, token);
            await CheckHeadingAndKeyRowAsync("narrow expanded", page, nav, 16, 20, ElementTheme.Light, token);
            await CheckGeometryAsync("narrow collapsed", window, page, nav, list, 720, narrowHeight, false, 16, 20, ElementTheme.Dark, token);
            await CheckGeometryAsync("restored wide expanded", window, page, nav, list, wide, height, true, 28, 28, ElementTheme.Light, token);
            await CheckInterfaceLanguageAsync(window, page, nav, repository, token);
            await CheckSidebarTaskCardReadabilityAsync(window, token);
            Finish(null);
        }
        catch (Exception error)
        {
            Finish(error);
        }
    }

    private async Task CheckInterfaceLanguageAsync(
        Window window, MainPage page, NavigationView nav, SqliteGatewayConfigurationRepository repository,
        CancellationToken token)
    {
        _stage = "interface language in native Settings";
        NavigationViewItem NavItem(string id) => nav.MenuItems.OfType<NavigationViewItem>()
            .Single(item => AutomationProperties.GetAutomationId(item) == id);
        var settings = NavItem("NavItemSettings");
        var home = NavItem("NavItemHome");
        var scale = page.XamlRoot.RasterizationScale;
        window.AppWindow.ResizeClient(new SizeInt32((int)Math.Round(720 * scale), (int)Math.Round(560 * scale)));
        nav.SelectedItem = settings;
        await WaitFor(() => Find<SelectorBar>(page, "SettingsTabs") is { IsLoaded: true },
            "The native Settings categories did not load.", token);
        var tabs = Named<SelectorBar>(page, "SettingsTabs");
        tabs.SelectedItem = tabs.Items.Single(item => item.Tag is "appearance");
        await WaitFor(() => Near(page.ActualWidth, 720, 2) &&
            Find<ComboBox>(page, "InterfaceLanguageSelector") is { IsEnabled: true, ActualWidth: > 0 },
            "The language selector was not available in narrow Settings.", token);
        var selector = Named<ComboBox>(page, "InterfaceLanguageSelector");
        var languageCard = Named<Border>(page, "InterfaceLanguageCard");
        var languageTitle = Named<TextBlock>(page, "InterfaceLanguageTitle");
        Require(AutomationProperties.GetLabeledBy(selector) == languageTitle,
            "The menu is not associated with its visible title.");
        Require(selector.SelectedItem is ComboBoxItem { Tag: "zh-CN" }, "The language selector did not default to Chinese.");
        Require(selector.Focus(FocusState.Keyboard), "The language selector could not receive keyboard focus.");

        foreach (var (id, title, homeLabel, emptyLabel, languageLabel) in new[]
        {
            ("classical-chinese", "设定", "首卷", "近来无请", "界面用语"),
            ("gpt-defensive-dragon", "设置（分范围）", "首页（仅概览）", "暂无最近请求，不等于没有历史记录。", "界面语言（不改模型回复）"),
            ("zh-CN", "设置", "首页", "暂无最近请求", "界面语言")
        })
        {
            selector.IsDropDownOpen = true;
            await WaitFor(() => selector.IsDropDownOpen, "The native language drop-down did not open.", token);
            selector.SelectedItem = selector.Items.OfType<ComboBoxItem>().Single(item => item.Tag is string key && key == id);
            selector.IsDropDownOpen = false;
            await WaitFor(() => selector.IsEnabled && Equals(settings.Content, title) && Equals(home.Content, homeLabel) &&
                languageTitle.Text == languageLabel &&
                Named<TextBlock>(page, "SettingsPageTitle").Text == title &&
                Named<TextBlock>(page, "RecentRequestsEmptyHint").Text == emptyLabel,
                $"The visible language did not change to {id}.", token);
            Require(await repository.GetAppSettingAsync(InterfaceLanguage.SettingKey, token) == id,
                "The visible language did not match the saved preference.");
            var bounds = Bounds(selector, languageCard);
            var titleBounds = Bounds(languageTitle, languageCard);
            Require(selector.ActualWidth >= selector.DesiredSize.Width - 2 &&
                titleBounds.Width > 0 && Near(titleBounds.Left, languageCard.Padding.Left, 1) &&
                Near(bounds.Right, languageCard.ActualWidth - languageCard.Padding.Right, 1) &&
                titleBounds.Right <= bounds.Left &&
                Near(titleBounds.Top + titleBounds.Height / 2, bounds.Top + bounds.Height / 2, 1),
                "The language title and menu did not fit on one row at opposite card edges.");
        }

        nav.SelectedItem = home;
        await WaitFor(() => Named<Grid>(page, "HomeSection").Visibility == Visibility.Visible,
            "The home view did not return after switching language.", token);
        _measurements.Add("Interface language: three options, live navigation/Settings/Home text, SQLite persistence and keyboard focus at 720 DIP.");
    }

    private async Task CheckGeometryAsync(
        string mode, Window window, MainPage page, NavigationView nav, ListView list,
        int width, int height, bool expanded, double expectedInset, double expectedTop, ElementTheme theme, CancellationToken token)
    {
        _stage = mode + ": client size and active provider viewport";
        var scale = page.XamlRoot.RasterizationScale;
        var client = new SizeInt32((int)Math.Round(width * scale), (int)Math.Round(height * scale));
        window.AppWindow.ResizeClient(client);
        nav.IsPaneOpen = expanded;
        page.RequestedTheme = theme;
        try
        {
            await WaitFor(() =>
                Math.Abs(page.ActualWidth - width) <= 2 && Math.Abs(page.ActualHeight - height) <= 2 &&
                page.ActualTheme == theme && nav.IsPaneOpen == expanded &&
                Find<ScrollViewer>(list, "ScrollViewer") is { IsLoaded: true, ScrollableHeight: > 200 },
                "The requested client size, theme and active scrollable provider viewport did not settle.", token);
        }
        catch (FixtureFailure)
        {
            _measurements.Add(FormattableString.Invariant(
                $"Client wait: requested {width}x{height} DIP; actual {page.ActualWidth:F1}x{page.ActualHeight:F1} DIP; theme {page.ActualTheme}; pane open={nav.IsPaneOpen}; scroll extent={Find<ScrollViewer>(list, "ScrollViewer")?.ScrollableHeight:F1}"));
            throw;
        }

        _stage = mode + ": native mouse indicator template";
        var scroll = Named<ScrollViewer>(list, "ScrollViewer");
        // A hosted desktop may leave the native indicator hidden indefinitely,
        // giving its real template Thumb no arranged size. Request WinUI's
        // built-in mouse indicator state in this test flavor only. This does not
        // change the ScrollViewer policy, scrollbar template, or any alignment.
        // No desktop cursor movement or global accessibility setting is needed.
        await WaitFor(() =>
        {
            var templateBar = Find<ScrollBar>(scroll, "VerticalScrollBar");
            if (templateBar is not { IsLoaded: true }) return false;
            if (!VisualStateManager.GoToState(scroll, "MouseIndicator", useTransitions: false))
                throw new FixtureFailure("The stock ScrollViewer does not expose its MouseIndicator visual state.");
            return templateBar is { Visibility: Visibility.Visible, ActualWidth: > 0, ActualHeight: > 100 } &&
                Find<Thumb>(templateBar, "VerticalThumb") is { IsLoaded: true, ActualWidth: > 0, ActualHeight: > 0 } indicator &&
                Find<FrameworkElement>(indicator, "ThumbVisual") is { IsLoaded: true, ActualWidth: > 0, ActualHeight: > 0 };
        }, "The actual WinUI mouse indicator track and thumb could not be measured.", token);

        var split = Named<SplitView>(nav, "RootSplitView");
        var nativeLayout = (Grid)VisualTreeHelper.GetChild(split, 0);
        var pane = Named<FrameworkElement>(split, "PaneRoot");
        var host = Named<FrameworkElement>(nav, "RootContentHost");
        var scrollbar = Named<ScrollBar>(scroll, "VerticalScrollBar");
        var thumb = Named<Thumb>(scrollbar, "VerticalThumb");
        var thumbVisual = Named<FrameworkElement>(thumb, "ThumbVisual");
        var headerButton = Named<Button>(list, "AddProviderButton");
        var header = (FrameworkElement)list.Header;
        var first = list.Items.OfType<ProviderCard>().Single(card => card.Source.Id == FixtureId(1));
        var last = (ProviderCard)list.Items.Last();
        _stage = mode + ": provider scroll origin after navigation";
        // MainPage queues ScrollIntoView(first, Leading) on page entry. It can
        // outlast the initial scrollable-viewport predicate, especially while
        // resizing the pane. Let the native transition settle before targeting
        // offset zero (above the first row, where the list header belongs).
        await Task.Delay(300, token);
        await RestoreProviderTopAsync(mode, list, scroll, first, token);

        _stage = mode + ": native top geometry";
        Require(VisualStateManager.GoToState(scroll, "MouseIndicator", useTransitions: false),
            "The native mouse indicator was lost before geometry sampling.");
        scroll.UpdateLayout();
        var pageBounds = Bounds(page, page);
        var paneBounds = ClippedBounds(pane, page);
        var occupiedWidth = nativeLayout.ColumnDefinitions[0].ActualWidth;
        var viewport = Bounds(scroll, page);
        var listBounds = Bounds(list, page);
        var content = Bounds(host, page);
        var bar = Bounds(scrollbar, page);
        var thumbAtTop = Bounds(thumb, page);
        var glyphAtTop = Bounds(thumbVisual, page);
        var heading = Bounds(header, page);
        var title = Named<TextBlock>(header, "ProvidersPageTitle");
        var titleBounds = Bounds(title, page);
        var firstRow = list.ContainerFromItem(first) as ListViewItem
            ?? throw new FixtureFailure("The native first row was lost before measuring at the scroll origin.");
        var firstRowBounds = Bounds(firstRow, page);
        var firstCard = Bounds(GetCard(list, first) ??
            throw new FixtureFailure("The native first card was lost before measuring at the scroll origin."), page);
        Require(scroll.VerticalOffset <= 1 && Near(heading.Top, viewport.Top) &&
            firstCard.Top >= viewport.Top - 1 && firstCard.Bottom <= viewport.Bottom + 1,
            "The header and first card must actually be visible together at the native scroll origin.");
        var fixtureButton = Bounds(headerButton, page);
        _measurements.Add(FormattableString.Invariant(
            $"{mode} {theme}: page={Shape(pageBounds)} pane={Shape(paneBounds)} occupied={occupiedWidth:F1} content={Shape(content)} list={Shape(listBounds)} viewport={Shape(viewport)} bar={Shape(bar)} thumb={Shape(thumbAtTop)} glyph={Shape(glyphAtTop)} header={Shape(heading)} add={Shape(fixtureButton)} row={Shape(firstRowBounds)} first={Shape(firstCard)}"));

        Require(scrollbar.Orientation == Orientation.Vertical && scrollbar.Maximum > scrollbar.Minimum,
            "The measured object is not an active native vertical scrollbar.");
        Require(Near(occupiedWidth, expanded ? split.OpenPaneLength : split.CompactPaneLength) &&
            Near(paneBounds.Width, occupiedWidth),
            "The actual sidebar pane did not settle at its real expanded or compact width.");
        Require(Near(paneBounds.Right, content.Left, 3) &&
            Near(pageBounds.Right, content.Right) && Near(content.Right, listBounds.Right) &&
            Near(listBounds.Right, viewport.Right) && Near(viewport.Right, bar.Right, 3) &&
            Near(content.Left, viewport.Left) && viewport.Left > pageBounds.Left + 35,
            "The viewport must start at the native pane boundary, and the scrollbar track must end at the XAML window edge.");
        Require(bar.Width > 0 && bar.Height > bar.Width * 5 && thumbAtTop.Width > 0 &&
            thumbAtTop.Left >= bar.Left - 1 && Near(thumbAtTop.Right, viewport.Right, 6) &&
            thumbAtTop.Top >= bar.Top - 1 && thumbAtTop.Bottom <= bar.Bottom + 1 &&
            thumbVisual.IsLoaded && glyphAtTop.Width > 0 && glyphAtTop.Left >= bar.Left - 1 &&
            Near(glyphAtTop.Right, viewport.Right, 6),
            "The actual draggable thumb must be inside its native track at the right edge.");
        Require(Near(viewport.Top - content.Top, expectedTop) && Near(viewport.Bottom, content.Bottom) &&
            Near(viewport.Bottom, pageBounds.Bottom),
            "The intended top inset must not introduce a bottom strip.");
        var expectedTrailingInset = expectedInset == 28 ? 36 : 16;
        Require(Near(heading.Left - viewport.Left, expectedInset) &&
            Near(viewport.Right - heading.Right, expectedTrailingInset) &&
            Near(firstRowBounds.Left, heading.Left) && Near(heading.Right - firstRowBounds.Right, 12) &&
            Near(titleBounds.Left, heading.Left) && Near(titleBounds.Top, heading.Top) &&
            Near(title.FontSize, 28, 0.01) && Near(fixtureButton.Right, heading.Right),
            "The heading and actual card must share the leading rail while preserving the header action, exterior gap and scrollbar.");
        Require(firstRow.Padding.Equals(new Thickness(0)) && Near(firstCard.Left, firstRowBounds.Left) &&
            Near(firstCard.Right, firstRowBounds.Right) && Near(firstCard.Top, firstRowBounds.Top) &&
            Near(firstCard.Bottom, firstRowBounds.Bottom) && Near(firstRow.Margin.Bottom, 8),
            "The selectable row and its visible card surface must share all four edges; card spacing belongs outside the item.");

        _stage = mode + ": native scrolling";
        Require(scroll.ChangeView(null, Math.Min(300, scroll.ScrollableHeight / 2), null, disableAnimation: true),
            "The real ScrollViewer refused to move from the top.");
        await WaitFor(() => scroll.VerticalOffset > 100,
            "The native ScrollViewer did not move from its initial view.", token);

        _stage = mode + ": native scroll to bottom";
        // The virtualizing panel adjusts its total extent when new containers
        // are measured. First realize the tail using the real ListView, then
        // request the current end and confirm it has settled at the final offset.
        list.ScrollIntoView(last);
        await WaitFor(() => GetCard(list, last) is { IsLoaded: true, ActualHeight: > 0 },
            "The real ListView did not realize its final row.", token);
        // WinUI can stop relaying vertical indicator position while its mouse
        // thumb is hidden. Check its real horizontal geometry above; physical
        // travel to the end is proven by the active viewport and final card.
        await WaitFor(() =>
        {
            if (!Near(scroll.VerticalOffset, scroll.ScrollableHeight))
            {
                scroll.ChangeView(null, scroll.ScrollableHeight, null, disableAnimation: true);
                return false;
            }
            return scroll.VerticalOffset > 200 && GetCard(list, last) is { IsLoaded: true, ActualHeight: > 0 };
        }, "The actual viewport and last card did not reach the true end of scrolling.", token);
        var lastCard = Bounds(GetCard(list, last)!, page);
        _measurements.Add(FormattableString.Invariant(
            $"{mode} bottom: offset={scroll.VerticalOffset:F1}/{scroll.ScrollableHeight:F1} last={Shape(lastCard)}"));
        Require(lastCard.Top >= viewport.Top - 1 && lastCard.Bottom <= viewport.Bottom + 1 &&
            viewport.Bottom - lastCard.Bottom <= 14 &&
            Near(lastCard.Left, firstCard.Left) && Near(lastCard.Right, firstCard.Right),
            "The final real card must be visible at the bottom with only its normal row spacing.");
    }

    private async Task RestoreProviderTopAsync(
        string mode, ListView list, ScrollViewer scroll, ProviderCard first, CancellationToken token)
    {
        var cardVisible = false;
        bool FirstCardVisible()
        {
            if (GetCard(list, first) is not { IsLoaded: true, ActualWidth: > 0, ActualHeight: > 0 } card)
                return cardVisible = false;
            var bounds = Bounds(card, scroll);
            return cardVisible = bounds.Bottom > 0 && bounds.Top < scroll.ActualHeight;
        }

        var start = scroll.VerticalOffset;
        var neededRealization = !FirstCardVisible();
        var zeroRequests = 0;
        var acceptedZeroRequests = 0;
        try
        {
            // Shorten the virtualized distance using the actual ListView, just
            // as the bottom check does, rather than infer native realization
            // from a still-scrollable retained viewport.
            if (neededRealization)
            {
                list.ScrollIntoView(first, ScrollIntoViewAlignment.Leading);
                await WaitFor(FirstCardVisible,
                    "The native ListView did not realize its first row after returning from the prior view.", token);
            }

            // ScrollIntoView(Leading) is not the origin: it can put the header
            // above the viewport. Explicitly confirm offset zero on two layout
            // samples to catch a delayed native anchor or navigation reset.
            var stableSamples = 0;
            await WaitFor(() =>
            {
                if (scroll.VerticalOffset > 1)
                {
                    stableSamples = 0;
                    zeroRequests++;
                    if (scroll.ChangeView(null, 0, null, disableAnimation: true))
                        acceptedZeroRequests++;
                    return false;
                }
                if (!FirstCardVisible())
                {
                    stableSamples = 0;
                    return false;
                }
                return ++stableSamples >= 2;
            }, "The native viewport did not settle at offset zero with the first provider card visible.", token);
        }
        finally
        {
            // Diagnostic values are from this isolated synthetic ListView only.
            _measurements.Add(FormattableString.Invariant(
                $"{mode} top: offset={start:F1}->{scroll.VerticalOffset:F1}/{scroll.ScrollableHeight:F1} needed realization={neededRealization} visible={cardVisible} zero requests={acceptedZeroRequests}/{zeroRequests}"));
        }
    }

    private async Task CheckHeadingAndKeyRowAsync(
        string mode, MainPage page, NavigationView nav, double expectedInset, double expectedTop,
        ElementTheme theme, CancellationToken token)
    {
        var host = Named<FrameworkElement>(nav, "RootContentHost");
        void SelectPage(string id) => nav.SelectedItem = nav.MenuItems.OfType<NavigationViewItem>()
            .Single(item => AutomationProperties.GetAutomationId(item) == id);
        async Task<TextBlock> HeaderAsync(string navId, string name)
        {
            SelectPage(navId);
            await WaitFor(() => Find<TextBlock>(page, name) is { IsLoaded: true, ActualWidth: > 0 } title &&
                Near(Bounds(title, page).Top - Bounds(host, page).Top, expectedTop),
                "The requested title did not settle at the intended top inset.", token);
            return Named<TextBlock>(page, name);
        }

        _stage = mode + ": Home and Key heading/card geometry";
        var home = await HeaderAsync("NavItemHome", "HomeHeaderTitle");
        var homeBounds = Bounds(home, page);
        var metric = Descendants(page).OfType<Border>()
            .Single(element => AutomationProperties.GetAutomationId(element) == "HomeTodayTotalCard");
        var metricBounds = Bounds(metric, page);
        Require(Near(homeBounds.Left - Bounds(host, page).Left, expectedInset) &&
            Near(homeBounds.Left, metricBounds.Left) && Near(home.FontSize, 28, 0.01) &&
            home.Foreground is SolidColorBrush,
            "Home's title and first metric card did not align to the reference rail.");
        var homeFontSize = home.FontSize;
        var homeFontWeight = home.FontWeight.Weight;
        var homeLineHeight = home.LineHeight;
        var homeForeground = ((SolidColorBrush)home.Foreground).Color;

        var key = await HeaderAsync("NavItemKeys", "KeysPageTitle");
        var keyBounds = Bounds(key, page);
        Require(Near(keyBounds.Left, homeBounds.Left) && Near(keyBounds.Top, homeBounds.Top) &&
            Near(key.FontSize, homeFontSize, 0.01) && key.FontWeight.Weight == homeFontWeight &&
            key.LineHeight.Equals(homeLineHeight) && key.Foreground is SolidColorBrush keyBrush &&
            keyBrush.Color.Equals(homeForeground),
            "Key and Home must share position, typography and the active theme foreground.");

        var tabs = Named<SelectorBar>(page, "KeyTabs");
        var create = Named<Button>(page, "GenerateLocalApiKeyButton");
        await WaitFor(() => tabs.SelectedItem?.Tag is "manage" && create.Visibility == Visibility.Visible &&
            tabs.ActualWidth > 0 && create.ActualWidth > 0, "Key management did not settle by default.", token);
        var row = Named<Grid>(page, "KeyTabsRow");
        var tabBounds = Bounds(tabs, page);
        var createBounds = Bounds(create, page);
        Require(tabBounds.Right <= createBounds.Left + 1 &&
            Near((tabBounds.Top + tabBounds.Bottom) / 2, (createBounds.Top + createBounds.Bottom) / 2) &&
            Near(createBounds.Right, Bounds(row, page).Right),
            "Create Key must stay on the tab row, centered and flush right without overlap.");
        tabs.SelectedItem = tabs.Items[1];
        await WaitFor(() => create.Visibility == Visibility.Collapsed &&
            Named<StackPanel>(page, "KeyAccessPanel").Visibility == Visibility.Visible,
            "Create Key action remained on the connection-guide tab.", token);
        var document = Named<TextBlock>(page, "KeyTextExampleDocument");
        var guideScroller = Named<ScrollViewer>(page, "MainScrollViewer");
        await WaitFor(() => document.ActualWidth > 0 && guideScroller.ScrollableHeight > 100 &&
            document.Text.Contains("POST /responses", StringComparison.Ordinal),
            "The Key protocol reference must render immediately and stay vertically scrollable.", token);
        Require(document.IsTextSelectionEnabled && document.TextWrapping == TextWrapping.Wrap &&
            Near(Bounds(document, page).Left - Bounds(row, page).Left, 12) &&
            Bounds(document, page).Right <= Bounds(row, page).Right,
            "Selectable protocol examples must wrap inside the content rail.");
        tabs.SelectedItem = tabs.Items[0];
        await WaitFor(() => create.Visibility == Visibility.Visible,
            "Create Key did not return on management.", token);
        _measurements.Add(FormattableString.Invariant(
            $"{mode} {theme}: Home title={Shape(homeBounds)} first metric={Shape(metricBounds)} Key title={Shape(keyBounds)} Key tabs={Shape(tabBounds)} new key={Shape(createBounds)}"));

        SelectPage("NavItemProviders");
        await WaitFor(() => Find<ListView>(page, "ProviderList") is { IsLoaded: true } provider &&
            Find<ScrollViewer>(provider, "ScrollViewer") is { ScrollableHeight: > 200 },
            "The provider viewport did not return after checking headings.", token);
    }

    private async Task CheckSidebarTabChoicesAsync(Window window, MainPage page, NavigationView nav, CancellationToken token)
    {
        _stage = "Settings: selecting the production destination";
        nav.SelectedItem = nav.MenuItems.OfType<NavigationViewItem>()
            .Single(item => AutomationProperties.GetAutomationId(item) == "NavItemSettings");
        await WaitFor(() => Find<SelectorBar>(page, "SettingsTabs") is { IsLoaded: true, SelectedItem: not null },
            "Settings tabs did not load.", token);
        _stage = "Settings: selecting the real Sidebar category";
        var tabs = Named<SelectorBar>(page, "SettingsTabs");
        tabs.SelectedItem = tabs.Items.Single(item => item is not null &&
            AutomationProperties.GetAutomationId(item) == "SettingsSidebarTab");
        _stage = "Settings: waiting for six real controls at the wide viewport";
        await WaitFor(() => tabs.SelectedItem?.Tag is "sidebar" &&
            Find<SidebarTabChoicePanel>(page, "SettingsSidebarTabChoices") is { IsLoaded: true, ActualWidth: > 360 } value &&
            value.Children.Count == SidebarTabStripLogic.DefaultOrder.Count,
            "The real Settings sidebar preferences did not load at the wide width.", token);
        _stage = "Settings: measuring the wide toggle rows";
        var choices = Named<SidebarTabChoicePanel>(page, "SettingsSidebarTabChoices");
        var toggles = choices.Children.OfType<ToggleSwitch>().ToArray();
        Require(toggles.Select(x => x.Tag).SequenceEqual(SidebarTabStripLogic.DefaultOrder.Cast<object>()),
            "Adaptive placement changed the Settings toggle order.");
        var firstWide = Bounds(toggles[0], choices);
        var secondWide = Bounds(toggles[1], choices);
        Require(Near(firstWide.Top, secondWide.Top) && secondWide.Left >= firstWide.Right - 1,
            "The Settings choices did not use two non-overlapping columns in the real wide panel.");
        var wideWidth = choices.ActualWidth;

        _stage = "Settings: resizing the whole client to 540 DIP and selecting Light";
        const int narrowClient = 540;
        var scale = page.XamlRoot.RasterizationScale;
        window.AppWindow.ResizeClient(new SizeInt32((int)Math.Round(narrowClient * scale),
            (int)Math.Round(page.ActualHeight * scale)));
        page.RequestedTheme = ElementTheme.Light;
        _stage = "Settings: waiting for the real narrow viewport and one column";
        try
        {
            await WaitFor(() => Near(page.ActualWidth, narrowClient, 2) && page.ActualTheme == ElementTheme.Light &&
                nav.IsPaneOpen && choices.ActualWidth is > 0 and < 360 &&
                Bounds(toggles[1], choices).Top > Bounds(toggles[0], choices).Bottom,
                "The real Settings page did not wrap to one column after narrowing the complete window.", token);
        }
        catch (FixtureFailure)
        {
            _measurements.Add(FormattableString.Invariant(
                $"Settings narrow wait: target {narrowClient} DIP, client {page.ActualWidth:F1} DIP, content {choices.ActualWidth:F1} DIP, pane open={nav.IsPaneOpen}, theme={page.ActualTheme}"));
            throw;
        }

        _stage = "Settings: measuring narrow toggle rows";
        var rows = toggles.Select(toggle => Bounds(toggle, choices)).ToArray();
        Require(rows.All(row => Near(row.Left, rows[0].Left) && row.Right <= choices.ActualWidth + 1) &&
            rows.Zip(rows.Skip(1)).All(pair => pair.First.Bottom < pair.Second.Top),
            "Narrow Settings controls overlap, overflow or change visual order.");
        _measurements.Add(FormattableString.Invariant(
            $"Settings sidebar choices: wide content {wideWidth:F1} DIP, two top-row bounds={Shape(firstWide)}/{Shape(secondWide)}; real narrow client {page.ActualWidth:F1} DIP and content {choices.ActualWidth:F1} DIP, {rows.Length} distinct rows"));

        nav.SelectedItem = nav.MenuItems.OfType<NavigationViewItem>()
            .Single(item => AutomationProperties.GetAutomationId(item) == "NavItemProviders");
        await WaitFor(() => Find<ListView>(page, "ProviderList") is { IsLoaded: true } provider &&
            Find<ScrollViewer>(provider, "ScrollViewer") is { ScrollableHeight: > 200 },
            "The provider viewport did not return after checking Settings.", token);
    }

    private async Task CheckSidebarTaskCardReadabilityAsync(Window window, CancellationToken token)
    {
        _stage = "synthetic task card palette on both native themes";
        // Use the actual app style on a neutral WinUI background in the fixture only.
        // This does not inspect live sidebar data or simulate the user's custom material.
        var surface = (StackPanel)XamlReader.Load("""
            <StackPanel xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                        Background="{ThemeResource SolidBackgroundFillColorBaseBrush}"
                        Padding="12" Spacing="4" />
            """);
        var style = (Style)Resources["SidebarAgentProgressTaskCardStyle"];
        var cards = new List<(Border Card, TextBlock Title, TextBlock Detail)>();
        foreach (var sample in new[] { ("Task 6.2", 0), ("Child 6.2", 12) })
        {
            var title = new TextBlock { Text = sample.Item1, TextWrapping = TextWrapping.Wrap };
            var detail = new TextBlock { Text = "派单信息", FontSize = 12, Opacity = 0.78, TextWrapping = TextWrapping.Wrap };
            var contents = new StackPanel { Spacing = 4 };
            contents.Children.Add(title);
            contents.Children.Add(detail);
            var card = new Border { Style = style, Margin = new Thickness(sample.Item2, 0, 0, 0), Child = contents };
            cards.Add((card, title, detail));
            surface.Children.Add(card);
        }
        window.Content = surface;

        foreach (var theme in new[] { ElementTheme.Light, ElementTheme.Dark })
        {
            _stage = $"synthetic task card palette: {theme}";
            surface.RequestedTheme = theme;
            await WaitFor(() => surface.ActualTheme == theme && cards.All(item => item.Card.ActualTheme == theme &&
                item.Title.ActualWidth > 0 && item.Card.Background is SolidColorBrush && item.Detail.Foreground is SolidColorBrush),
                "Task card theme resources or layout did not resolve.", token);
            var backdrop = ((SolidColorBrush)surface.Background).Color;
            foreach (var (card, title, detail) in cards)
            {
                var fill = (SolidColorBrush)card.Background;
                var stroke = (SolidColorBrush)card.BorderBrush;
                Require(fill.Color.A > 0 && stroke.Color.A > 0 && Near(card.BorderThickness.Left, 1),
                    "Each synthetic task must resolve a visible native fill and stroke.");
                var baseRgb = (backdrop.R / 255d, backdrop.G / 255d, backdrop.B / 255d);
                var cardRgb = Composite(baseRgb, fill);
                var titleRatio = Contrast(cardRgb, Composite(cardRgb, (SolidColorBrush)title.Foreground, title.Opacity));
                var detailRatio = Contrast(cardRgb, Composite(cardRgb, (SolidColorBrush)detail.Foreground, detail.Opacity));
                Require(titleRatio >= 4.5 && detailRatio >= 4.5,
                    "Task title or subdued detail fell below 4.5:1 on the native theme sample.");
                _measurements.Add(FormattableString.Invariant(
                    $"Task card {theme}: title {titleRatio:F2}:1 and detail {detailRatio:F2}:1, fill alpha {fill.Color.A}, stroke alpha {stroke.Color.A}"));
            }
            var parent = Bounds(cards[0].Card, surface);
            var child = Bounds(cards[1].Card, surface);
            Require(child.Top > parent.Bottom && Near(child.Left - parent.Left, 12) && Near(child.Right, parent.Right),
                "The two styled task cards must be separate, with hierarchy indentation outside the child card.");
        }

        static (double R, double G, double B) Composite((double R, double G, double B) under, SolidColorBrush brush, double opacity = 1)
        {
            var color = brush.Color;
            var alpha = opacity * brush.Opacity * color.A / 255d;
            return (under.R * (1 - alpha) + color.R / 255d * alpha,
                under.G * (1 - alpha) + color.G / 255d * alpha,
                under.B * (1 - alpha) + color.B / 255d * alpha);
        }

        static double Contrast((double R, double G, double B) first, (double R, double G, double B) second)
        {
            static double Linear(double part) => part <= 0.04045 ? part / 12.92 : Math.Pow((part + 0.055) / 1.055, 2.4);
            static double Luminance((double R, double G, double B) c) => 0.2126 * Linear(c.R) + 0.7152 * Linear(c.G) + 0.0722 * Linear(c.B);
            var a = Luminance(first);
            var b = Luminance(second);
            return (Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05);
        }
    }

    private static Border? GetCard(ListView list, ProviderCard item)
    {
        if (list.ContainerFromItem(item) is not ListViewItem container) return null;
        var name = Descendants(container).OfType<TextBlock>()
            .FirstOrDefault(text => AutomationProperties.GetAutomationId(text) == item.Source.Id);
        for (DependencyObject? element = name; element is not null && element != container; element = VisualTreeHelper.GetParent(element))
        {
            if (element is Border border) return border;
        }
        return null;
    }

    private static string FixtureId(int row) => FixturePrefix + row.ToString("00", CultureInfo.InvariantCulture);
    private static string Shape(Rect bounds) => FormattableString.Invariant(
        $"{bounds.Left:F1},{bounds.Top:F1},{bounds.Width:F1},{bounds.Height:F1}");
    private static Rect Bounds(FrameworkElement element, FrameworkElement relative) =>
        element.TransformToVisual(relative).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
    private static Rect ClippedBounds(FrameworkElement element, FrameworkElement relative)
    {
        if (element.Clip is not RectangleGeometry geometry)
            throw new FixtureFailure("The native SplitView pane did not expose its clipping geometry.");
        var clip = geometry.Transform?.TransformBounds(geometry.Rect) ?? geometry.Rect;
        // Compact WinUI retains the full pane layout slot and clips the overflow.
        var left = Math.Max(0, clip.Left);
        var top = Math.Max(0, clip.Top);
        var right = Math.Min(element.ActualWidth, clip.Right);
        var bottom = Math.Min(element.ActualHeight, clip.Bottom);
        return element.TransformToVisual(relative).TransformBounds(
            new Rect(left, top, Math.Max(0, right - left), Math.Max(0, bottom - top)));
    }
    private static bool Near(double a, double b, double tolerance = 1.5) => Math.Abs(a - b) <= tolerance;

    private static T Named<T>(DependencyObject parent, string name) where T : FrameworkElement =>
        Find<T>(parent, name) ?? throw new FixtureFailure($"Native visual '{name}' is missing.");
    private static T? Find<T>(DependencyObject parent, string name) where T : FrameworkElement =>
        Descendants(parent).OfType<T>().FirstOrDefault(element => element.Name == name);

    private static IEnumerable<DependencyObject> Descendants(DependencyObject node)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(node); index++)
        {
            var child = VisualTreeHelper.GetChild(node, index);
            yield return child;
            foreach (var descendant in Descendants(child)) yield return descendant;
        }
    }

    private static async Task WaitFor(Func<bool> ready, string failure, CancellationToken token)
    {
        var wait = Stopwatch.StartNew();
        while (!ready())
        {
            if (wait.Elapsed > TimeSpan.FromSeconds(9)) throw new FixtureFailure(failure);
            await Task.Delay(50, token);
        }
    }

    private static void Require(bool condition, string failure)
    {
        if (!condition) throw new FixtureFailure(failure);
    }

    private void Finish(Exception? error)
    {
        // Export only known assertion text or a CLR exception type/code. The
        // measurement array contains synthetic layout, never profile data/paths.
        File.WriteAllText(_result, JsonSerializer.Serialize(new
        {
            passed = error is null,
            stage = error is null ? "complete" : _stage,
            error = error?.GetType().Name,
            detail = error is null ? null : SafeExceptionDetail(error),
            measurements = _measurements
        }));
        _fixtureWindow?.Close();
        Environment.Exit(error is null ? 0 : 1);
    }

    private static string SafeExceptionDetail(Exception error)
    {
        if (error is FixtureFailure) return error.Message;
        var hresult = $"HRESULT 0x{error.HResult:X8}";
        return error is ArgumentException { ParamName: "settings" or "imageStore" or "element" or "node" or "target" or "relative" or "source" or "value" } argument
            ? $"{hresult}; parameter {argument.ParamName}"
            : hresult;
    }

    private sealed class FixtureFailure(string message) : Exception(message);
}

// This partial is compiled only in the native geometry fixture. The real Settings
// XAML expects these preference services before entering the page. Use the
// existing fixture-only repository; do not call App.OnLaunched or start any broker.
public partial class App
{
    internal async Task InitializeGeometryFixtureSettingsAsync(IDataDirectoryProvider directories,
        SqliteGatewayConfigurationRepository repository, CancellationToken token)
    {
        ElementMarkerPreferences = new ElementMarkerSettings(
            key => repository.GetAppSettingAsync(key, token),
            (key, value) => repository.SetAppSettingAsync(key, value, token));
        MainWindowBackgroundImageStore = new MainWindowBackgroundImageStore(directories);
        MainWindowBackgroundPreferences = new MainWindowBackgroundSettings(
            keys => repository.GetAppSettingsAsync(keys, token),
            values => repository.SetAppSettingsAsync(values, token),
            MainWindowBackgroundImageStore);
        UiTypographyPreferences = AppTypographyResources.InitializeStartup(
            Resources,
            keys => repository.GetAppSettingsAsync(keys, token),
            values => repository.SetAppSettingsAsync(values, token));
        await ElementMarkerPreferences.LoadAsync();
        await MainWindowBackgroundPreferences.LoadAsync();
    }
}
