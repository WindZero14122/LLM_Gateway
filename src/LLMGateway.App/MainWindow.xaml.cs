using Microsoft.UI.Xaml;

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
    private bool _mainPageCreated;

    public MainPage? CurrentPage => RootFrame.Content as MainPage;

    public MainWindow()
    {
        InitializeComponent();
        ElementMarker.Attach(this, ((App)Application.Current).ElementMarkerPreferences);

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);

        try
        {
            var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");
            if (File.Exists(iconPath))
            {
                AppWindow.SetIcon(iconPath);
            }
        }
        catch
        {
            // A missing/locked icon must not prevent the gateway UI from opening.
        }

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
        }
        catch
        {
            _mainPageCreated = CurrentPage is not null;
            throw;
        }
    }
}
