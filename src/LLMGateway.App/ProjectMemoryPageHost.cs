using LLMGateway.Core.Inspirations;
using LLMGateway.Core.ProjectContext;
using LLMGateway.Infrastructure.ProjectContext;
using LLMGateway.Server.ProjectContext;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;

namespace LLMGateway.App;

internal interface IProjectMemoryPageHost
{
    bool IsAvailable { get; }
    Task<ProjectMemoryProjectsResult> ListProjectsAsync(CancellationToken cancellationToken);
    Task<ProjectMemoryProjectResult> CreateProjectAsync(string name, string rootPath, string? inspirationProjectId, CancellationToken cancellationToken);
    Task<ProjectMemoryWorkspacesResult> ListWorkspacesAsync(string projectId, CancellationToken cancellationToken);
    Task<ProjectMemoryListResult> ListMemoriesAsync(string projectId, string? workspaceId, string? query, bool includeWorkspaceMemories, int limit, CancellationToken cancellationToken);
    Task<ProjectMemoryStoreResult> StoreMemoryAsync(string projectId, string content, string scope, string? workspaceId, string[] tags, CancellationToken cancellationToken);
    Task<ProjectMemoryForgetResult> ForgetMemoryAsync(string projectId, string memoryId, CancellationToken cancellationToken);

    Task<ProjectCatalogListResult> ListCatalogProjectsAsync(CancellationToken cancellationToken)
        => Task.FromResult(ProjectCatalogListResult.Ok([]));

    async Task<ProjectCatalogCreateUiResult> CreateCatalogProjectAsync(
        string name,
        IReadOnlyList<string> folderPaths,
        CancellationToken cancellationToken)
    {
        if (folderPaths.Count == 0)
            return ProjectCatalogCreateUiResult.Failed("创建项目至少需要绑定一个文件夹。");

        var created = await CreateProjectAsync(name, folderPaths[0], null, cancellationToken).ConfigureAwait(false);
        return created.Success && created.Project is not null
            ? ProjectCatalogCreateUiResult.Ok(created.Project.Id)
            : ProjectCatalogCreateUiResult.Failed(created.Error ?? "创建项目失败。");
    }

    Task<ProjectCatalogUpdateUiResult> UpdateCatalogProjectAsync(
        string projectId,
        long expectedRevision,
        string name,
        IReadOnlyList<ProjectFolderEdit> folders,
        CancellationToken cancellationToken)
        => Task.FromResult(ProjectCatalogUpdateUiResult.Failed("当前宿主不支持编辑项目。"));

    Task<ProjectCatalogArchiveUiResult> ArchiveCatalogProjectAsync(
        string projectId,
        CancellationToken cancellationToken)
        => Task.FromResult(ProjectCatalogArchiveUiResult.Failed("当前宿主不支持归档项目。"));
}

internal interface IProjectMemoryGatewayStatus
{
    bool GatewayRunning { get; }
    event Action? GatewayStatusChanged;
}

internal interface IEmbeddedGatewayServicesProvider
{
    IServiceProvider? GetEmbeddedGatewayServices();
}

internal interface IProjectMemoryWindowHost
{
    Task NotifySidebarProjectsChangedAsync(
        string? archivedProjectId = null,
        IReadOnlyList<string>? archivedItemIds = null)
        => Task.CompletedTask;
}

internal sealed class EmbeddedGatewayProjectMemoryHost : IProjectMemoryPageHost
{
    private static IServiceProvider? Services =>
        (Application.Current as IEmbeddedGatewayServicesProvider)?.GetEmbeddedGatewayServices();

    public bool IsAvailable => Services is not null;

    public async Task<ProjectMemoryProjectsResult> ListProjectsAsync(CancellationToken cancellationToken)
    {
        try
        {
            var services = Services;
            if (services is null) return ProjectMemoryProjectsResult.Unavailable();
            var service = services.GetRequiredService<ProjectMemoryManagementService>();
            var (projects, _, error) = await service.ListProjectsAsync(cancellationToken).ConfigureAwait(false);
            return error is null
                ? ProjectMemoryProjectsResult.Ok(projects)
                : ProjectMemoryProjectsResult.Failed(error.Message);
        }
        catch (Exception exception)
        {
            return ProjectMemoryProjectsResult.Failed(exception.Message);
        }
    }

