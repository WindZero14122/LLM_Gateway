using System.Security.Cryptography;
using System.Text;

namespace LLMGateway.App;

internal sealed record SkillLibraryMove(string Name, string LegacyPath, string LibraryPath,
    string BackupPath, string StagingPath, string RollbackPath, string Fingerprint, string OriginalIdentity);

internal static class SkillLibraryMigration
{
    private const string BackupPrefix = ".llmgateway-skill-backup-";
    private const string TransferPrefix = ".llmgateway-skill-transfer-";
    private const string CopyPrefix = "copy-";
    private const string RollbackPrefix = "returned-";
    private sealed record Entry(string Relative, bool Directory, long Length, string Hash);
    private sealed record Inventory(Entry[] Entries, string Hash);

    public static SkillLibraryMove[] Preview(string legacyRoot, string libraryRoot)
    {
        legacyRoot = SkillLibraryPath.Normalize(legacyRoot);
        libraryRoot = SkillLibraryPath.Normalize(libraryRoot);
        SkillLibraryPath.CheckPhysicalChain(legacyRoot);
        SkillLibraryPath.CheckPhysicalChain(libraryRoot);
        if (!Directory.Exists(legacyRoot)) return [];
        var legacyParent = Path.GetDirectoryName(legacyRoot) ?? throw new IOException("Invalid legacy skills root.");
        var libraryParent = Path.GetDirectoryName(libraryRoot) ?? throw new IOException("Invalid custom skills root.");
        var run = Guid.NewGuid().ToString("N");
        var backupRoot = Path.Combine(legacyParent, BackupPrefix + run);
        var transferRoot = Path.Combine(libraryParent, TransferPrefix + run);
        var moves = new List<SkillLibraryMove>();
        var paths = Directory.EnumerateFileSystemEntries(legacyRoot).Take(LocalSkillStore.MaximumSkillDirectories + 1)
            .Order(StringComparer.OrdinalIgnoreCase);
        foreach (var source in paths)
        {
            if (moves.Count >= LocalSkillStore.MaximumSkillDirectories)
                throw new IOException("The legacy skills root exceeds the migration limit.");
            SkillLibraryPath.CheckPhysicalChain(source);
            var name = Path.GetFileName(source);
            if (!Directory.Exists(source) || !File.Exists(Path.Combine(source, "SKILL.md")))
                throw new IOException($"Cannot safely migrate an unrecognized legacy entry: {source}");
            var destination = Path.Combine(libraryRoot, name);
            if (Exists(destination)) throw new IOException($"The custom skills directory already contains: {destination}");
            var identity = SkillDirectoryIdentity.GetPhysicalDirectoryIdentity(source);
            var inventory = TakeInventory(source);
            AssertIdentity(source, identity);
            moves.Add(new(name, source, destination, Path.Combine(backupRoot, name),
                Path.Combine(transferRoot, CopyPrefix + name), Path.Combine(transferRoot, RollbackPrefix + name), inventory.Hash, identity));
        }
        return moves.ToArray();
    }

    public static void ValidateApply(SkillLibraryMove move, string legacyRoot, string libraryRoot)
    {
        ValidatePaths(move, legacyRoot, libraryRoot);
        var old = Exists(move.LegacyPath);
        if (old == Exists(move.BackupPath)) throw new IOException($"Conflicting legacy/backup state: {move.Name}");
        var original = old ? move.LegacyPath : move.BackupPath;
        AssertIdentity(original, move.OriginalIdentity);
        AssertFingerprint(original, move.Fingerprint);
        if (Exists(move.RollbackPath) || (!old && !Exists(move.LibraryPath)))
            throw new IOException($"The migration state has changed: {move.Name}");
        if (Exists(move.LibraryPath))
        {
            if (Exists(move.StagingPath)) throw new IOException($"Both destination and staging are occupied: {move.Name}");
            AssertPublishedCopy(move, move.LibraryPath);
        }
        if (Exists(move.StagingPath))
        {
            AssertIdentity(move.StagingPath, ReadOwner(move));
            AssertSubset(TakeInventory(move.StagingPath), TakeInventory(original), move.StagingPath);
        }
        else if (!Exists(move.LibraryPath) && Exists(OwnerPath(move)))
        {
            throw new IOException($"A recorded migration stage is missing: {move.Name}");
        }
    }

