using LLMGateway.App;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LLMGateway.VideoSettingsSmoke;

public partial class App
{
    private async Task CheckDropdownGlassAsync(Grid root)
    {
        var combo = new ComboBox { ItemsSource = new[] { "alpha", "beta" }, SelectedIndex = 0 };
        var menu = new MenuFlyout { Items = { new MenuFlyoutItem { Text = "gamma" } } };
        var trigger = new DropDownButton { Content = "Menu", Flyout = menu };
        var suggest = new AutoSuggestBox { ItemsSource = new[] { "delta", "zeta" } };
        var style = new Style(typeof(FlyoutPresenter));
        style.Setters.Add(new Setter(DropdownGlass.EnabledProperty, true));
        var flyout = new Flyout { FlyoutPresenterStyle = style, Content = new Button { Content = "Tabs" } };
        root.Children.Add(new StackPanel { Children = { combo, trigger, suggest } });
        await UntilAsync(() => combo.IsLoaded, "Dropdown fixtures loaded");
        WindowBackdropCoordinator.HighContrastOverride = () => false;
        WindowBackdropCoordinator.TransparencyEnabledOverride = () => true;
        DropdownGlass.SetPreferences(WindowMaterialStyle.LiquidGlass, MainWindowBackgroundMode.LiquidRainbow);

        T? Open<T>() where T : FrameworkElement =>
            VisualTreeHelper.GetOpenPopupsForXamlRoot(root.XamlRoot).Select(p => p.Child).OfType<T>().FirstOrDefault();
        foreach (var theme in new[] { ElementTheme.Dark, ElementTheme.Light })
        {
            root.RequestedTheme = theme;
            combo.IsDropDownOpen = true;
            await UntilAsync(() => Open<FrameworkElement>() is not null, $"{theme} Combo popup open");
            var panel = (Border)((FrameworkElement)VisualTreeHelper.GetChild(combo, 0)).FindName("PopupBorder");
            await UntilAsync(() => panel.Background is AcrylicBrush && panel.BorderBrush is RadialGradientBrush,
                $"{theme} ComboBox popup gets glass");
            var fill = (AcrylicBrush)panel.Background;
            Check(fill.FallbackColor.A >= 230 && (fill.TintColor.R > 128) == (theme == ElementTheme.Light) &&
                  combo.SelectedIndex == 0 && combo.IsTabStop, $"{theme} tint matches the popup and selection stays put");
            DropdownGlass.SetPreferences(WindowMaterialStyle.Mica, MainWindowBackgroundMode.LiquidRainbow);
            await UntilAsync(() => panel.Background is AcrylicBrush && panel.BorderBrush is not RadialGradientBrush, $"{theme} ComboBox keeps blur without the Liquid Glass rim");
            DropdownGlass.SetPreferences(WindowMaterialStyle.LiquidGlass, MainWindowBackgroundMode.LiquidRainbow);
            await UntilAsync(() => panel.BorderBrush is RadialGradientBrush, $"{theme} open ComboBox resumes glass");
            combo.IsDropDownOpen = false;
            await UntilAsync(() => !panel.IsLoaded && panel.BorderBrush is not RadialGradientBrush, $"{theme} ComboBox overlay released");
            menu.ShowAt(trigger);
            await UntilAsync(() => Open<MenuFlyoutPresenter>() is { Background: AcrylicBrush, BorderBrush: RadialGradientBrush },
                $"{theme} menu presenter gets glass");
            var presenter = Open<MenuFlyoutPresenter>()!;
            DropdownGlass.SetPreferences(WindowMaterialStyle.FrostedGlass, MainWindowBackgroundMode.Default);
            await UntilAsync(() => presenter.Background is AcrylicBrush && presenter.BorderBrush is not RadialGradientBrush && menu.Items[0].IsEnabled,
                $"{theme} menu retains blur and interaction on frosted glass");
            menu.Hide();
            await UntilAsync(() => Open<MenuFlyoutPresenter>() is null, $"{theme} menu dismissed");
            DropdownGlass.SetPreferences(WindowMaterialStyle.LiquidGlass, MainWindowBackgroundMode.LocalImage);
            suggest.Focus(FocusState.Programmatic);
            suggest.IsSuggestionListOpen = true;
            await UntilAsync(() => Open<Border>() is { Name: "SuggestionsContainer", Background: AcrylicBrush, BorderBrush: RadialGradientBrush },
                $"{theme} address suggestions get glass");
            suggest.IsSuggestionListOpen = false;
            await UntilAsync(() => Open<Border>() is null, $"{theme} suggestions dismissed");
            flyout.ShowAt(trigger);
            await UntilAsync(() => Open<FlyoutPresenter>() is { Background: AcrylicBrush, BorderBrush: RadialGradientBrush },
                $"{theme} tab list gets glass");
            flyout.Hide();
            await UntilAsync(() => Open<FlyoutPresenter>() is null, $"{theme} tab list dismissed");
        }

        var target = new Button { Content = "Context" };
        var context = new MenuFlyout { Items = { new MenuFlyoutItem { Text = "Copy" } } };
        target.ContextFlyout = context;
        var secondary = new Window { Content = target };
        secondary.Activate();
        await UntilAsync(() => target.IsLoaded, "Secondary window loaded");
        bool closed = false;
        context.Closed += (_, _) => closed = true;
        foreach (var (contrast, transparency) in new[] { (true, true), (false, false), (false, true) })
        {
            WindowBackdropCoordinator.HighContrastOverride = () => contrast;
            WindowBackdropCoordinator.TransparencyEnabledOverride = () => transparency;
            closed = false;
            context.ShowAt(target);
            MenuFlyoutPresenter? Current() => VisualTreeHelper.GetOpenPopupsForXamlRoot(target.XamlRoot)
                .Select(p => p.Child).OfType<MenuFlyoutPresenter>().FirstOrDefault();
            await UntilAsync(() => Current()?.IsLoaded == true, "Secondary context menu opened");
            bool glass = !contrast && transparency;
            await UntilAsync(() => Current() is { } panel && (panel.BorderBrush is RadialGradientBrush) == glass,
                $"Secondary context menu: high contrast {contrast}, transparency {transparency}, glass {glass}");
            var old = Current()!;
            context.Hide();
            await UntilAsync(() => closed && !old.IsLoaded && old.BorderBrush is not RadialGradientBrush,
                "Secondary context menu fully dismissed and restored");
        }
        secondary.Close();
    }
}
