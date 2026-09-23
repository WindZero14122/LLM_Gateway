using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using System.Text.Json;
using Windows.Graphics;

namespace LLMGateway.App;

public sealed partial class InspirationWindow : Window
{
    private const string BoundsSettingKey = "Inspiration.WindowBounds";
    private const string PinSettingKey = "Inspiration.AlwaysOnTop";
    private SqliteGatewayConfigurationRepository? _settingsRepository;
    private bool _allowClose;

    public InspirationWindow()
    {
        InitializeComponent();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(WindowTitleBar);
        AppWindow.Title = "灵感 · LLM Gateway";
        var presenter = OverlappedPresenter.Create();
        presenter.IsResizable = true;
        presenter.IsAlwaysOnTop = true;
        AppWindow.SetPresenter(presenter);
        AppWindow.Resize(new SizeInt32(470, 900));
        AppWindow.Closing += OnClosing;

        var directories = new LocalAppDataDirectoryProvider();
        _settingsRepository = new SqliteGatewayConfigurationRepository(directories);
        PageContent.Initialize(new SqliteInspirationRepository(directories), directories);
        PageContent.AlwaysOnTopChanged += value =>
        {
            if (AppWindow.Presenter is OverlappedPresenter currentPresenter)
                currentPresenter.IsAlwaysOnTop = value;
            _ = _settingsRepository.SetAppSettingAsync(PinSettingKey, value ? "true" : "false");
        };
        _ = RestoreWindowSettingsAsync();
    }

    public InspirationPage Page => PageContent;

    public void Reveal()
    {
        var handle = WinRT.Interop.WindowNative.GetWindowHandle(this);
        ShowWindow(handle, 5 /* SW_SHOW */);
        ShowWindow(handle, 9 /* SW_RESTORE */);
        Activate();
        PageContent.Refresh();
    }

    public void CloseForApplicationExit()
    {
        _allowClose = true;
        _ = PersistWindowSettingsAsync();
        Close();
    }

    private void OnClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_allowClose) return;
        args.Cancel = true;
        _ = PersistWindowSettingsAsync();
        ShowWindow(WinRT.Interop.WindowNative.GetWindowHandle(this), 0 /* SW_HIDE */);
    }

    private async Task RestoreWindowSettingsAsync()
    {
        try
        {
            await _settingsRepository!.InitializeAsync();
            var saved = await _settingsRepository.GetAppSettingAsync(BoundsSettingKey);
            var pin = await _settingsRepository.GetAppSettingAsync(PinSettingKey);
            if (bool.TryParse(pin, out var pinEnabled) && !pinEnabled)
            {
                if (AppWindow.Presenter is OverlappedPresenter presenter) presenter.IsAlwaysOnTop = false;
                PageContent.SetAlwaysOnTop(false);
            }
            if (string.IsNullOrWhiteSpace(saved)) return;
            var bounds = JsonSerializer.Deserialize<WindowBounds>(saved);
            if (bounds is null) return;

            var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest);
            if (area is null) return;
            var work = area.WorkArea;
            var width = Math.Clamp(bounds.Width, 420, Math.Max(420, work.Width));
            var height = Math.Clamp(bounds.Height, 640, Math.Max(640, work.Height));
            var x = Math.Clamp(bounds.X, work.X, Math.Max(work.X, work.X + work.Width - width));
            var y = Math.Clamp(bounds.Y, work.Y, Math.Max(work.Y, work.Y + work.Height - height));
            AppWindow.MoveAndResize(new RectInt32(x, y, width, height));
        }
        catch
        {
            // Bad or stale window preferences must never prevent the sidebar from opening.
        }
    }

    private async Task PersistWindowSettingsAsync()
    {
        try
        {
            if (_settingsRepository is null) return;
            await _settingsRepository.InitializeAsync();
            var position = AppWindow.Position;
            var size = AppWindow.Size;
            var json = JsonSerializer.Serialize(new WindowBounds(position.X, position.Y, size.Width, size.Height));
            await _settingsRepository.SetAppSettingAsync(BoundsSettingKey, json);
        }
        catch
        {
            // Saving a window preference is best-effort; it is not user content.
        }
    }

    private sealed record WindowBounds(int X, int Y, int Width, int Height);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int command);
}