    public async Task<ProjectCatalogListResult> ListCatalogProjectsAsync(CancellationToken cancellationToken)
    {
        try
        {
            var services = Services;
            if (services is null) return ProjectCatalogListResult.Unavailable();
            var repository = services.GetRequiredService<IInspirationProjectRepository>();
            var projects = await repository.ListAsync(cancellationToken).ConfigureAwait(false);
            return ProjectCatalogListResult.Ok(projects);
        }
        catch (Exception exception)
        {
            return ProjectCatalogListResult.Failed(exception.Message);
        }
    }

    public async Task<ProjectCatalogCreateUiResult> CreateCatalogProjectAsync(
        string name,
        IReadOnlyList<string> folderPaths,
        CancellationToken cancellationToken)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(name))
                return ProjectCatalogCreateUiResult.Failed("请输入项目名称。");
            if (folderPaths is null || folderPaths.Count == 0)
                return ProjectCatalogCreateUiResult.Failed("创建项目至少需要绑定一个文件夹。");

            var normalizedPaths = new List<string>(folderPaths.Count);
            foreach (var rawPath in folderPaths)
            {
                if (string.IsNullOrWhiteSpace(rawPath) || !Path.IsPathFullyQualified(rawPath.Trim()))
                    return ProjectCatalogCreateUiResult.Failed("请选择有效的本地工作区文件夹。");
                var fullPath = Path.GetFullPath(rawPath.Trim());
                if (!Directory.Exists(fullPath))
                    return ProjectCatalogCreateUiResult.Failed("找不到文件夹：" + fullPath);
                var probe = ProjectPathPolicy.ResolveForEnumeration(fullPath, string.Empty);
                if (!probe.Allowed)
                    return ProjectCatalogCreateUiResult.Failed(probe.Message ?? "无法使用该工作区文件夹：" + fullPath);
                normalizedPaths.Add(fullPath);
            }

            var services = Services;
            if (services is null) return ProjectCatalogCreateUiResult.Unavailable();
            var synchronizer = services.GetRequiredService<ProjectCatalogSynchronizer>();
            var created = await synchronizer.CreateProjectAsync(
                name.Trim(),
                normalizedPaths,
                Environment.MachineName,
                cancellationToken).ConfigureAwait(false);
            return ProjectCatalogCreateUiResult.Ok(created.InspirationProjectId);
        }
        catch (ProjectCatalogConflictException exception)
        {
            return ProjectCatalogCreateUiResult.Conflict(FormatCatalogError(exception.Message));
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or DirectoryNotFoundException)
        {
            return ProjectCatalogCreateUiResult.Failed(FormatCatalogError(exception.Message));
        }
        catch (Exception exception)
        {
            return ProjectCatalogCreateUiResult.Failed(exception.Message);
        }
    }

    public async Task<ProjectCatalogUpdateUiResult> UpdateCatalogProjectAsync(
        string projectId,
        long expectedRevision,
        string name,
        IReadOnlyList<ProjectFolderEdit> folders,
        CancellationToken cancellationToken)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(projectId))
                return ProjectCatalogUpdateUiResult.Failed("找不到要编辑的项目。");
            if (expectedRevision < 1)
                return ProjectCatalogUpdateUiResult.Conflict("项目版本无效，请刷新后重试。");
            if (string.IsNullOrWhiteSpace(name))
                return ProjectCatalogUpdateUiResult.Failed("项目名称不能为空。");

            var services = Services;
            if (services is null) return ProjectCatalogUpdateUiResult.Unavailable();
            var synchronizer = services.GetRequiredService<ProjectCatalogSynchronizer>();
            var updated = await synchronizer.UpdateProjectAsync(
                projectId,
                expectedRevision,
                name.Trim(),
                folders ?? [],
                Environment.MachineName,
                cancellationToken).ConfigureAwait(false);
            return ProjectCatalogUpdateUiResult.Ok(updated);
        }
        catch (ProjectCatalogConflictException exception)
        {
            return ProjectCatalogUpdateUiResult.Conflict(FormatCatalogError(exception.Message));
        }
        catch (KeyNotFoundException)
        {
            return ProjectCatalogUpdateUiResult.Conflict("找不到该项目，可能已被其他操作归档。已刷新列表。");
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or DirectoryNotFoundException)
        {
            return ProjectCatalogUpdateUiResult.Failed(FormatCatalogError(exception.Message));
        }
        catch (Exception exception)
        {
            return ProjectCatalogUpdateUiResult.Failed(exception.Message);
        }
    }

    public async Task<ProjectCatalogArchiveUiResult> ArchiveCatalogProjectAsync(
        string projectId,
        CancellationToken cancellationToken)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(projectId))
                return ProjectCatalogArchiveUiResult.Failed("找不到要归档的项目。");

            var services = Services;
            if (services is null) return ProjectCatalogArchiveUiResult.Unavailable();
            var synchronizer = services.GetRequiredService<ProjectCatalogSynchronizer>();
            var deletion = await synchronizer.DeleteSidebarProjectAsync(projectId, cancellationToken).ConfigureAwait(false);
            if (!deletion.ProjectDeleted)
                return ProjectCatalogArchiveUiResult.Failed("找不到该项目，可能已被归档。");
            return ProjectCatalogArchiveUiResult.Ok(deletion.ProjectDeleted, deletion.ArchivedItemIds);
        }
        catch (Exception exception)
        {
            return ProjectCatalogArchiveUiResult.Failed(exception.Message);
        }
    }

    public async Task<ProjectMemoryProjectResult> CreateProjectAsync(
        string name,
        string rootPath,
        string? inspirationProjectId,
        CancellationToken cancellationToken)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(name))
                return ProjectMemoryProjectResult.Failed("请输入项目名称。");
            if (string.IsNullOrWhiteSpace(rootPath))
                return ProjectMemoryProjectResult.Failed("请选择一个工作区目录。");
            rootPath = Path.GetFullPath(rootPath.Trim());
            if (!Directory.Exists(rootPath))
                return ProjectMemoryProjectResult.Failed("找不到该工作区目录，或没有访问权限。");
            var probe = ProjectPathPolicy.ResolveForEnumeration(rootPath, string.Empty);
            if (!probe.Allowed)
                return ProjectMemoryProjectResult.Failed(probe.Message ?? "无法使用该工作区目录。");

            var services = Services;
            if (services is null) return ProjectMemoryProjectResult.Unavailable();
            var service = services.GetRequiredService<ProjectMemoryManagementService>();
            var sidebarProject = string.IsNullOrWhiteSpace(inspirationProjectId)
                ? null
                : (await services.GetRequiredService<IInspirationProjectRepository>()
                    .ListAsync(cancellationToken).ConfigureAwait(false))
                    .FirstOrDefault(project => string.Equals(project.Id, inspirationProjectId, StringComparison.Ordinal));
            if (!string.IsNullOrWhiteSpace(inspirationProjectId) && sidebarProject is null)
                return ProjectMemoryProjectResult.Failed("找不到对应的侧边栏项目，无法创建项目记忆。");
            var (project, workstream, error) = await service.CreateProjectAsync(
                name, rootPath, Environment.MachineName, sidebarProject?.Id, cancellationToken).ConfigureAwait(false);
            return error is null && project is not null && workstream is not null
                ? ProjectMemoryProjectResult.Ok(project, workstream)
                : ProjectMemoryProjectResult.Failed(error?.Message ?? "创建项目失败。");
        }
        catch (Exception exception)
        {
            return ProjectMemoryProjectResult.Failed(exception.Message);
        }
    }

    public async Task<ProjectMemoryWorkspacesResult> ListWorkspacesAsync(string projectId, CancellationToken cancellationToken)
    {
        try
        {
            var services = Services;
            if (services is null) return ProjectMemoryWorkspacesResult.Unavailable();
            var repository = services.GetRequiredService<IProjectContextRepository>();
            return ProjectMemoryWorkspacesResult.Ok(await repository.ListWorkspacesAsync(projectId, cancellationToken).ConfigureAwait(false));
        }
        catch (Exception exception)
        {
            return ProjectMemoryWorkspacesResult.Failed(exception.Message);
        }
    }

    public async Task<ProjectMemoryListResult> ListMemoriesAsync(string projectId, string? workspaceId, string? query, bool includeWorkspaceMemories, int limit, CancellationToken cancellationToken)
    {
        try
        {
            var services = Services;
            if (services is null) return ProjectMemoryListResult.Unavailable();
            var service = services.GetRequiredService<ProjectMemoryManagementService>();
            var (response, error) = await service.ListMemoriesAsync(projectId, workspaceId, query, includeWorkspaceMemories, limit, cancellationToken).ConfigureAwait(false);
            return error is null && response is not null
                ? ProjectMemoryListResult.Ok(response.Memories)
                : ProjectMemoryListResult.Failed(error?.Message ?? "读取项目记忆失败。");
        }
        catch (Exception exception)
        {
            return ProjectMemoryListResult.Failed(exception.Message);
        }
    }

    public async Task<ProjectMemoryStoreResult> StoreMemoryAsync(string projectId, string content, string scope, string? workspaceId, string[] tags, CancellationToken cancellationToken)
    {
        try
        {
            var services = Services;
            if (services is null) return ProjectMemoryStoreResult.Unavailable();
            var service = services.GetRequiredService<ProjectMemoryManagementService>();
            var (response, error) = await service.StoreMemoryAsync(projectId, content, scope, workspaceId, tags, cancellationToken).ConfigureAwait(false);
            return error is null && response is not null
                ? ProjectMemoryStoreResult.Ok(response.Warning)
                : ProjectMemoryStoreResult.Failed(error?.Message ?? "保存项目记忆失败。");
        }
        catch (Exception exception)
        {
            return ProjectMemoryStoreResult.Failed(exception.Message);
        }
    }

    public async Task<ProjectMemoryForgetResult> ForgetMemoryAsync(string projectId, string memoryId, CancellationToken cancellationToken)
    {
        try
        {
            var services = Services;
            if (services is null) return ProjectMemoryForgetResult.Unavailable();
            var service = services.GetRequiredService<ProjectMemoryManagementService>();
            var (forgotten, error) = await service.ForgetMemoryAsync(projectId, memoryId, cancellationToken).ConfigureAwait(false);
            return error is null && forgotten
                ? ProjectMemoryForgetResult.Ok()
                : ProjectMemoryForgetResult.Failed(error?.Message ?? "归档项目记忆失败。");
        }
        catch (Exception exception)
        {
            return ProjectMemoryForgetResult.Failed(exception.Message);
        }
    }

    private static string FormatCatalogError(string message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return "项目目录操作失败，请刷新后重试。";
        if (message.Contains("changed; reload", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("does not belong to this project", StringComparison.OrdinalIgnoreCase))
            return "该项目已在其他位置被修改或文件夹绑定已变化，已自动刷新，请确认后重试。";
        if (message.Contains("already registered", StringComparison.OrdinalIgnoreCase))
            return "所选文件夹已绑定到其他项目，同一本地文件夹不能同时绑定多个项目。";
        if (message.Contains("was removed", StringComparison.OrdinalIgnoreCase))
            return "该项目已被归档，无法继续编辑。";
        if (message.Contains("does not exist", StringComparison.OrdinalIgnoreCase))
            return "所选文件夹不存在或无法访问。";
        return message;
    }
}

