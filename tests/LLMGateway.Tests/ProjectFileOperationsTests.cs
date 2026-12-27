using LLMGateway.App;

namespace LLMGateway.Tests;

public sealed class ProjectFileOperationsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "LLMGateway.FileOps.Tests", Guid.NewGuid().ToString("N"));
    private readonly string _external = Path.Combine(Path.GetTempPath(), "LLMGateway.FileOps.Ext", Guid.NewGuid().ToString("N"));

    public ProjectFileOperationsTests()
    {
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(_external);
    }

    [Theory]
    [InlineData("notes.md", true)]
    [InlineData(".gitignore", true)]
    [InlineData("hello world (1).txt", true)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData(".", false)]
    [InlineData("..", false)]
    [InlineData("bad/name.txt", false)]
    [InlineData("bad\\name.txt", false)]
    [InlineData("bad:name.txt", false)]
    [InlineData("bad*name.txt", false)]
    [InlineData("bad?name.txt", false)]
    [InlineData("bad\"name.txt", false)]
    [InlineData("bad<name>.txt", false)]
    [InlineData("bad|name.txt", false)]
    [InlineData("trailing.", false)]
    [InlineData("trailing ", false)]
    [InlineData("CON", false)]
    [InlineData("nul.txt", false)]
    [InlineData("com1.log", false)]
    [InlineData("LPT9", false)]
    public void Validate_entry_name_enforces_windows_safety_rules(string name, bool expectedValid)
    {
        var result = ProjectFileOperations.ValidateEntryName(name);
        Assert.Equal(expectedValid, result.IsValid);
        if (!expectedValid) Assert.False(string.IsNullOrWhiteSpace(result.ErrorMessage));
    }

    [Fact]
    public void Rename_selection_range_selects_stem_for_normal_files_and_full_name_otherwise()
    {
        Assert.Equal((0, 6), ProjectFileOperations.GetRenameSelectionRange("report.pdf", isDirectory: false));
        Assert.Equal((0, 7), ProjectFileOperations.GetRenameSelectionRange("app.tar.gz", isDirectory: false));
        Assert.Equal((0, 10), ProjectFileOperations.GetRenameSelectionRange(".gitignore", isDirectory: false));
        Assert.Equal((0, 7), ProjectFileOperations.GetRenameSelectionRange("LICENSE", isDirectory: false));
        Assert.Equal((0, 9), ProjectFileOperations.GetRenameSelectionRange("docs.v1.0", isDirectory: true));
    }

    [Fact]
    public void Drop_target_and_move_copy_rules_guard_against_invalid_targets()
    {
        Assert.Equal(string.Empty, ProjectFileOperations.ResolveDropTargetDirectory(null, null));
        Assert.Equal("src", ProjectFileOperations.ResolveDropTargetDirectory("src", ProjectFileEntryKind.Directory));
        Assert.Equal("src", ProjectFileOperations.ResolveDropTargetDirectory("src/app.cs", ProjectFileEntryKind.File));
        Assert.Equal(string.Empty, ProjectFileOperations.ResolveDropTargetDirectory("README.md", ProjectFileEntryKind.File));

        Assert.True(ProjectFileOperations.CanMove("a.txt", "docs"));
        Assert.False(ProjectFileOperations.CanMove("docs/a.txt", "docs"));
        Assert.False(ProjectFileOperations.CanMove("src", "src"));
        Assert.False(ProjectFileOperations.CanMove("src", "src/nested"));
        Assert.False(ProjectFileOperations.CanMove(string.Empty, "docs"));

        Assert.True(ProjectFileOperations.CanCopy("docs/a.txt", "docs"));
        Assert.False(ProjectFileOperations.CanCopy("src", "src"));
        Assert.False(ProjectFileOperations.CanCopy("src", "src/nested"));
    }

    [Fact]
    public void Create_file_and_directory_succeed_reject_duplicates_and_block_traversal()
    {
        var dir = ProjectFileOperations.CreateDirectory(_root, string.Empty, "docs");
        Assert.True(dir.Succeeded);
        Assert.Equal("docs", dir.TargetRelativePath);
        Assert.True(Directory.Exists(Path.Combine(_root, "docs")));

        var file = ProjectFileOperations.CreateFile(_root, "docs", "readme.md");
        Assert.True(file.Succeeded);
        Assert.Equal("docs/readme.md", file.TargetRelativePath);
        Assert.True(File.Exists(Path.Combine(_root, "docs", "readme.md")));

        var dup = ProjectFileOperations.CreateFile(_root, "docs", "readme.md");
        Assert.False(dup.Succeeded);
        Assert.Equal(ProjectFileOperationError.AlreadyExists, dup.Error);

        var traversal = ProjectFileOperations.CreateFile(_root, "../outside", "evil.txt");
        Assert.False(traversal.Succeeded);
        Assert.Equal(ProjectFileOperationError.OutsideRoot, traversal.Error);
    }

    [Fact]
    public void Rename_handles_normal_and_case_only_renames_and_rejects_collisions()
    {
        File.WriteAllText(Path.Combine(_root, "alpha.txt"), "hello");
        File.WriteAllText(Path.Combine(_root, "beta.txt"), "world");
        Directory.CreateDirectory(Path.Combine(_root, "folder"));

        var renamed = ProjectFileOperations.Rename(_root, "alpha.txt", "gamma.txt");
        Assert.True(renamed.Succeeded);
        Assert.Equal("gamma.txt", renamed.TargetRelativePath);
        Assert.True(File.Exists(Path.Combine(_root, "gamma.txt")));

        var caseRenamedFile = ProjectFileOperations.Rename(_root, "gamma.txt", "Gamma.txt");
        Assert.True(caseRenamedFile.Succeeded);
        Assert.Equal("Gamma.txt", Path.GetFileName(Directory.GetFiles(_root, "Gamma.txt").Single()));

        var caseRenamedDir = ProjectFileOperations.Rename(_root, "folder", "Folder");
        Assert.True(caseRenamedDir.Succeeded);
        Assert.Equal("Folder", Path.GetFileName(Directory.GetDirectories(_root, "Folder").Single()));

        var collision = ProjectFileOperations.Rename(_root, "Gamma.txt", "beta.txt");
        Assert.False(collision.Succeeded);
        Assert.Equal(ProjectFileOperationError.AlreadyExists, collision.Error);

        var rootRename = ProjectFileOperations.Rename(_root, string.Empty, "other");
        Assert.False(rootRename.Succeeded);
    }

    [Fact]
    public void Move_moves_files_and_directories_and_rejects_self_or_collision()
    {
        Directory.CreateDirectory(Path.Combine(_root, "src", "sub"));
        Directory.CreateDirectory(Path.Combine(_root, "dest"));
        File.WriteAllText(Path.Combine(_root, "src", "a.txt"), "a");
        File.WriteAllText(Path.Combine(_root, "dest", "clash.txt"), "existing");
        File.WriteAllText(Path.Combine(_root, "src", "clash.txt"), "new");

        var moved = ProjectFileOperations.Move(_root, "src/a.txt", "dest");
        Assert.True(moved.Succeeded);
        Assert.Equal("dest/a.txt", moved.TargetRelativePath);
        Assert.True(File.Exists(Path.Combine(_root, "dest", "a.txt")));
        Assert.False(File.Exists(Path.Combine(_root, "src", "a.txt")));

        var intoSelf = ProjectFileOperations.Move(_root, "src", "src/sub");
        Assert.False(intoSelf.Succeeded);
        Assert.Equal(ProjectFileOperationError.InvalidMoveTarget, intoSelf.Error);

        var collision = ProjectFileOperations.Move(_root, "src/clash.txt", "dest");
        Assert.False(collision.Succeeded);
        Assert.Equal(ProjectFileOperationError.AlreadyExists, collision.Error);
        Assert.Equal("existing", File.ReadAllText(Path.Combine(_root, "dest", "clash.txt")));
    }

    [Fact]
    public void Copy_and_duplicate_generate_unique_names_and_handle_dotfiles()
    {
        File.WriteAllText(Path.Combine(_root, "note.txt"), "hello");
        File.WriteAllText(Path.Combine(_root, ".gitignore"), "bin/\n");
        Directory.CreateDirectory(Path.Combine(_root, "pkg", "inner"));
        File.WriteAllText(Path.Combine(_root, "pkg", "inner", "data.json"), "{}");

        var dup1 = ProjectFileOperations.Copy(_root, "note.txt", string.Empty, allowAutoRename: true, forceDuplicateSuffix: true);
        Assert.True(dup1.Succeeded);
        Assert.Equal("note - 副本.txt", dup1.TargetRelativePath);

        var dup2 = ProjectFileOperations.Copy(_root, "note.txt", string.Empty, allowAutoRename: true, forceDuplicateSuffix: true);
        Assert.True(dup2.Succeeded);
        Assert.Equal("note - 副本 (2).txt", dup2.TargetRelativePath);

        var dotDup = ProjectFileOperations.Copy(_root, ".gitignore", string.Empty, allowAutoRename: true, forceDuplicateSuffix: true);
        Assert.True(dotDup.Succeeded);
        Assert.Equal(".gitignore - 副本", dotDup.TargetRelativePath);

        var dirDup = ProjectFileOperations.Copy(_root, "pkg", string.Empty, allowAutoRename: true, forceDuplicateSuffix: true);
        Assert.True(dirDup.Succeeded);
        Assert.Equal("pkg - 副本", dirDup.TargetRelativePath);
        Assert.True(File.Exists(Path.Combine(_root, "pkg - 副本", "inner", "data.json")));

        var selfCopy = ProjectFileOperations.Copy(_root, "pkg", "pkg/inner", allowAutoRename: true);
        Assert.False(selfCopy.Succeeded);
        Assert.Equal(ProjectFileOperationError.InvalidMoveTarget, selfCopy.Error);
    }

    [Fact]
    public void Import_external_items_respects_conflict_policy_and_preserves_sources()
    {
        var extFile = Path.Combine(_external, "incoming.txt");
        var extDir = Path.Combine(_external, "assets");
        File.WriteAllText(extFile, "ext-content");
        Directory.CreateDirectory(extDir);
        File.WriteAllText(Path.Combine(extDir, "logo.txt"), "img");

        File.WriteAllText(Path.Combine(_root, "incoming.txt"), "existing-content");

        var skipBatch = ProjectFileOperations.ImportExternalItems(
            _root, [extFile, extDir], string.Empty, ProjectFileConflictPolicy.Skip);
        Assert.Equal(1, skipBatch.SucceededCount);
        Assert.Equal(1, skipBatch.SkippedCount);
        Assert.Empty(skipBatch.Errors);
        Assert.Equal("existing-content", File.ReadAllText(Path.Combine(_root, "incoming.txt")));
        Assert.True(File.Exists(Path.Combine(_root, "assets", "logo.txt")));

        var keepBatch = ProjectFileOperations.ImportExternalItems(
            _root, [extFile], string.Empty, ProjectFileConflictPolicy.KeepBoth);
        Assert.Equal(1, keepBatch.SucceededCount);
        Assert.Equal("incoming (2).txt", keepBatch.CreatedRelativePaths.Single());
        Assert.Equal("ext-content", File.ReadAllText(Path.Combine(_root, "incoming (2).txt")));
        Assert.True(File.Exists(extFile));
    }

    [Fact]
    public void Delete_uses_trash_by_default_and_permanent_when_explicit()
    {
        var trash = new FakeTrashService();
        File.WriteAllText(Path.Combine(_root, "a.txt"), "a");
        Directory.CreateDirectory(Path.Combine(_root, "d"));

        var trashFile = ProjectFileOperations.Delete(_root, "a.txt", permanent: false, trash);
        Assert.True(trashFile.Succeeded);
        Assert.Single(trash.TrashedFiles);

        var trashDir = ProjectFileOperations.Delete(_root, "d", permanent: false, trash);
        Assert.True(trashDir.Succeeded);
        Assert.Single(trash.TrashedDirectories);

        File.WriteAllText(Path.Combine(_root, "perm.txt"), "p");
        var perm = ProjectFileOperations.Delete(_root, "perm.txt", permanent: true, trash);
        Assert.True(perm.Succeeded);
        Assert.False(File.Exists(Path.Combine(_root, "perm.txt")));

        var rootDelete = ProjectFileOperations.Delete(_root, string.Empty, permanent: true, trash);
        Assert.False(rootDelete.Succeeded);
    }

    [Fact]
    public void Session_invalidation_clears_only_targeted_directory_or_subtree()
    {
        var session = new SidebarFilesSession();
        session.BeginProject(_root);
        session.StoreSnapshot("src", EmptySnapshot("src"));
        session.StoreSnapshot("src/sub", EmptySnapshot("src/sub"));
        session.StoreSnapshot("docs", EmptySnapshot("docs"));

        session.InvalidateDirectory("src");
        Assert.Null(session.TryGetSnapshot("src"));
        Assert.NotNull(session.TryGetSnapshot("src/sub"));
        Assert.NotNull(session.TryGetSnapshot("docs"));

        session.StoreSnapshot("src", EmptySnapshot("src"));
        session.InvalidateSubtree("src");
        Assert.Null(session.TryGetSnapshot("src"));
        Assert.Null(session.TryGetSnapshot("src/sub"));
        Assert.NotNull(session.TryGetSnapshot("docs"));
    }

    private static ProjectDirectorySnapshot EmptySnapshot(string dir) =>
        new(dir, [], false, null);

    private sealed class FakeTrashService : IProjectFileTrashService
    {
        public List<string> TrashedFiles { get; } = [];
        public List<string> TrashedDirectories { get; } = [];
        public void MoveFileToTrash(string fullPath) => TrashedFiles.Add(fullPath);
        public void MoveDirectoryToTrash(string fullPath) => TrashedDirectories.Add(fullPath);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        if (Directory.Exists(_external)) Directory.Delete(_external, recursive: true);
    }
}
