using LLMGateway.Core.Inspirations;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Server.Mcp;
using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace LLMGateway.Tests;

public sealed class SqliteInspirationRepositoryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "LLMGateway.Inspirations.Tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Item_review_and_archive_round_trip_preserves_the_original_idea()
    {
        var directories = new LocalAppDataDirectoryProvider("GatewayData", _root);
        var repository = new SqliteInspirationRepository(directories);
        await repository.InitializeAsync();

        var created = await repository.CreateAsync(InspirationWorkspace.Local, "  标题  ", "  原始灵感正文\n第二行  ", InspirationPriority.P1);
        Assert.Equal("标题", created.Title);
        Assert.Equal("原始灵感正文\n第二行", created.Body);
        Assert.Equal("标题", created.DisplayTitle);
        Assert.Equal(InspirationReviewState.None, created.Review.State);

        var reviewed = await repository.SetReviewAsync(InspirationWorkspace.Local, created.Id,
            new InspirationReview(InspirationReviewState.Reviewed, "建议先验证最小闭环。", InspirationPriority.P2, "review-model", DateTime.UtcNow, null));
        Assert.Equal("原始灵感正文\n第二行", reviewed!.Body);
        Assert.Equal(InspirationPriority.P1, reviewed.Priority);
        Assert.Equal(InspirationPriority.P2, reviewed.Review.SuggestedPriority);

        var edited = await repository.UpdateAsync(InspirationWorkspace.Local, created.Id, null, "修改后的原文", InspirationPriority.P0, true);
        Assert.Null(edited!.Title);
        Assert.Equal("修改后的原文", edited.Body);
        Assert.Equal("修改后的原文", edited.DisplayTitle);
        Assert.Equal(InspirationPriority.P0, edited.Priority);
        Assert.Equal(InspirationPriority.P2, edited.Review.SuggestedPriority);
        Assert.True(edited.IsReviewing);

        Assert.NotNull(await repository.ArchiveAsync(InspirationWorkspace.Local, created.Id));
        Assert.Empty(await repository.ListAsync(InspirationWorkspace.Local));
        Assert.Single(await repository.ListAsync(InspirationWorkspace.Local, includeArchived: true));
        Assert.NotNull(await repository.RestoreAsync(InspirationWorkspace.Local, created.Id));
        var restored = Assert.Single(await repository.ListAsync(InspirationWorkspace.Local));
        Assert.Equal(InspirationReviewState.Reviewed, restored.Review.State);
        Assert.Equal("修改后的原文", restored.Body);
    }

    [Fact]
    public async Task Completing_review_applies_the_model_priority_without_changing_the_original_text()
    {
        var repository = new SqliteInspirationRepository(new LocalAppDataDirectoryProvider("GatewayData", _root));
        await repository.InitializeAsync();
        var created = await repository.CreateAsync(InspirationWorkspace.Local, "标题", "原始内容", InspirationPriority.P1);

        var completed = await repository.CompleteReviewAsync(InspirationWorkspace.Local, created.Id,
            created.UpdatedAtUtc,
            new InspirationReview(InspirationReviewState.Reviewed, "建议先验证。", InspirationPriority.P2,
                "review-model", DateTime.UtcNow, null),
            InspirationPriority.P2);

        Assert.NotNull(completed);
        Assert.Equal("标题", completed.Title);
        Assert.Equal("原始内容", completed.Body);
        Assert.Equal(InspirationPriority.P2, completed.Priority);
        Assert.Equal(InspirationPriority.P2, completed.Review.SuggestedPriority);
        Assert.Equal(InspirationReviewState.Reviewed, completed.Review.State);
        Assert.True(completed.UpdatedAtUtc > created.UpdatedAtUtc);
    }

    [Fact]
    public async Task Completing_review_with_no_priority_decision_preserves_the_current_priority()
    {
        var repository = new SqliteInspirationRepository(new LocalAppDataDirectoryProvider("GatewayData", _root));
        await repository.InitializeAsync();
        var created = await repository.CreateAsync(InspirationWorkspace.Local, "标题", "原始内容", InspirationPriority.P3);

        var completed = await repository.CompleteReviewAsync(InspirationWorkspace.Local, created.Id,
            created.UpdatedAtUtc,
            new InspirationReview(InspirationReviewState.Reviewed, "建议稍后处理。", null,
                "review-model", DateTime.UtcNow, null),
            priority: null);

        Assert.NotNull(completed);
        Assert.Equal(InspirationPriority.P3, completed.Priority);
        Assert.Null(completed.Review.SuggestedPriority);
    }

    [Fact]
    public async Task Completing_review_rejects_a_stale_result_without_overwriting_a_user_priority_change()
    {
        var repository = new SqliteInspirationRepository(new LocalAppDataDirectoryProvider("GatewayData", _root));
        await repository.InitializeAsync();
        var created = await repository.CreateAsync(InspirationWorkspace.Local, "标题", "原始内容", InspirationPriority.P1);
        var edited = await repository.UpdateAsync(InspirationWorkspace.Local, created.Id,
            created.Title, created.Body, InspirationPriority.P0, isReviewing: false);

        var completed = await repository.CompleteReviewAsync(InspirationWorkspace.Local, created.Id,
            created.UpdatedAtUtc,
            new InspirationReview(InspirationReviewState.Reviewed, "旧结果", InspirationPriority.P3,
                "review-model", DateTime.UtcNow, null),
            InspirationPriority.P3);

        Assert.Null(completed);
        var latest = await repository.GetAsync(InspirationWorkspace.Local, created.Id);
        Assert.NotNull(latest);
        Assert.Equal(InspirationPriority.P0, latest.Priority);
        Assert.Equal(edited!.UpdatedAtUtc, latest.UpdatedAtUtc);
        Assert.Equal(InspirationReviewState.None, latest.Review.State);
        Assert.Equal(string.Empty, latest.Review.Text);
    }

    [Fact]
    public async Task Workspace_isolation_and_priority_order_are_applied_by_the_repository()
    {
        var repository = new SqliteInspirationRepository(new LocalAppDataDirectoryProvider("GatewayData", _root));
        await repository.InitializeAsync();
        var low = await repository.CreateAsync("workspace-a", "Later", "later", InspirationPriority.P3);
        var high = await repository.CreateAsync("workspace-a", "First", "first", InspirationPriority.P0);
        await repository.CreateAsync("workspace-b", "Other workspace", "secret", InspirationPriority.P0);
        await repository.UpdateAsync("workspace-a", low.Id, low.Title, low.Body, low.Priority, isReviewing: true);

        var ordered = await repository.ListAsync("workspace-a");
        Assert.Equal([low.Id, high.Id], ordered.Select(item => item.Id));
        Assert.Null(await repository.GetAsync("workspace-b", high.Id));
        Assert.DoesNotContain("Other workspace", ordered.Select(item => item.DisplayTitle));
    }

    [Fact]
    public async Task Attachments_reject_unsupported_types_paths_and_excessive_sizes()
    {
        var directories = new LocalAppDataDirectoryProvider("GatewayData", _root);
        var repository = new SqliteInspirationRepository(directories);
        await repository.InitializeAsync();
        var item = await repository.CreateAsync(InspirationWorkspace.Local, null, "image idea");

        await Assert.ThrowsAsync<ArgumentException>(() => repository.AddAttachmentAsync(
            InspirationWorkspace.Local, item.Id, "x.svg", $"inspirations/{item.Id}/x.svg", "image/svg+xml", 128));
        await Assert.ThrowsAsync<ArgumentException>(() => repository.AddAttachmentAsync(
            InspirationWorkspace.Local, item.Id, "x.png", "inspirations/../escape.png", "image/png", 128));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => repository.AddAttachmentAsync(
            InspirationWorkspace.Local, item.Id, "x.png", $"inspirations/{item.Id}/x.png", "image/png", SqliteInspirationRepository.MaximumAttachmentBytes + 1));

        var attachment = await repository.AddAttachmentAsync(
            InspirationWorkspace.Local, item.Id, "x.png", $"inspirations/{item.Id}/x.png", "image/png", 512);
        Assert.Equal("image/png", attachment!.MediaType);
        Assert.Equal(512, attachment.Length);
        Assert.Equal("inspirations/" + item.Id + "/x.png", attachment.RelativePath);
        Assert.True(await repository.RemoveAttachmentAsync(InspirationWorkspace.Local, item.Id, attachment.Id));
        Assert.Empty((await repository.GetAsync(InspirationWorkspace.Local, item.Id))!.Attachments);
    }

    [Fact]
    public async Task Concurrent_database_initialization_is_serialized_and_safe()
    {
        var directories = new LocalAppDataDirectoryProvider("GatewayData", _root);
        var inspiration = new SqliteInspirationRepository(directories);
        var configuration = new SqliteGatewayConfigurationRepository(directories);

        await Task.WhenAll(inspiration.InitializeAsync(), configuration.InitializeAsync());
        var saved = await inspiration.CreateAsync(InspirationWorkspace.Local, "Concurrent", "Migration finished safely.");
        Assert.Equal("Migration finished safely.", saved.Body);
    }

    [Fact]
    public async Task Mcp_tool_saves_agent_origin_items_into_the_same_local_store()
    {
        var repository = new SqliteInspirationRepository(new LocalAppDataDirectoryProvider("GatewayData", _root));
        await repository.InitializeAsync();
        var tool = new InspirationTools(repository);

        var result = await tool.CreateInspirationAsync("Agent-captured idea", "MCP title", "p2");
        using var document = JsonDocument.Parse(result);
        var id = document.RootElement.GetProperty("id").GetString()!;
        var item = await repository.GetAsync(InspirationWorkspace.Local, id);

        Assert.Equal("agent", item!.Source);
        Assert.Equal("MCP title", item.Title);
        Assert.Equal(InspirationPriority.P2, item.Priority);
        Assert.Equal("Agent-captured idea", item.Body);
        await Assert.ThrowsAsync<InvalidOperationException>(() => tool.CreateInspirationAsync("Invalid priority", priority: "P9"));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
