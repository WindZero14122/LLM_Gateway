using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using WinRT.Interop;

// To learn more about WinUI, the WinUI project structure,
// and more about our project templates, see: http://aka.ms/winui-project-info.

namespace LLMGateway.App;

/// <summary>
/// The application window. This hosts a Frame that displays pages. Add your
/// UI and logic to MainPage.xaml / MainPage.xaml.cs instead of here so you
/// can use Page features such as navigation events and the Loaded lifecycle.
/// </summary>
public sealed partial class MainWindow : Window
{
    private readonly WindowThemeBinding _themeBinding;
    private bool _mainPageCreated;
    private bool _isHostVisible = true;
    private bool _isClosed;

    public MainPage? CurrentPage => RootFrame.Content as MainPage;

    public MainWindow()
    {
        InitializeComponent();
        var app = (App)Application.Current;
        AppTypographyResources.ApplyToWindowRoot(app.UiTypographyPreferences.StartupApplied, AppTitleBar, RootFrame);
        _themeBinding = new WindowThemeBinding(WindowRootGrid, app.MainWindowBackgroundPreferences);
        ElementMarker.Attach(this, app.ElementMarkerPreferences, () =>
        {
            var state = BackgroundSurface.CurrentRenderState;
            return (state.EffectiveMaterialStyle.ToString(), state.EffectiveMode.ToString());
        }, floatingSurfaceProvider: () => CurrentPage?.VisibleHomeActionBar);
        BackgroundSurface.RenderStateChanged += OnBackgroundRenderStateChanged;
        BackgroundSurface.Attach(app.MainWindowBackgroundPreferences, app.MainWindowBackgroundImageStore, isPreviewMode: false);
        WindowBackdropCoordinator.Apply(this, BackgroundSurface.CurrentRenderState.EffectiveBackdrop);

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);

        GatewayWindowIcon.Attach(this);

        AppWindow.Changed += OnAppWindowChanged;
        VisibilityChanged += OnWindowVisibilityChanged;
        Closed += OnMainWindowClosed;
        UpdateBackgroundHostState();
    }

    internal void SetHostVisible(bool isVisible)
    {
        _isHostVisible = isVisible;
        UpdateBackgroundHostState();
    }

    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (args.DidPositionChange || args.DidSizeChange || args.DidPresenterChange || args.DidVisibilityChange)
            UpdateBackgroundHostState();
    }

    private void OnWindowVisibilityChanged(object sender, WindowVisibilityChangedEventArgs args)
    {
        UpdateBackgroundHostState();
    }

    private void OnMainWindowClosed(object sender, WindowEventArgs args)
    {
        _isClosed = true;
        AppWindow.Changed -= OnAppWindowChanged;
        VisibilityChanged -= OnWindowVisibilityChanged;
        Closed -= OnMainWindowClosed;
        _themeBinding.Dispose();
        BackgroundSurface.RenderStateChanged -= OnBackgroundRenderStateChanged;
        BackgroundSurface.Detach();
    }

    private void OnBackgroundRenderStateChanged(MainWindowBackgroundRenderState state)
    {
        if (_isClosed)
            return;

        WindowBackdropCoordinator.Apply(this, state.EffectiveBackdrop);
        CurrentPage?.ApplyWindowAppearanceState(state, BackgroundSurface.LensSource);
    }

    private void UpdateBackgroundHostState()
    {
        if (_isClosed)
            return;

        var hwnd = WindowNative.GetWindowHandle(this);
        var isMinimized =
            (AppWindow.Presenter is OverlappedPresenter presenter &&
             presenter.State == OverlappedPresenterState.Minimized) ||
            (hwnd != IntPtr.Zero && IsIconic(hwnd));
        var isOffscreen = hwnd != IntPtr.Zero && MonitorFromWindow(hwnd, MonitorDefaultToNull) == IntPtr.Zero;
        var isVisible = _isHostVisible && Visible && AppWindow.IsVisible;

        BackgroundSurface.SetHostState(isVisible, isMinimized, isOffscreen);
    }

    public void EnsureMainPage()
    {
        if (_mainPageCreated)
            return;

        _mainPageCreated = true;
        try
        {
            if (!RootFrame.Navigate(typeof(MainPage)))
                _mainPageCreated = false;
            else
                CurrentPage?.ApplyWindowAppearanceState(BackgroundSurface.CurrentRenderState, BackgroundSurface.LensSource);
        }
        catch
        {
            _mainPageCreated = CurrentPage is not null;
            throw;
        }
    }

    private const uint MonitorDefaultToNull = 0;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hWnd, uint dwFlags);
}
