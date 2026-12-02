using System.Text.Json;
using LLMGateway.Core.ProjectContext;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Infrastructure.ProjectContext;

namespace LLMGateway.ProjectContext.Cli;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            PrintHelp();
            return 0;
        }

        var dataDirs = GatewayDataDirectories.Default;
        var configRepo = new SqliteGatewayConfigurationRepository(dataDirs);
        await configRepo.InitializeAsync().ConfigureAwait(false);

        var repo = new SqliteProjectContextRepository(dataDirs);
        var credService = new ProjectContextCredentialService();

        var command = args[0].ToLowerInvariant();
        try
        {
            return command switch
            {
                "init" => await HandleInitAsync(repo, credService, args[1..]).ConfigureAwait(false),
                "status" => await HandleStatusAsync(repo, args[1..]).ConfigureAwait(false),
                "workspace" => await HandleWorkspaceAsync(repo, args[1..]).ConfigureAwait(false),
                "doc" => await HandleDocAsync(repo, args[1..]).ConfigureAwait(false),
                "credential" or "cred" => await HandleCredentialAsync(repo, credService, args[1..]).ConfigureAwait(false),
                "checkpoint" => await HandleCheckpointAsync(repo, args[1..]).ConfigureAwait(false),
                "memory" => await HandleMemoryAsync(repo, args[1..]).ConfigureAwait(false),
                _ => UnknownCommand(command)
            };
        }
        catch (Exception ex)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.Error.WriteLine($"[Error] {ex.Message}");
            Console.ResetColor();
            return 1;
        }
    }

    private static void PrintHelp()
    {
        Console.WriteLine(@"LLM Gateway - Cross-Harness Project Context Management CLI

Usage:
  project-context <command> [options]

Commands:
  init <name> [--path <dir>] [--workstream <title>]
      Initialize a project, register workspace, auto-index docs, and generate credential.

  status [<projectId> | --path <dir>]
      Show project status, documents, workstream focus, and checkpoints.

  workspace add <projectId> <path>
      Register an additional workspace root path for a project.

  doc add <projectId> <title> <relativePath> [--always | --reference | --conditional]
      Register or update a project document specification.

  credential create <projectId> <name>
      Create a new project-scoped credential (sk-project-...).

  credential list <projectId>
      List credentials for a project.

  checkpoint <projectId> <summary> [--completed <items>] [--remaining <items>]
      Append a progress checkpoint for the project.

  memory list <projectId> [--workspace <workspaceId>] [--query <text>] [--limit <n>]
      List active project-shared and selected-workspace memories.

  memory store <projectId> <content> [--scope project|workspace] [--workspace <workspaceId>] [--tags <a,b>]
      Store a text-only memory when the gateway Embedding service is not involved.

  memory forget <projectId> <memoryId>
      Archive a memory within the selected project.
");
    }

    private static int UnknownCommand(string command)
    {
        Console.Error.WriteLine($"Unknown command: {command}. Run with --help for usage.");
        return 1;
    }

    private static async Task<int> HandleInitAsync(
        IProjectContextRepository repo,
        ProjectContextCredentialService credService,
        string[] args)
    {
        if (args.Length == 0)
        {
            Console.Error.WriteLine("Error: Project name is required. Usage: init <name> [--path <dir>]");
            return 1;
        }

        var projectName = args[0];
        var rootPath = Directory.GetCurrentDirectory();
        var workstreamTitle = "Main Development";

        for (int i = 1; i < args.Length; i++)
        {
            if (args[i] == "--path" && i + 1 < args.Length)
                rootPath = Path.GetFullPath(args[++i]);
            else if (args[i] == "--workstream" && i + 1 < args.Length)
                workstreamTitle = args[++i];
        }

        rootPath = Path.GetFullPath(rootPath);
        var machineId = Environment.MachineName;

        Console.WriteLine($"Initializing Project Context for: {projectName}");
        Console.WriteLine($"Workspace root: {rootPath}");

        var project = await repo.CreateProjectAsync(projectName).ConfigureAwait(false);
        var workspace = await repo.RegisterWorkspaceAsync(project.Id, machineId, rootPath).ConfigureAwait(false);

        var workstream = await repo.CreateWorkstreamAsync(
            project.Id,
            workstreamTitle,
            $"Active focus for {projectName}",
            "Execution",
            new[] { "core", "general" },
            new[] { "Tests pass", "Verification complete" },
            workspaceId: workspace.Id).ConfigureAwait(false);

        await repo.UpdateProjectAsync(project.Id, project.Revision, newName: null, newDefaultWorkstreamId: workstream.Id).ConfigureAwait(false);

        // Auto-discover standard repository docs
        var discoveredDocs = new List<string>();
        var candidates = new (string RelPath, string Title, DocumentReadMode Mode)[]
        {
            ("AGENTS.md", "Agent Instructions & Rules", DocumentReadMode.Always),
            ("README.md", "Project Overview", DocumentReadMode.Reference),
            ("CONTRIBUTING.md", "Contributing Guidelines", DocumentReadMode.Reference),
            ("DEVELOPMENT.md", "Development Guide", DocumentReadMode.Reference),
            ("docs/ARCHITECTURE.md", "Architecture Overview", DocumentReadMode.Reference)
        };

        foreach (var c in candidates)
        {
            var fullPath = Path.Combine(rootPath, c.RelPath.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(fullPath) && !ProjectDocumentPolicy.IsSensitiveRepositoryPath(c.RelPath))
            {
                await repo.UpsertDocumentAsync(
                    project.Id,
                    c.Title,
                    DocumentSourceKind.RepositoryFile,
                    c.RelPath,
                    textRevisionId: null,
                    c.Mode,
                    applicablePhases: Array.Empty<string>(),
                    applicableModuleTags: Array.Empty<string>(),
                    applicablePathPrefixes: Array.Empty<string>()).ConfigureAwait(false);
                discoveredDocs.Add(c.RelPath);
            }
        }

        // Generate default credential
        var (rawKey, keyHash) = credService.GenerateCredential();
        var credential = await repo.CreateCredentialAsync(
            project.Id,
            $"{projectName}-default",
            keyHash,
            ProjectContextScopes.DefaultScopes).ConfigureAwait(false);

        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine("\n[Project Context Initialized Successfully]");
        Console.ResetColor();
        Console.WriteLine($"Project ID:    {project.Id}");
        Console.WriteLine($"Workspace ID:  {workspace.Id}");
        Console.WriteLine($"Workstream ID: {workstream.Id} ({workstream.Title})");
        Console.WriteLine($"Indexed Docs:  {(discoveredDocs.Count > 0 ? string.Join(", ", discoveredDocs) : "None (add with 'doc add')")}");
        Console.WriteLine($"Credential:    {rawKey}");
        Console.WriteLine("\nKeep this credential safe. Configure it in each Harness's MCP settings.");

        Console.WriteLine("\n--- MCP Configuration Snippet (.codex/mcp.json or equivalent) ---");
        var mcpSnippet = new
        {
            mcpServers = new Dictionary<string, object>
            {
                ["llm-gateway-project"] = new
                {
                    url = "http://127.0.0.1:8317/mcp",
                    headers = new Dictionary<string, string>
                    {
                        ["Authorization"] = $"Bearer {rawKey}"
                    }
                }
            }
        };
        Console.WriteLine(JsonSerializer.Serialize(mcpSnippet, new JsonSerializerOptions { WriteIndented = true }));

        return 0;
    }

    private static async Task<int> HandleStatusAsync(IProjectContextRepository repo, string[] args)
    {
        string? projectId = null;
        if (args.Length > 0 && !args[0].StartsWith("--"))
        {
            projectId = args[0];
        }
        else
        {
            var path = Directory.GetCurrentDirectory();
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--path" && i + 1 < args.Length)
                    path = Path.GetFullPath(args[++i]);
            }
            var ws = await repo.FindWorkspaceByPathAsync(path).ConfigureAwait(false);
            if (ws is null)
            {
                Console.Error.WriteLine($"No workspace registered for path: {path}");
                return 1;
            }
            projectId = ws.ProjectId;
        }

        var project = await repo.GetProjectAsync(projectId).ConfigureAwait(false);
        if (project is null)
        {
            Console.Error.WriteLine($"Project not found: {projectId}");
            return 1;
        }

        var workspaces = await repo.ListWorkspacesAsync(projectId).ConfigureAwait(false);
        var workstreams = await repo.ListWorkstreamsAsync(projectId, activeOnly: false).ConfigureAwait(false);
        var docs = (await repo.ListDocumentsAsync(projectId, activeOnly: true).ConfigureAwait(false))
            .Where(ProjectDocumentPolicy.IsAllowedForExposure)
            .ToArray();
        var checkpoint = await repo.GetLatestCheckpointAsync(projectId, null).ConfigureAwait(false);

        Console.WriteLine($"Project: {project.Name} ({project.Id}) [Rev {project.Revision}]");
        Console.WriteLine($"Workspaces ({workspaces.Count}):");
        foreach (var w in workspaces)
            Console.WriteLine($"  - {w.Id} [{w.MachineId}]: {w.RootPath} {(w.IsActive ? "(Active)" : "(Inactive)")}");

        Console.WriteLine($"Workstreams ({workstreams.Count}):");
        foreach (var ws in workstreams)
            Console.WriteLine($"  - [{ws.Status}] {ws.Title} (ID: {ws.Id}, Phase: {ws.Phase}) Rev: {ws.Revision}");

        Console.WriteLine($"Registered Documents ({docs.Length}):");
        foreach (var d in docs)
            Console.WriteLine($"  - [{d.ReadMode}] {d.Title} -> {d.RelativePath ?? "(Inline Text)"} [Rev {d.Revision}]");

        if (checkpoint is not null)
        {
            Console.WriteLine($"Latest Checkpoint ({checkpoint.CreatedAtUtc:yyyy-MM-dd HH:mm:ss} UTC):");
            Console.WriteLine($"  Summary: {checkpoint.Payload.Summary}");
            if (checkpoint.Payload.Completed.Count > 0)
                Console.WriteLine($"  Completed: {string.Join("; ", checkpoint.Payload.Completed)}");
            if (checkpoint.Payload.Remaining.Count > 0)
                Console.WriteLine($"  Remaining: {string.Join("; ", checkpoint.Payload.Remaining)}");
        }
        else
        {
            Console.WriteLine("Latest Checkpoint: (None yet)");
        }

        return 0;
    }

    private static async Task<int> HandleWorkspaceAsync(IProjectContextRepository repo, string[] args)
    {
        if (args.Length < 3 || args[0].ToLowerInvariant() != "add")
        {
            Console.Error.WriteLine("Usage: workspace add <projectId> <rootPath>");
            return 1;
        }

        var projectId = args[1];
        var rootPath = Path.GetFullPath(args[2]);
        var machineId = Environment.MachineName;

        var ws = await repo.RegisterWorkspaceAsync(projectId, machineId, rootPath).ConfigureAwait(false);
        Console.WriteLine($"Workspace registered: {ws.Id} -> {ws.RootPath} (Machine: {ws.MachineId})");
        return 0;
    }

    private static async Task<int> HandleDocAsync(IProjectContextRepository repo, string[] args)
    {
        if (args.Length < 4 || args[0].ToLowerInvariant() != "add")
        {
            Console.Error.WriteLine("Usage: doc add <projectId> <title> <relativePath> [--always | --reference | --conditional]");
            return 1;
        }

        var projectId = args[1];
        var title = args[2];
        var relPath = args[3];
        if (ProjectDocumentPolicy.IsSensitiveRepositoryPath(relPath))
        {
            Console.Error.WriteLine("Sensitive repository paths cannot be registered as project documents.");
            return 1;
        }

        var mode = DocumentReadMode.Always;

        if (args.Contains("--reference", StringComparer.OrdinalIgnoreCase))
            mode = DocumentReadMode.Reference;
        else if (args.Contains("--conditional", StringComparer.OrdinalIgnoreCase))
            mode = DocumentReadMode.Conditional;

        var doc = await repo.UpsertDocumentAsync(
            projectId,
            title,
            DocumentSourceKind.RepositoryFile,
            relPath,
            textRevisionId: null,
            mode,
            applicablePhases: Array.Empty<string>(),
            applicableModuleTags: Array.Empty<string>(),
            applicablePathPrefixes: Array.Empty<string>()).ConfigureAwait(false);

        Console.WriteLine($"Document registered: {doc.Id} ({doc.Title}) [{doc.ReadMode}] Rev: {doc.Revision}");
        return 0;
    }

    private static async Task<int> HandleCredentialAsync(
        IProjectContextRepository repo,
        ProjectContextCredentialService credService,
        string[] args)
    {
        if (args.Length == 0)
        {
            Console.Error.WriteLine("Usage: credential create <projectId> <name> | credential list <projectId>");
            return 1;
        }

        var sub = args[0].ToLowerInvariant();
        if (sub == "create")
        {
            if (args.Length < 3)
            {
                Console.Error.WriteLine("Usage: credential create <projectId> <name>");
                return 1;
            }
            var projectId = args[1];
            var name = args[2];

            var (rawKey, keyHash) = credService.GenerateCredential();
            var cred = await repo.CreateCredentialAsync(
                projectId,
                name,
                keyHash,
                ProjectContextScopes.DefaultScopes).ConfigureAwait(false);

            Console.WriteLine($"Credential Created: {cred.Id} ({cred.Name})");
            Console.WriteLine($"Raw Key: {rawKey}");
            return 0;
        }
        else if (sub == "list")
        {
            if (args.Length < 2)
            {
                Console.Error.WriteLine("Usage: credential list <projectId>");
                return 1;
            }
            var projectId = args[1];
            var creds = await repo.ListCredentialsAsync(projectId).ConfigureAwait(false);
            Console.WriteLine($"Credentials for project {projectId} ({creds.Count}):");
            foreach (var c in creds)
                Console.WriteLine($"  - {c.Id} [{c.Name}] Created: {c.CreatedAtUtc:yyyy-MM-dd} Active: {c.IsActive}");
            return 0;
        }

        Console.Error.WriteLine($"Unknown credential subcommand: {sub}");
        return 1;
    }

    private static async Task<int> HandleCheckpointAsync(IProjectContextRepository repo, string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("Usage: checkpoint <projectId> <summary> [--completed <items>] [--remaining <items>]");
            return 1;
        }

        var projectId = args[0];
        var summary = args[1];
        var completed = new List<string>();
        var remaining = new List<string>();

        for (int i = 2; i < args.Length; i++)
        {
            if (args[i] == "--completed" && i + 1 < args.Length)
                completed.AddRange(args[++i].Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            else if (args[i] == "--remaining" && i + 1 < args.Length)
                remaining.AddRange(args[++i].Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        }

        var payload = new CheckpointPayload(
            summary,
            completed,
            remaining,
            Array.Empty<string>(),
            Array.Empty<string>(),
            Array.Empty<string>(),
            Array.Empty<CheckpointEvidence>(),
            null);

        var idempotencyKey = Guid.NewGuid().ToString("N");
        var cp = await repo.AppendCheckpointAsync(
            projectId,
            workstreamId: null,
            sessionId: "cli-manual",
            idempotencyKey,
            payload).ConfigureAwait(false);

        Console.WriteLine($"Checkpoint appended: {cp.Id} at {cp.CreatedAtUtc:yyyy-MM-dd HH:mm:ss} UTC");
        return 0;
    }

    private static async Task<int> HandleMemoryAsync(IProjectContextRepository repo, string[] args)
    {
        if (args.Length == 0)
        {
            Console.Error.WriteLine("Usage: memory list|store|forget ...");
            return 1;
        }

        var sub = args[0].ToLowerInvariant();
        if (sub == "list")
        {
            if (args.Length < 2)
            {
                Console.Error.WriteLine("Usage: memory list <projectId> [--workspace <workspaceId>] [--query <text>] [--limit <n>]");
                return 1;
            }
            var projectId = args[1];
            string? workspaceId = null;
            string? query = null;
            var limit = 200;
            for (var i = 2; i < args.Length; i++)
            {
                if (args[i] == "--workspace" && i + 1 < args.Length)
                    workspaceId = args[++i];
                else if (args[i] == "--query" && i + 1 < args.Length)
                    query = args[++i];
                else if (args[i] == "--limit" && i + 1 < args.Length && int.TryParse(args[++i], out var parsed))
                    limit = Math.Clamp(parsed, 1, 200);
            }
            var memories = await repo.ListMemoriesAsync(projectId, workspaceId, limit: limit).ConfigureAwait(false);
            var filtered = string.IsNullOrWhiteSpace(query)
                ? memories
                : memories.Where(item => item.Content.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    item.Tags.Any(tag => tag.Contains(query, StringComparison.OrdinalIgnoreCase))).ToArray();
            Console.WriteLine($"Memories for project {projectId} ({filtered.Count}):");
            foreach (var item in filtered)
            {
                var scope = item.WorkspaceId is null ? "project" : "workspace:" + item.WorkspaceId;
                Console.WriteLine($"  - {item.Id} [{scope}] Created: {item.CreatedAtUtc:yyyy-MM-dd HH:mm:ss} Tags: {string.Join(',', item.Tags)}");
                Console.WriteLine("    " + item.Content.ReplaceLineEndings(" "));
            }
            return 0;
        }

        if (sub == "store")
        {
            if (args.Length < 3)
            {
                Console.Error.WriteLine("Usage: memory store <projectId> <content> [--scope project|workspace] [--workspace <workspaceId>] [--tags <a,b>]");
                return 1;
            }
            var projectId = args[1];
            var content = args[2];
            var scope = "project";
            string? workspaceId = null;
            string[] tags = [];
            for (var i = 3; i < args.Length; i++)
            {
                if (args[i] == "--scope" && i + 1 < args.Length)
                    scope = args[++i].ToLowerInvariant();
                else if (args[i] == "--workspace" && i + 1 < args.Length)
                    workspaceId = args[++i];
                else if (args[i] == "--tags" && i + 1 < args.Length)
                    tags = args[++i].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            }
            if (scope is not ("project" or "workspace"))
            {
                Console.Error.WriteLine("Scope must be project or workspace.");
                return 1;
            }
            if (scope == "workspace")
            {
                if (string.IsNullOrWhiteSpace(workspaceId))
                {
                    Console.Error.WriteLine("--workspace is required for workspace scope.");
                    return 1;
                }
                var workspace = await repo.GetWorkspaceAsync(workspaceId).ConfigureAwait(false);
                if (workspace is null || workspace.ProjectId != projectId)
                {
                    Console.Error.WriteLine("Workspace does not belong to the selected project.");
                    return 1;
                }
            }
            var item = await repo.StoreMemoryAsync(
                projectId,
                scope == "project" ? null : workspaceId,
                null,
                content,
                null,
                null,
                tags).ConfigureAwait(false);
            Console.WriteLine($"Memory stored: {item.Id} [{scope}] (text-only; vector indexing is handled by the gateway)." );
            return 0;
        }

        if (sub == "forget")
        {
            if (args.Length < 3)
            {
                Console.Error.WriteLine("Usage: memory forget <projectId> <memoryId>");
                return 1;
            }
            var archived = await repo.ForgetMemoryAsync(args[1], args[2]).ConfigureAwait(false);
            Console.WriteLine(archived ? "Memory archived." : "Memory not found in this project.");
            return archived ? 0 : 1;
        }

        Console.Error.WriteLine($"Unknown memory subcommand: {sub}");
        return 1;
    }
}
