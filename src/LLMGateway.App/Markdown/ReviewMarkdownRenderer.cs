using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.UI;
using Windows.UI.Text;
using FontWeights = Microsoft.UI.Text.FontWeights;

namespace LLMGateway.App.Markdown;

/// <summary>Renders parsed Markdown as native, selectable WinUI text, never HTML/XAML.</summary>
public static class ReviewMarkdownRenderer
{
    public static void Render(
        RichTextBlock target,
        string? markdown,
        string copyOriginalText = "复制原文",
        string emptyText = "",
        bool subduedSeparators = false,
        string? copySourceText = null)
        => RenderDocument(
            target,
            ReviewMarkdownDocument.Parse(markdown),
            copyOriginalText,
            emptyText ?? string.Empty,
            subduedSeparators,
            copySourceText);

    public static void RenderPlainText(
        RichTextBlock target,
        string? text,
        string copyOriginalText = "复制原文",
        string emptyText = "")
    {
        target.Blocks.Clear();
        var source = text ?? string.Empty;
        var paragraph = new Paragraph();
        paragraph.Inlines.Add(new Run { Text = source.Length == 0 ? emptyText ?? string.Empty : source });
        target.Blocks.Add(paragraph);
        ConfigureCopyMenu(target, source, copyOriginalText);
    }

    private static void RenderDocument(
        RichTextBlock target,
        ReviewMarkdownDocument document,
        string copyOriginalText,
        string emptyText,
        bool subduedSeparators,
        string? copySourceText)
    {
        target.Blocks.Clear();
        if (document.Paragraphs.Count == 0 && emptyText.Length > 0)
        {
            var empty = new Paragraph();
            empty.Inlines.Add(new Run { Text = emptyText });
            target.Blocks.Add(empty);
        }

        for (var index = 0; index < document.Paragraphs.Count; index++)
        {
            var source = document.Paragraphs[index];
            var paragraph = new Paragraph
            {
                Margin = new Thickness(Math.Min(source.Indent, 32) * 18, 0, 0, source.Marker is null ? 10 : 6)
            };
            if (source.Kind == ReviewMarkdownParagraphKind.Heading)
            {
                paragraph.FontWeight = FontWeights.SemiBold;
                paragraph.FontSize = source.HeadingLevel switch { 1 => 23, 2 => 20, _ => 17 };
                paragraph.Margin = new Thickness(Math.Min(source.Indent, 32) * 18, index == 0 ? 0 : 8, 0, 8);
            }
            else if (source.Kind == ReviewMarkdownParagraphKind.Code)
            {
                paragraph.FontFamily = new FontFamily("Consolas");
                paragraph.FontSize = 13;
                paragraph.Margin = new Thickness(8 + Math.Min(source.Indent, 32) * 18, 4, 0, 12);
            }
            else if (source.Kind == ReviewMarkdownParagraphKind.Quote)
            {
                paragraph.Margin = new Thickness(12 + Math.Min(source.Indent, 32) * 18, 2, 0, 10);
                paragraph.FontStyle = FontStyle.Italic;
            }
            else if (source.Kind == ReviewMarkdownParagraphKind.Separator)
            {
                if (subduedSeparators) paragraph.Margin = new Thickness(0, 2, 0, 10);
                var separator = new Run
                {
                    Text = new string('─', subduedSeparators ? 96 : 16),
                    FontWeight = FontWeights.Light,
                    FontSize = subduedSeparators ? 12 : 14
                };
                if (subduedSeparators)
                    separator.Foreground = new SolidColorBrush(Color.FromArgb(38, 255, 255, 255));
                paragraph.Inlines.Add(separator);
                target.Blocks.Add(paragraph);
                continue;
            }

            if (!string.IsNullOrEmpty(source.Marker))
            {
                paragraph.Inlines.Add(new Run { Text = source.Marker + "  " });
            }
            foreach (var span in source.Spans)
            {
                var run = new Run { Text = span.Text };
                if (span.Bold) run.FontWeight = FontWeights.Bold;
                if (span.Italic) run.FontStyle = FontStyle.Italic;
                if (span.Code)
                {
                    run.FontFamily = new FontFamily("Consolas");
                    run.FontSize = 13;
                }
                if (span.Strikethrough) run.TextDecorations = TextDecorations.Strikethrough;

                // The parser allows only explicit HTTP(S) links. NavigateUri is activated
                // by a user click; constructing a Hyperlink does not fetch its destination.
                if (span.Link is { } uri && uri.IsAbsoluteUri &&
                    uri.Scheme is "http" or "https" && string.IsNullOrEmpty(uri.UserInfo))
                {
                    var hyperlink = new Hyperlink { NavigateUri = uri };
                    hyperlink.Inlines.Add(run);
                    paragraph.Inlines.Add(hyperlink);
                }
                else
                {
                    paragraph.Inlines.Add(run);
                }
            }
            target.Blocks.Add(paragraph);
        }
        ConfigureCopyMenu(target, copySourceText ?? document.Source, copyOriginalText);
    }

    private static void ConfigureCopyMenu(RichTextBlock target, string source, string copyOriginalText)
    {
        target.IsTextSelectionEnabled = true;
        var selected = new MenuFlyoutItem { Text = "复制选中文本" };
        selected.Click += (_, _) => CopyText(target.SelectedText);
        var original = new MenuFlyoutItem
        {
            Text = string.IsNullOrWhiteSpace(copyOriginalText) ? "复制原文" : copyOriginalText,
            IsEnabled = source.Length > 0
        };
        original.Click += (_, _) => CopyText(source);
        var menu = new MenuFlyout();
        menu.Items.Add(selected);
        menu.Items.Add(original);
        menu.Opening += (_, _) => selected.IsEnabled = !string.IsNullOrEmpty(target.SelectedText);
        target.ContextFlyout = menu;
    }

    private static void CopyText(string? text)
    {
        if (string.IsNullOrEmpty(text)) return;
        try
        {
            var package = new DataPackage();
            package.SetText(text);
            Clipboard.SetContent(package);
            Clipboard.Flush();
        }
        catch (Exception)
        {
            // Clipboard contention must not break the read-only review viewer.
        }
    }
}
