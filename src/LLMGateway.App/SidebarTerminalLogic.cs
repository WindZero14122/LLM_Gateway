namespace LLMGateway.App;

internal enum SidebarTerminalAttention { None, Running, Succeeded, Failed }

internal sealed class SidebarTerminalActivity
{
    internal static bool ShouldSwitchProject(bool directSwitch, bool hasContent) => directSwitch || !hasContent;

    internal bool HasExecuted { get; private set; }
    internal SidebarTerminalAttention Attention { get; private set; }

    internal void Begin()
    {
        HasExecuted = true;
        Attention = SidebarTerminalAttention.Running;
    }

    internal void Complete(bool succeeded)
    {
        if (Attention == SidebarTerminalAttention.Running)
            Attention = succeeded ? SidebarTerminalAttention.Succeeded : SidebarTerminalAttention.Failed;
    }

    internal void MarkViewed()
    {
        if (Attention is SidebarTerminalAttention.Succeeded or SidebarTerminalAttention.Failed)
            Attention = SidebarTerminalAttention.None;
    }
}

internal enum SidebarTerminalDiagnosticKind { None, Warning, Error }

internal static class SidebarTerminalDiagnostics
{
    private static readonly System.Text.RegularExpressions.Regex Prefix = new(
        @"^(?:\[\s*(?<level>warning|warn|error|err|fatal|警告|错误)\s*\]|(?<level>warning|warn|error|err|fatal|警告|错误|Write-Error|ParserError)\s*[:：]|(?:npm\s+)(?<level>warn|err!?|error)\s|.*?(?:\)|\s):\s*(?<level>warning|error)\s+(?:[A-Z]+\d+\b|[^:]+:))",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant |
        System.Text.RegularExpressions.RegexOptions.NonBacktracking);

    internal static SidebarTerminalDiagnosticKind Classify(string line)
    {
        if (line.StartsWith("PS ", StringComparison.Ordinal) && line.Contains('>'))
            return SidebarTerminalDiagnosticKind.None;
        var match = Prefix.Match(line.TrimStart());
        if (!match.Success) return SidebarTerminalDiagnosticKind.None;
        return match.Groups["level"].Value.ToUpperInvariant() is "WARN" or "WARNING" or "警告"
            ? SidebarTerminalDiagnosticKind.Warning : SidebarTerminalDiagnosticKind.Error;
    }
}

public enum SidebarTerminalShortcutAction
{
    None,
    CopySelection,
    CancelInput,
    Paste,
    SelectAll,
    ZoomIn,
    ZoomOut,
    ResetZoom,
    ScrollUpLine,
    ScrollDownLine,
    ScrollUpPage,
    ScrollDownPage,
    ScrollToTop,
    ScrollToBottom,
    ClearScreen,
    HistoryPrevious,
    HistoryNext,
    MoveToInputStart,
    ClearInput
}

internal static class SidebarTerminalLogic
{
    // WinUI's multiline TextBox stores each displayed line break as one CR.
    internal static string NormalizeDisplayLineEndings(string text) => text.Replace("\r\n", "\r").Replace('\n', '\r');

    public const double DefaultFontSizeDip = 14.0;
    public const double MinFontSizeDip = 10.0;
    public const double MaxFontSizeDip = 28.0;
    public const double FontSizeStepDip = 1.0;
    public const int MaxCommandHistory = 50;

    private const int Key0 = 48;
    private const int KeyA = 65;
    private const int KeyC = 67;
    private const int KeyL = 76;
    private const int KeyV = 86;
    private const int KeyZ = 90;
    private const int KeyNumPad0 = 96;
    private const int KeyAdd = 107;
    private const int KeySubtract = 109;
    private const int KeyOemPlus = 187;
    private const int KeyOemMinus = 189;
    private const int KeyEscape = 27;
    private const int KeyPageUp = 33;
    private const int KeyPageDown = 34;
    private const int KeyEnd = 35;
    private const int KeyHome = 36;
    private const int KeyUp = 38;
    private const int KeyDown = 40;

    public static SidebarTerminalShortcutAction ResolveShortcut(
        int virtualKeyCode,
        bool ctrl,
        bool shift,
        bool alt,
        bool hasSelection,
        bool hasInput,
        bool isInInputLine)
    {
        if (alt)
            return SidebarTerminalShortcutAction.None;

        if (ctrl && shift && virtualKeyCode == KeyZ)
            return SidebarTerminalShortcutAction.None;

        if (ctrl && shift)
        {
            return virtualKeyCode switch
            {
                KeyC => SidebarTerminalShortcutAction.CopySelection,
                KeyV => SidebarTerminalShortcutAction.Paste,
                KeyA => SidebarTerminalShortcutAction.SelectAll,
                KeyUp => SidebarTerminalShortcutAction.ScrollUpLine,
                KeyDown => SidebarTerminalShortcutAction.ScrollDownLine,
                KeyPageUp => SidebarTerminalShortcutAction.ScrollUpPage,
                KeyPageDown => SidebarTerminalShortcutAction.ScrollDownPage,
                KeyHome => SidebarTerminalShortcutAction.ScrollToTop,
                KeyEnd => SidebarTerminalShortcutAction.ScrollToBottom,
                KeyOemPlus or KeyAdd => SidebarTerminalShortcutAction.ZoomIn,
                KeyOemMinus or KeySubtract => SidebarTerminalShortcutAction.ZoomOut,
                _ => SidebarTerminalShortcutAction.None
            };
        }

        if (ctrl)
        {
            return virtualKeyCode switch
            {
                KeyC => hasSelection ? SidebarTerminalShortcutAction.CopySelection : SidebarTerminalShortcutAction.CancelInput,
                KeyV => SidebarTerminalShortcutAction.Paste,
                KeyL => SidebarTerminalShortcutAction.ClearScreen,
                KeyOemPlus or KeyAdd => SidebarTerminalShortcutAction.ZoomIn,
                KeyOemMinus or KeySubtract => SidebarTerminalShortcutAction.ZoomOut,
                Key0 or KeyNumPad0 => SidebarTerminalShortcutAction.ResetZoom,
                _ => SidebarTerminalShortcutAction.None
            };
        }

        if (shift)
            return SidebarTerminalShortcutAction.None;

        return virtualKeyCode switch
        {
            KeyUp when isInInputLine => SidebarTerminalShortcutAction.HistoryPrevious,
            KeyDown when isInInputLine => SidebarTerminalShortcutAction.HistoryNext,
            KeyHome when isInInputLine => SidebarTerminalShortcutAction.MoveToInputStart,
            KeyEscape when hasInput => SidebarTerminalShortcutAction.ClearInput,
            _ => SidebarTerminalShortcutAction.None
        };
    }

