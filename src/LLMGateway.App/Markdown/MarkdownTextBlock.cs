using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LLMGateway.App.Markdown;

/// <summary>A bindable control that renders safe Markdown into a native RichTextBlock.</summary>
public sealed class MarkdownTextBlock : UserControl
{
    public static readonly DependencyProperty MarkdownProperty = DependencyProperty.Register(
        nameof(Markdown),
        typeof(string),
        typeof(MarkdownTextBlock),
        new PropertyMetadata(null, OnRenderPropertyChanged));

    public static readonly DependencyProperty IsMarkdownEnabledProperty = DependencyProperty.Register(
        nameof(IsMarkdownEnabled),
        typeof(bool),
        typeof(MarkdownTextBlock),
        new PropertyMetadata(true, OnRenderPropertyChanged));

    public static readonly DependencyProperty CopyOriginalTextProperty = DependencyProperty.Register(
        nameof(CopyOriginalText),
        typeof(string),
        typeof(MarkdownTextBlock),
        new PropertyMetadata("复制原文", OnRenderPropertyChanged));

    public static readonly DependencyProperty EmptyTextProperty = DependencyProperty.Register(
        nameof(EmptyText),
        typeof(string),
        typeof(MarkdownTextBlock),
        new PropertyMetadata(string.Empty, OnRenderPropertyChanged));

    public MarkdownTextBlock()
    {
        TextContent = new RichTextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        Content = TextContent;
    }

    internal RichTextBlock TextContent { get; }

    public string? Markdown
    {
        get => (string?)GetValue(MarkdownProperty);
        set => SetValue(MarkdownProperty, value);
    }

    public bool IsMarkdownEnabled
    {
        get => (bool)GetValue(IsMarkdownEnabledProperty);
        set => SetValue(IsMarkdownEnabledProperty, value);
    }

    public string CopyOriginalText
    {
        get => (string)GetValue(CopyOriginalTextProperty);
        set => SetValue(CopyOriginalTextProperty, value);
    }

    public string EmptyText
    {
        get => (string)GetValue(EmptyTextProperty);
        set => SetValue(EmptyTextProperty, value);
    }

    private static void OnRenderPropertyChanged(DependencyObject dependencyObject, DependencyPropertyChangedEventArgs args)
    {
        if (dependencyObject is MarkdownTextBlock markdownTextBlock)
        {
            markdownTextBlock.Render();
        }
    }

    private void Render()
    {
        if (IsMarkdownEnabled)
        {
            ReviewMarkdownRenderer.Render(TextContent, Markdown, CopyOriginalText, EmptyText);
        }
        else
        {
            ReviewMarkdownRenderer.RenderPlainText(TextContent, Markdown, CopyOriginalText, EmptyText);
        }
    }
}