internal sealed record ProjectMemoryProjectsResult(bool Success, IReadOnlyList<ContextProject> Projects, string? Error)
{
    public static ProjectMemoryProjectsResult Ok(IReadOnlyList<ContextProject> projects) => new(true, projects, null);
    public static ProjectMemoryProjectsResult Failed(string error) => new(false, Array.Empty<ContextProject>(), error);
    public static ProjectMemoryProjectsResult Unavailable() => Failed("网关未运行，请先启动网关。");
}

internal sealed record ProjectCatalogListResult(bool Success, IReadOnlyList<InspirationProject> Projects, string? Error)
{
    public static ProjectCatalogListResult Ok(IReadOnlyList<InspirationProject> projects) => new(true, projects, null);
    public static ProjectCatalogListResult Failed(string error) => new(false, Array.Empty<InspirationProject>(), error);
    public static ProjectCatalogListResult Unavailable() => Failed("网关未运行，请先启动网关。");
}

internal sealed record ProjectCatalogCreateUiResult(bool Success, string? ProjectId, string? Error, bool IsConflict = false)
{
    public static ProjectCatalogCreateUiResult Ok(string projectId) => new(true, projectId, null);
    public static ProjectCatalogCreateUiResult Failed(string error) => new(false, null, error);
    public static ProjectCatalogCreateUiResult Conflict(string error) => new(false, null, error, IsConflict: true);
    public static ProjectCatalogCreateUiResult Unavailable() => Failed("网关未运行，请先启动网关。");
}

