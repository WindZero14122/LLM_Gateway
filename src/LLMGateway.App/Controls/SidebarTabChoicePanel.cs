using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace LLMGateway.App.Controls;

/// <summary>Arranges the settings toggles in row order without changing their UI tree.</summary>
public sealed class SidebarTabChoicePanel : Panel
{
    private int _columns = 1;
    private double[] _rowHeights = [];

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Children.Count == 0)
        {
            _rowHeights = [];
            return default;
        }

        // Measure the real WinUI controls (including localized or scaled text)
        // before selecting a column count. Then let labels wrap in the final cells.
        var widest = 0d;
        foreach (var child in Children)
        {
            child.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            widest = Math.Max(widest, child.DesiredSize.Width);
        }

        var fit = SidebarTabChoiceLayout.Fit(availableSize.Width, widest, Children.Count);
        _columns = fit.Columns;
        var cellWidth = SidebarTabChoiceLayout.CellWidth(fit.Width, _columns);
        _rowHeights = new double[(Children.Count + _columns - 1) / _columns];
        for (var index = 0; index < Children.Count; index++)
        {
            var child = Children[index];
            child.Measure(new Size(cellWidth, double.PositiveInfinity));
            var row = index / _columns;
            _rowHeights[row] = Math.Max(_rowHeights[row], child.DesiredSize.Height);
        }

        return new Size(fit.Width, _rowHeights.Sum() + (_rowHeights.Length - 1) * SidebarTabChoiceLayout.RowGap);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var cellWidth = SidebarTabChoiceLayout.CellWidth(finalSize.Width, _columns);
        var top = 0d;
        for (var row = 0; row < _rowHeights.Length; row++)
        {
            for (var column = 0; column < _columns; column++)
            {
                var index = row * _columns + column;
                if (index >= Children.Count) break;
                var left = column * (cellWidth + SidebarTabChoiceLayout.ColumnGap);
                Children[index].Arrange(new Rect(left, top, cellWidth, _rowHeights[row]));
            }
            top += _rowHeights[row] + SidebarTabChoiceLayout.RowGap;
        }

        return finalSize;
    }
}
