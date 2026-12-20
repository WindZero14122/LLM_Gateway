namespace LLMGateway.App.Controls;

internal static class SidebarTabChoiceLayout
{
    internal const double MinimumColumnWidth = 172;
    internal const double ColumnGap = 16;
    internal const double RowGap = 6;

    internal static (int Columns, double Width) Fit(double availableWidth, double widestChild, int count)
    {
        var desiredWidth = Math.Max(MinimumColumnWidth, widestChild);
        var width = double.IsFinite(availableWidth) ? Math.Max(0, availableWidth) : desiredWidth;
        var fitted = Math.Floor((width + ColumnGap) / (desiredWidth + ColumnGap));
        return (Math.Max(1, (int)Math.Min(count, fitted)), width);
    }

    internal static double CellWidth(double width, int columns)
        => Math.Max(0, width - (columns - 1) * ColumnGap) / columns;
}