internal sealed record ProjectCatalogUpdateUiResult(bool Success, InspirationProject? Project, string? Error, bool IsConflict = false)
{
    public static ProjectCatalogUpdateUiResult Ok(InspirationProject project) => new(true, project, null);
    public static ProjectCatalogUpdateUiResult Failed(string error) => new(false, null, error);
    public static ProjectCatalogUpdateUiResult Conflict(string error) => new(false, null, error, IsConflict: true);
    public static ProjectCatalogUpdateUiResult Unavailable() => Failed("网关未运行，请先启动网关。");
}

internal sealed record ProjectCatalogArchiveUiResult(bool Success, bool ProjectDeleted, IReadOnlyList<string> ArchivedItemIds, string? Error)
{
    public static ProjectCatalogArchiveUiResult Ok(bool deleted, IReadOnlyList<string> archivedItemIds)
        => new(true, deleted, archivedItemIds, null);
    public static ProjectCatalogArchiveUiResult Failed(string error) => new(false, false, Array.Empty<string>(), error);
    public static ProjectCatalogArchiveUiResult Unavailable() => Failed("网关未运行，请先启动网关。");
}

internal sealed record ProjectMemoryProjectResult(bool Success, ContextProject? Project, ContextWorkstream? Workstream, string? Error)
{
    public static ProjectMemoryProjectResult Ok(ContextProject project, ContextWorkstream workstream) => new(true, project, workstream, null);
    public static ProjectMemoryProjectResult Failed(string error) => new(false, null, null, error);
    public static ProjectMemoryProjectResult Unavailable() => Failed("网关未运行，请先启动网关。");
}

