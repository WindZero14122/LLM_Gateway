using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace LLMGateway.App;

internal static class CardDragHitTest
{
    public static bool CanStart(DependencyObject? origin, UIElement card)
    {
        for (var node = origin; node is not null && !ReferenceEquals(node, card); node = VisualTreeHelper.GetParent(node))
        {
            if (node is ButtonBase or ToggleSwitch or TextBox or ComboBox or Slider or ScrollBar ||
                node is FrameworkElement { Name: "MemberCardBorder" or "PoolCardBorder" }) return false;
        }
        return origin is not null;
    }
}
