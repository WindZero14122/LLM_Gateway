using System.Text;
using LLMGateway.App;

namespace LLMGateway.Tests;

public sealed class LocalProjectFileSourceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "LLMGateway.FileSource.Tests", Guid.NewGuid().ToString("N"));
    private readonly LocalProjectFileSource _source = new();

    public LocalProjectFileSourceTests() => Directory.CreateDirectory(_root);

    [Fact]
    public async Task Directory_snapshot_lists_directories_first_with_stable_ordering()
    {
        Directory.CreateDirectory(Path.Combine(_root, "zeta"));
        Directory.CreateDirectory(Path.Combine(_root, "alpha"));
        await File.WriteAllTextAsync(Path.Combine(_root, "b.txt"), "b");
        await File.WriteAllTextAsync(Path.Combine(_root, "A.txt"), "a");

        var snapshot = await _source.ReadDirectoryAsync(_root, string.Empty, CancellationToken.None);

        Assert.Equal(["alpha", "zeta", "A.txt", "b.txt"], snapshot.Entries.Select(entry => entry.Name));
        Assert.Equal([ProjectFileEntryKind.Directory, ProjectFileEntryKind.Directory,
            ProjectFileEntryKind.File, ProjectFileEntryKind.File], snapshot.Entries.Select(entry => entry.Kind));
        Assert.False(snapshot.EnumerationTruncated);
    }

    [Fact]
    public async Task Utf8_text_preview_reports_truncation_and_keeps_valid_text()
    {
        await File.WriteAllTextAsync(Path.Combine(_root, "note.md"), "# title\nbody", new UTF8Encoding(false));
        var preview = await _source.ReadPreviewAsync(_root, "note.md", CancellationToken.None);
        Assert.Equal(ProjectFilePreviewKind.Markdown, preview.Kind);
        Assert.Equal("# title\nbody", preview.Text);
        Assert.False(preview.Truncated);
    }

    [Fact]
    public async Task Utf16_with_bom_preview_is_decoded()
    {
        var path = Path.Combine(_root, "utf16.txt");
        await File.WriteAllTextAsync(path, "hello", new UnicodeEncoding(bigEndian: false, byteOrderMark: true));
        var preview = await _source.ReadPreviewAsync(_root, "utf16.txt", CancellationToken.None);
        Assert.Equal(ProjectFilePreviewKind.Text, preview.Kind);
        Assert.Equal("hello", preview.Text);
    }

    [Fact]
    public async Task Binary_content_falls_back_to_metadata_instead_of_mojibake()
    {
        var bytes = new byte[] { 0x00, 0x01, 0x02, 0xFF, 0xFE, 0x00, 0x42 };
        await File.WriteAllBytesAsync(Path.Combine(_root, "blob.txt"), bytes);
        var preview = await _source.ReadPreviewAsync(_root, "blob.txt", CancellationToken.None);
        Assert.Equal(ProjectFilePreviewKind.Metadata, preview.Kind);
        Assert.NotNull(preview.Warning);
    }

    [Fact]
    public async Task Missing_file_is_reported_as_metadata_with_a_warning()
    {
        var preview = await _source.ReadPreviewAsync(_root, "missing.txt", CancellationToken.None);
        Assert.Equal(ProjectFilePreviewKind.Metadata, preview.Kind);
        Assert.Contains("不存在", preview.Warning);
    }

    [Fact]
    public async Task Oversized_text_is_truncated_to_the_preview_limit()
    {
        var content = new string('a', LocalProjectFileSource.MaxPreviewCharacters + 512);
        await File.WriteAllTextAsync(Path.Combine(_root, "large.txt"), content, new UTF8Encoding(false));
        var preview = await _source.ReadPreviewAsync(_root, "large.txt", CancellationToken.None);
        Assert.Equal(ProjectFilePreviewKind.Text, preview.Kind);
        Assert.True(preview.Truncated);
        Assert.Equal(LocalProjectFileSource.MaxPreviewCharacters, preview.Text!.Length);
    }

    [Fact]
    public async Task Cancellation_is_observed()
    {
        await File.WriteAllTextAsync(Path.Combine(_root, "cancel.txt"), "data");
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _source.ReadDirectoryAsync(_root, string.Empty, cts.Token));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
