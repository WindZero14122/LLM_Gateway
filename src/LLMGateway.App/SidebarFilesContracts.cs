using System.Security.Cryptography;
using System.Text;

namespace LLMGateway.App;

public sealed record ProjectFileEntry(
    string RelativePath,
    string Name,
    ProjectFileEntryKind Kind,
    long? Length,
    DateTimeOffset? LastWriteTimeUtc,
    string? Status);

public enum ProjectFileEntryKind
{
    Directory,
    File,
    Link,
    Unavailable,
    /// <summary>Synthetic node used by the tree to request another batch.</summary>
    LoadMore
}

public enum ProjectFilePreviewKind
{
    Text,
    Markdown,
    Image,
    Metadata
}

public sealed record ProjectDirectorySnapshot(
    string RelativeDirectory,
    IReadOnlyList<ProjectFileEntry> Entries,
    bool EnumerationTruncated,
    string? Warning);

public sealed record ProjectFilePreview(
    string RelativePath,
    ProjectFilePreviewKind Kind,
    string? Text,
    byte[]? ImageBytes,
    long? Length,
    DateTimeOffset? LastWriteTimeUtc,
    bool Truncated,
    string? Warning);

public sealed record ProjectTextWindow(string Text, long Start, long End, long Length, int ContentStart);

public interface IProjectFileSource
{
    Task<ProjectDirectorySnapshot> ReadDirectoryAsync(
        string rootPath,
        string relativeDirectory,
        CancellationToken cancellationToken);

    Task<ProjectFilePreview> ReadPreviewAsync(
        string rootPath,
        string relativePath,
        CancellationToken cancellationToken);

    Task<ProjectTextWindow> ReadTextWindowAsync(
        string rootPath, ProjectFilePreview preview, long position, bool backwards,
        CancellationToken cancellationToken);
}

public sealed record ProjectScopeSwitchResult(
    bool Succeeded,
    string? Message = null,
    bool RevealInspirationPage = false);

public sealed record ProjectSelectionApplication(
    bool Succeeded,
    string? Message = null,
    bool RevealInspirationPage = false)
{
    public static ProjectSelectionApplication Applied() => new(true);

    public static ProjectSelectionApplication Rejected(string? message, bool revealInspirationPage = false) =>
        new(false, message, revealInspirationPage);
}

public sealed class ProjectSelectionCoordinator
{
    private readonly Func<string, Task<ProjectScopeSwitchResult>> _switchScope;
    private readonly Action<string> _applyScope;
    private readonly Func<string, Task<string?>> _persistSelection;

    public ProjectSelectionCoordinator(
        Func<string, Task<ProjectScopeSwitchResult>> switchScope,
        Action<string> applyScope,
        Func<string, Task<string?>> persistSelection)
    {
        _switchScope = switchScope ?? throw new ArgumentNullException(nameof(switchScope));
        _applyScope = applyScope ?? throw new ArgumentNullException(nameof(applyScope));
        _persistSelection = persistSelection ?? throw new ArgumentNullException(nameof(persistSelection));
    }

    /// <summary>
    /// Applies a project scope in the fixed order required by the sidebar: validate the
    /// switch first, apply the resulting scope everywhere, then persist the selection.
    /// The application step runs only when the scope switch succeeds; a persistence
    /// failure is reported but never rolls back the applied scope.
    /// </summary>
    public async Task<ProjectSelectionApplication> ApplyAsync(string scopeId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scopeId);
        // Stay on the caller's context: the apply/persist callbacks touch UI state.
        var switchResult = await _switchScope(scopeId);
        if (!switchResult.Succeeded)
            return ProjectSelectionApplication.Rejected(switchResult.Message, switchResult.RevealInspirationPage);

        _applyScope(scopeId);

        try
        {
            var persistError = await _persistSelection(scopeId);
            if (!string.IsNullOrWhiteSpace(persistError))
                return new ProjectSelectionApplication(true, persistError);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return new ProjectSelectionApplication(true, "已切换项目，但当前选择未保存：" + exception.Message);
        }

        return ProjectSelectionApplication.Applied();
    }
}

public enum SidebarTab
{
    Inspiration = 0,
    Files = 1,
    Cost = 2,
    Browser = 3,
    Terminal = 4,
    Tasks = 5,
    Git = 6
}