internal sealed record ProjectMemoryWorkspacesResult(bool Success, IReadOnlyList<ContextWorkspace> Workspaces, string? Error)
{
    public static ProjectMemoryWorkspacesResult Ok(IReadOnlyList<ContextWorkspace> workspaces) => new(true, workspaces, null);
    public static ProjectMemoryWorkspacesResult Failed(string error) => new(false, Array.Empty<ContextWorkspace>(), error);
    public static ProjectMemoryWorkspacesResult Unavailable() => Failed("网关未运行，请先启动网关。");
}

internal sealed record ProjectMemoryListResult(bool Success, IReadOnlyList<ContextMemoryItem> Memories, string? Error)
{
    public static ProjectMemoryListResult Ok(IReadOnlyList<ContextMemoryItem> memories) => new(true, memories, null);
    public static ProjectMemoryListResult Failed(string error) => new(false, Array.Empty<ContextMemoryItem>(), error);
    public static ProjectMemoryListResult Unavailable() => Failed("网关未运行，请先启动网关。");
}

internal sealed record ProjectMemoryStoreResult(bool Success, string? Warning, string? Error)
{
    public static ProjectMemoryStoreResult Ok(string? warning) => new(true, warning, null);
    public static ProjectMemoryStoreResult Failed(string error) => new(false, null, error);
    public static ProjectMemoryStoreResult Unavailable() => Failed("网关未运行，请先启动网关。");
}

internal sealed record ProjectMemoryForgetResult(bool Success, string? Error)
{
    public static ProjectMemoryForgetResult Ok() => new(true, null);
    public static ProjectMemoryForgetResult Failed(string error) => new(false, error);
    public static ProjectMemoryForgetResult Unavailable() => Failed("网关未运行，请先启动网关。");
}