    public static double AdjustFontSize(double currentSize, int deltaSteps)
    {
        if (!double.IsFinite(currentSize) || currentSize <= 0)
            currentSize = DefaultFontSizeDip;
        return Math.Clamp(currentSize + deltaSteps * FontSizeStepDip, MinFontSizeDip, MaxFontSizeDip);
    }

    public static string SanitizePasteText(string? raw, int remainingLimit)
    {
        if (string.IsNullOrEmpty(raw) || remainingLimit <= 0)
            return string.Empty;

        var singleLine = raw
            .TrimEnd('\r', '\n')
            .Replace("\r\n", " ", StringComparison.Ordinal)
            .Replace('\r', ' ')
            .Replace('\n', ' ');

        if (singleLine.Length <= remainingLimit)
            return singleLine;

        var cut = remainingLimit;
        if (cut > 0 && char.IsHighSurrogate(singleLine[cut - 1]))
            cut--;
        return singleLine[..cut];
    }
}

internal sealed class SidebarTerminalCommandHistory
{
    private readonly List<string> _entries = [];
    private int _cursor;
    private string _draft = string.Empty;

    public IReadOnlyList<string> Entries => _entries;

    public void Record(string command)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            ResetNavigation();
            return;
        }

        if (_entries.Count == 0 || !string.Equals(_entries[^1], command, StringComparison.Ordinal))
        {
            if (_entries.Count >= SidebarTerminalLogic.MaxCommandHistory)
                _entries.RemoveAt(0);
            _entries.Add(command);
        }

        ResetNavigation();
    }

    public string? NavigatePrevious(string currentInput)
    {
        if (_entries.Count == 0)
            return null;

        if (_cursor == _entries.Count)
            _draft = currentInput;

        if (_cursor > 0)
            _cursor--;

        return _entries[_cursor];
    }

    public string? NavigateNext()
    {
        if (_entries.Count == 0 || _cursor >= _entries.Count)
            return null;

        _cursor++;
        return _cursor == _entries.Count ? _draft : _entries[_cursor];
    }

    public void ResetNavigation()
    {
        _cursor = _entries.Count;
        _draft = string.Empty;
    }
}

internal readonly record struct SidebarTerminalStartupDirectoryResult(
    bool Succeeded,
    string? DirectoryPath,
    string? ErrorMessage);

internal static class SidebarTerminalStartupResolver
{
    public static SidebarTerminalStartupDirectoryResult ResolveStartingDirectory(
        string? primaryFolder,
        string userProfile,
        Func<string, bool>? directoryExists = null)
    {
        var exists = directoryExists ?? Directory.Exists;
        if (ProjectCatalogEditorState.IsUnboundPath(primaryFolder))
        {
            if (!string.IsNullOrWhiteSpace(userProfile) &&
                Path.IsPathFullyQualified(userProfile) &&
                exists(userProfile))
            {
                return new SidebarTerminalStartupDirectoryResult(true, Path.GetFullPath(userProfile), null);
            }

            return new SidebarTerminalStartupDirectoryResult(
                false,
                null,
                "\u9ED8\u8BA4\u7528\u6237\u76EE\u5F55\u4E0D\u53EF\u7528\uFF0C\u8BF7\u68C0\u67E5\u7CFB\u7EDF\u76EE\u5F55\u540E\u91CD\u8BD5\u3002");
        }

        var trimmed = primaryFolder!.Trim();
        if (Path.IsPathFullyQualified(trimmed) && exists(trimmed))
            return new SidebarTerminalStartupDirectoryResult(true, Path.GetFullPath(trimmed), null);

        return new SidebarTerminalStartupDirectoryResult(
            false,
            null,
            $"\u9879\u76EE\u4E3B\u76EE\u5F55\u4E0D\u53EF\u7528\uFF1A{trimmed}\u3002\u8BF7\u5728\u4E3B\u7A97\u53E3\u201C\u9879\u76EE\u201D\u9875\u66F4\u65B0\u7ED1\u5B9A\u6587\u4EF6\u5939\uFF0C\u6216\u70B9\u51FB\u91CD\u8BD5\u3002");
    }
}
