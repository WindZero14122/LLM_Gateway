using LLMGateway.Core.ProjectContext;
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

    public async Task<ProjectMemoryProjectResult> CreateProjectAsync(
        string name,
        string rootPath,
        string? inspirationProjectId,
        CancellationToken cancellationToken)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(name))
                return ProjectMemoryProjectResult.Failed("项目名称不能为空。");
            if (string.IsNullOrWhiteSpace(rootPath))
                return ProjectMemoryProjectResult.Failed("请选择一个工作区目录。");
            rootPath = Path.GetFullPath(rootPath.Trim());
            if (!Directory.Exists(rootPath))
                return ProjectMemoryProjectResult.Failed("工作区目录不存在或不可访问。");
            var probe = ProjectPathPolicy.ResolveForEnumeration(rootPath, string.Empty);
            if (!probe.Allowed)
                return ProjectMemoryProjectResult.Failed(probe.Message ?? "工作区目录不安全。");

            var services = Services;
            if (services is null) return ProjectMemoryProjectResult.Unavailable();
            var service = services.GetRequiredService<ProjectMemoryManagementService>();
            var sidebarProject = string.IsNullOrWhiteSpace(inspirationProjectId)
                ? null
                : (await services.GetRequiredService<LLMGateway.Core.Inspirations.IInspirationProjectRepository>()
                    .ListAsync(cancellationToken).ConfigureAwait(false))
                    .FirstOrDefault(project => string.Equals(project.Id, inspirationProjectId, StringComparison.Ordinal));
            if (!string.IsNullOrWhiteSpace(inspirationProjectId) && sidebarProject is null)
                return ProjectMemoryProjectResult.Failed("侧边栏项目已不存在，无法创建对应的项目记忆。");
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
}

internal sealed record ProjectMemoryProjectsResult(bool Success, IReadOnlyList<ContextProject> Projects, string? Error)
{
    public static ProjectMemoryProjectsResult Ok(IReadOnlyList<ContextProject> projects) => new(true, projects, null);
    public static ProjectMemoryProjectsResult Failed(string error) => new(false, Array.Empty<ContextProject>(), error);
    public static ProjectMemoryProjectsResult Unavailable() => Failed("网关未运行，无法访问项目记忆。");
}

internal sealed record ProjectMemoryProjectResult(bool Success, ContextProject? Project, ContextWorkstream? Workstream, string? Error)
{
    public static ProjectMemoryProjectResult Ok(ContextProject project, ContextWorkstream workstream) => new(true, project, workstream, null);
    public static ProjectMemoryProjectResult Failed(string error) => new(false, null, null, error);
    public static ProjectMemoryProjectResult Unavailable() => Failed("网关未运行，无法访问项目记忆。");
}

internal sealed record ProjectMemoryWorkspacesResult(bool Success, IReadOnlyList<ContextWorkspace> Workspaces, string? Error)
{
    public static ProjectMemoryWorkspacesResult Ok(IReadOnlyList<ContextWorkspace> workspaces) => new(true, workspaces, null);
    public static ProjectMemoryWorkspacesResult Failed(string error) => new(false, Array.Empty<ContextWorkspace>(), error);
    public static ProjectMemoryWorkspacesResult Unavailable() => Failed("网关未运行，无法访问项目记忆。");
}

internal sealed record ProjectMemoryListResult(bool Success, IReadOnlyList<ContextMemoryItem> Memories, string? Error)
{
    public static ProjectMemoryListResult Ok(IReadOnlyList<ContextMemoryItem> memories) => new(true, memories, null);
    public static ProjectMemoryListResult Failed(string error) => new(false, Array.Empty<ContextMemoryItem>(), error);
    public static ProjectMemoryListResult Unavailable() => Failed("网关未运行，无法访问项目记忆。");
}

internal sealed record ProjectMemoryStoreResult(bool Success, string? Warning, string? Error)
{
    public static ProjectMemoryStoreResult Ok(string? warning) => new(true, warning, null);
    public static ProjectMemoryStoreResult Failed(string error) => new(false, null, error);
    public static ProjectMemoryStoreResult Unavailable() => Failed("网关未运行，无法访问项目记忆。");
}

internal sealed record ProjectMemoryForgetResult(bool Success, string? Error)
{
    public static ProjectMemoryForgetResult Ok() => new(true, null);
    public static ProjectMemoryForgetResult Failed(string error) => new(false, error);
    public static ProjectMemoryForgetResult Unavailable() => Failed("网关未运行，无法访问项目记忆。");
}