    public static void Apply(SkillLibraryMove move, string legacyRoot, string libraryRoot)
    {
        ValidateApply(move, legacyRoot, libraryRoot);
        if (!Exists(move.LibraryPath))
        {
            if (!Exists(move.StagingPath))
            {
                CreatePlainParent(move.StagingPath);
                Directory.CreateDirectory(move.StagingPath);
                var identity = SkillDirectoryIdentity.GetPhysicalDirectoryIdentity(move.StagingPath);
                using var stream = new FileStream(OwnerPath(move), FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough);
                stream.Write(Encoding.ASCII.GetBytes(identity));
                stream.Flush(flushToDisk: true);
            }
            var stagedId = ReadOwner(move);
            var source = TakeInventory(move.LegacyPath);
            if (source.Hash != move.Fingerprint) throw new IOException($"The original skill changed: {move.Name}");
            CopyMissingFiles(move.StagingPath, stagedId, move.LegacyPath, source);
            ValidateApply(move, legacyRoot, libraryRoot);
            AssertPublishedCopy(move, move.StagingPath);
            Directory.Move(move.StagingPath, move.LibraryPath);
            AssertPublishedCopy(move, move.LibraryPath);
        }
        if (Exists(move.LegacyPath))
        {
            CreatePlainParent(move.BackupPath);
            ValidateApply(move, legacyRoot, libraryRoot);
            Directory.Move(move.LegacyPath, move.BackupPath);
        }
        ValidateApply(move, legacyRoot, libraryRoot);
    }

    public static void ValidateRollback(SkillLibraryMove move, string legacyRoot, string libraryRoot)
    {
        ValidatePaths(move, legacyRoot, libraryRoot);
        var old = Exists(move.LegacyPath);
        var backup = Exists(move.BackupPath);
        if (old == backup) throw new IOException($"Conflicting legacy/backup state: {move.Name}");
        var original = old ? move.LegacyPath : move.BackupPath;
        AssertIdentity(original, move.OriginalIdentity);
        AssertFingerprint(original, move.Fingerprint);
        if (Exists(move.LibraryPath) && Exists(move.RollbackPath))
            throw new IOException($"The rollback destination is occupied: {move.RollbackPath}");
        if (Exists(move.LibraryPath)) AssertPublishedCopy(move, move.LibraryPath);
        if (Exists(move.RollbackPath)) AssertPublishedCopy(move, move.RollbackPath);
        if (backup && !Exists(move.LibraryPath) && !Exists(move.RollbackPath))
            throw new IOException($"The published copy is missing: {move.Name}");
    }

    public static void Rollback(SkillLibraryMove move, string legacyRoot, string libraryRoot)
    {
        ValidateRollback(move, legacyRoot, libraryRoot);
        if (Exists(move.LibraryPath)) Directory.Move(move.LibraryPath, move.RollbackPath);
        ValidateRollback(move, legacyRoot, libraryRoot);
        if (Exists(move.BackupPath)) Directory.Move(move.BackupPath, move.LegacyPath);
        ValidateRollback(move, legacyRoot, libraryRoot);
    }

    private static void ValidatePaths(SkillLibraryMove move, string legacyRoot, string libraryRoot)
    {
        if (!SkillLibraryPath.Same(move.LegacyPath, Path.Combine(legacyRoot, move.Name)) ||
            !SkillLibraryPath.Same(move.LibraryPath, Path.Combine(libraryRoot, move.Name)) ||
            Path.GetFileName(move.Name) != move.Name || move.Name is "" or "." or "..")
            throw new IOException("Migration paths are outside the expected skills directories.");
        static bool IsRecoveryPath(string path, string scanRoot, string directoryPrefix, string name)
        {
            var parent = Path.GetDirectoryName(path);
            if (parent is null || !SkillLibraryPath.Same(Path.GetDirectoryName(parent), Path.GetDirectoryName(scanRoot)) ||
                !SkillLibraryPath.Same(Path.GetFileName(path), name)) return false;
            var parentName = Path.GetFileName(parent);
            return parentName.StartsWith(directoryPrefix, StringComparison.Ordinal) && Guid.TryParseExact(parentName[directoryPrefix.Length..], "N", out _);
        }
        if (!IsRecoveryPath(move.BackupPath, legacyRoot, BackupPrefix, move.Name) ||
            !IsRecoveryPath(move.StagingPath, libraryRoot, TransferPrefix, CopyPrefix + move.Name) ||
            !IsRecoveryPath(move.RollbackPath, libraryRoot, TransferPrefix, RollbackPrefix + move.Name) ||
            !SkillLibraryPath.Same(Path.GetDirectoryName(move.StagingPath), Path.GetDirectoryName(move.RollbackPath)))
            throw new IOException("Migration recovery paths are invalid.");
        foreach (var path in new[] { move.LegacyPath, move.LibraryPath, move.BackupPath, move.StagingPath, move.RollbackPath, OwnerPath(move) })
            SkillLibraryPath.CheckPhysicalChain(path);
    }

