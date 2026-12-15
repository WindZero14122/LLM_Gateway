using System.Reflection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace LLMGateway.App;

internal sealed record ElementMarkerNode(string Type, string? Name, string? AutomationId);

internal sealed record ElementMarkerAppearance(
    string? BackgroundType,
    string? BackgroundColor,
    double Opacity,
    string? CornerRadius,
    string? Padding,
    string Margin,
    string? BorderThickness,
    string HorizontalAlignment,
    string VerticalAlignment);

internal static class ElementMarkerMetadata
{
    private static readonly HashSet<string> StaticAutomationNames = new(StringComparer.Ordinal)
    {
        "首页快捷操作栏", "打开外置侧边栏", "启动网关服务", "停止网关服务", "修改网关端口", "选择项目",
        "打开项目菜单", "锁定布局", "侧边栏标签页", "灵感", "浏览器", "终端",
        "设置分类", "统计页面", "当前项目", "新建项目", "刷新项目和记忆列表"
    };

    private static readonly HashSet<string> StaticAutomationIds = new(StringComparer.Ordinal)
    {
        "HomeFloatingActionBar", "SidebarBrowserToolbar", "SidebarFilesToolbar",
        "SidebarTerminalTabButton", "KeyApiEndpointCard", "KeyApiEndpointText", "ChangeGatewayPortButton", "GatewayStartStopButton",
        "CopyApiBaseUrlButton", "OpenExternalSidebarButton", "MaterialStyleLiquidGlassOption",
        "MaterialStyleFrostedGlassOption", "MainWindowBackgroundModeSelector"
    };

    internal static IReadOnlyDictionary<string, object?> Create(
        FrameworkElement selected,
        FrameworkElement hitElement,
        Window window,
        string? materialStyle,
        string? backgroundMode,
        string hostKind,
        string? ownerControl)
    {
        var lineage = new List<FrameworkElement>(12);
        DependencyObject? current = selected;
        while (current is FrameworkElement element && lineage.Count < 48)
        {
            lineage.Add(element);
            current = VisualTreeHelper.GetParent(element);
        }

        var nodes = lineage.Select(ToNode).ToArray();
        var page = lineage.FirstOrDefault(element => element.GetType().Name.EndsWith("Page", StringComparison.Ordinal))
            ?.GetType().Name;
        var section = lineage.FirstOrDefault(element => element.Name?.EndsWith("Section", StringComparison.Ordinal) == true)?.Name
            ?? lineage.Skip(1).FirstOrDefault(element => !string.IsNullOrWhiteSpace(element.Name))?.Name;
        var path = string.Join(" > ", nodes.Reverse().Select(FormatNode));

        return new Dictionary<string, object?>
        {
            ["appVersion"] = Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "unknown",
            ["window"] = window.GetType().Name,
            ["page"] = page,
            ["section"] = section,
            ["name"] = selected.Name is { Length: > 0 } name ? name : null,
            ["automationId"] = SafeAutomationId(selected),
            ["automationName"] = SafeAutomationName(selected),
            ["hitElement"] = ToNode(hitElement),
            ["selectedElement"] = ToNode(selected),
            ["elementPath"] = path,
            ["ancestors"] = nodes.Skip(1).ToArray(),
            ["descendantControls"] = GetDescendantControls(selected),
            ["appearance"] = GetAppearance(selected),
            ["theme"] = selected.ActualTheme.ToString(),
            ["materialStyle"] = materialStyle,
            ["backgroundMode"] = backgroundMode,
            ["hostKind"] = hostKind,
            ["ownerControl"] = ownerControl
        };
    }

    private static ElementMarkerNode ToNode(FrameworkElement element)
        => new(element.GetType().Name,
            string.IsNullOrWhiteSpace(element.Name) ? null : element.Name,
            SafeAutomationId(element));

    internal static string? SafeAutomationId(FrameworkElement element)
    {
        var id = AutomationProperties.GetAutomationId(element);
        if (string.IsNullOrWhiteSpace(id)) return null;
        if (string.Equals(id, element.Name, StringComparison.Ordinal) || StaticAutomationIds.Contains(id))
            return id;
        return null;
    }

    private static string? SafeAutomationName(FrameworkElement element)
    {
        var name = AutomationProperties.GetName(element);
        return StaticAutomationNames.Contains(name) ? name : null;
    }

    private static string FormatNode(ElementMarkerNode node)
        => string.IsNullOrWhiteSpace(node.Name) ? node.Type : $"{node.Type}#{node.Name}";

    private static IReadOnlyList<ElementMarkerNode> GetDescendantControls(FrameworkElement root)
    {
        var result = new List<ElementMarkerNode>(8);
        var remaining = 96;
        Visit(root, 0);
        return result;

        void Visit(DependencyObject parent, int depth)
        {
            if (depth >= 5 || result.Count >= 12)
                return;

            var count = VisualTreeHelper.GetChildrenCount(parent);
            for (var index = 0; index < count && result.Count < 12 && remaining-- > 0; index++)
            {
                var child = VisualTreeHelper.GetChild(parent, index);
                if (child is FrameworkElement element &&
                    (IsInteractive(element) || !string.IsNullOrWhiteSpace(element.Name) ||
                     !string.IsNullOrWhiteSpace(SafeAutomationId(element))))
                {
                    result.Add(ToNode(element));
                }
                Visit(child, depth + 1);
            }
        }
    }

    private static bool IsInteractive(FrameworkElement element)
        => element is ButtonBase or ToggleSwitch or TextBox or PasswordBox or ComboBox or SelectorItem or
            MenuFlyoutItemBase or Slider or Expander or CheckBox or RadioButton;

    private static ElementMarkerAppearance GetAppearance(FrameworkElement element)
    {
        Brush? background = element switch
        {
            Border border => border.Background,
            Control control => control.Background,
            Panel panel => panel.Background,
            _ => null
        };
        var backgroundType = background?.GetType().Name;
        var color = background is SolidColorBrush solid
            ? $"#{solid.Color.A:X2}{solid.Color.R:X2}{solid.Color.G:X2}{solid.Color.B:X2}"
            : null;
        var cornerRadius = element is Border corneredBorder
            ? Format(corneredBorder.CornerRadius)
            : null;
        var padding = element switch
        {
            Border borderElement => Format(borderElement.Padding),
            Control control => Format(control.Padding),
            _ => null
        };
        var borderThickness = element is Border borderWithThickness
            ? Format(borderWithThickness.BorderThickness)
            : null;

        return new ElementMarkerAppearance(
            backgroundType,
            color,
            Math.Round(element.Opacity, 3),
            cornerRadius,
            padding,
            Format(element.Margin),
            borderThickness,
            element.HorizontalAlignment.ToString(),
            element.VerticalAlignment.ToString());
    }

    private static string Format(Thickness value)
        => $"{value.Left:0.##},{value.Top:0.##},{value.Right:0.##},{value.Bottom:0.##}";

    private static string Format(CornerRadius value)
        => $"{value.TopLeft:0.##},{value.TopRight:0.##},{value.BottomRight:0.##},{value.BottomLeft:0.##}";
}