    private static void AssertSubset(Inventory subset, Inventory source, string path)
    {
        var original = source.Entries.ToDictionary(entry => entry.Relative, StringComparer.Ordinal);
        if (subset.Entries.Any(entry => !original.TryGetValue(entry.Relative, out var expected) || expected != entry))
            throw new IOException($"A staged file is different from the original: {path}");
    }

    private static void CopyMissingFiles(string staged, string identity, string source, Inventory inventory)
    {
        foreach (var entry in inventory.Entries)
        {
            AssertIdentity(staged, identity);
            var from = Path.Combine(source, entry.Relative);
            var to = Path.Combine(staged, entry.Relative);
            SkillLibraryPath.CheckPhysicalChain(from);
            SkillLibraryPath.CheckPhysicalChain(to);
            if (Exists(to)) continue;
            if (entry.Directory)
            {
                Directory.CreateDirectory(to);
                continue;
            }
            var temp = staged + ".file-" + Guid.NewGuid().ToString("N");
            using (var input = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.WriteThrough))
            {
                if (input.Length != entry.Length) throw new IOException($"Source file length changed: {from}");
                input.CopyTo(output);
                output.Flush(flushToDisk: true);
            }
            if (HashFile(temp, entry.Length) != entry.Hash) throw new IOException($"Source file contents changed: {from}");
            SkillLibraryPath.CheckPhysicalChain(to);
            AssertIdentity(staged, identity);
            File.Move(temp, to);
        }
    }

    private static void CreatePlainParent(string path)
    {
        var parent = Path.GetDirectoryName(path) ?? throw new IOException("A recovery directory must have a parent.");
        SkillLibraryPath.CheckPhysicalChain(parent);
        Directory.CreateDirectory(parent);
        SkillLibraryPath.CheckPhysicalChain(parent);
    }

    private static Inventory TakeInventory(string root)
    {
        SkillLibraryPath.CheckPhysicalChain(root);
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException(root);
        var entries = new List<Entry>();
        long bytes = 0;
        void Scan(string parent, int depth)
        {
            if (depth > 64) throw new IOException($"Skill folder nesting is too deep: {root}");
            foreach (var child in Directory.EnumerateFileSystemEntries(parent).Take(LocalSkillStore.MaximumResourceFiles + 1).Order(StringComparer.Ordinal))
            {
                if (entries.Count >= LocalSkillStore.MaximumResourceFiles) throw new IOException($"Too many skill resources: {root}");
                SkillLibraryPath.CheckPhysicalChain(child);
                var relative = Path.GetRelativePath(root, child);
                if (Directory.Exists(child))
                {
                    entries.Add(new(relative, true, 0, string.Empty));
                    Scan(child, depth + 1);
                    continue;
                }
                var length = new FileInfo(child).Length;
                bytes = checked(bytes + length);
                if (bytes > LocalSkillStore.MaximumImportedSkillBytes) throw new IOException($"Skill resources exceed the size limit: {root}");
                entries.Add(new(relative, false, length, HashFile(child, length)));
            }
        }
        Scan(root, 0);
        using var index = new MemoryStream();
        using (var writer = new BinaryWriter(index, Encoding.UTF8, leaveOpen: true))
        {
            foreach (var entry in entries)
            {
                writer.Write(entry.Relative);
                writer.Write(entry.Directory);
                writer.Write(entry.Length);
                writer.Write(entry.Hash);
            }
        }
        return new(entries.ToArray(), Convert.ToHexString(SHA256.HashData(index.GetBuffer().AsSpan(0, (int)index.Length))));
    }

    private static string HashFile(string path, long expected)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan);
        if (stream.Length != expected) throw new IOException($"Skill resource changed while reading: {path}");
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static bool Exists(string path) => SkillMappingNativeFileSystem.TryGetAttributes(path) is not null;
    private static string OwnerPath(SkillLibraryMove move) => move.StagingPath + ".owner";
    private static string ReadOwner(SkillLibraryMove move)
    {
        var path = OwnerPath(move);
        SkillLibraryPath.CheckPhysicalChain(path);
        return Encoding.ASCII.GetString(Utf8ConfigFileIo.ReadBounded(path, 64, "migration ownership record"));
    }
    private static void AssertPublishedCopy(SkillLibraryMove move, string path)
    {
        AssertIdentity(path, ReadOwner(move));
        AssertFingerprint(path, move.Fingerprint);
    }
    private static void AssertIdentity(string path, string identity)
    {
        if (SkillDirectoryIdentity.GetPhysicalDirectoryIdentity(path) != identity)
            throw new IOException($"Skill directory identity changed: {path}");
    }
    private static void AssertFingerprint(string path, string fingerprint)
    {
        if (TakeInventory(path).Hash != fingerprint) throw new IOException($"Skill resource contents changed: {path}");
    }
}
