using LLMGateway.Core.Inspirations;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Server.Mcp;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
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
    public async Task Priority_stage_saves_partial_body_conditionally_and_persists_decision_metadata()
    {
        var repository = new SqliteInspirationRepository(new LocalAppDataDirectoryProvider("GatewayData", _root));
        await repository.InitializeAsync();
        var created = await repository.CreateAsync(InspirationWorkspace.Local, "标题", "原始内容", InspirationPriority.P3);
        const string metadata = "{\"engine\":\"openai_decisions\",\"confidence\":0.42}";

        var partial = await repository.SetReviewForUnmodifiedItemAsync(
            InspirationWorkspace.Local,
            created.Id,
            created.UpdatedAtUtc,
            new InspirationReview(InspirationReviewState.PriorityReviewing, "已生成正文", null,
                "review-model", null, null));

        Assert.NotNull(partial);
        Assert.Equal(InspirationReviewState.PriorityReviewing, partial.Review.State);
        Assert.Equal("已生成正文", partial.Review.Text);
        Assert.Equal(InspirationPriority.P3, partial.Priority);

        var completed = await repository.CompleteReviewAsync(
            InspirationWorkspace.Local,
            created.Id,
            created.UpdatedAtUtc,
            new InspirationReview(InspirationReviewState.PriorityNeedsConfirmation, "已生成正文",
                InspirationPriority.P2, "review-model", DateTime.UtcNow, null, metadata),
            priority: null);

        Assert.NotNull(completed);
        Assert.Equal(InspirationPriority.P3, completed.Priority);
        Assert.Equal(InspirationPriority.P2, completed.Review.SuggestedPriority);
        Assert.Equal(InspirationReviewState.PriorityNeedsConfirmation, completed.Review.State);
        Assert.Equal(metadata, completed.Review.PriorityDecisionMetadataJson);
    }

    [Fact]
    public async Task Conditional_partial_review_write_rejects_an_item_changed_after_body_request_started()
    {
        var repository = new SqliteInspirationRepository(new LocalAppDataDirectoryProvider("GatewayData", _root));
        await repository.InitializeAsync();
        var created = await repository.CreateAsync(InspirationWorkspace.Local, "标题", "原始内容", InspirationPriority.P1);
        await repository.UpdateAsync(InspirationWorkspace.Local, created.Id, created.Title, "新正文", InspirationPriority.P0, false);

        var partial = await repository.SetReviewForUnmodifiedItemAsync(
            InspirationWorkspace.Local,
            created.Id,
            created.UpdatedAtUtc,
            new InspirationReview(InspirationReviewState.PriorityReviewing, "旧正文评审", null,
                "review-model", null, null));

        Assert.Null(partial);
        var latest = await repository.GetAsync(InspirationWorkspace.Local, created.Id);
        Assert.Equal("新正文", latest!.Body);
        Assert.Equal(InspirationReviewState.None, latest.Review.State);
        Assert.Equal(string.Empty, latest.Review.Text);
    }

    [Fact]
    public async Task Adding_or_removing_an_attachment_invalidates_an_inflight_review_snapshot()
    {
        var repository = new SqliteInspirationRepository(new LocalAppDataDirectoryProvider("GatewayData", _root));
        await repository.InitializeAsync();
        var created = await repository.CreateAsync(InspirationWorkspace.Local, "标题", "含图片的想法");
        var attachment = await repository.AddAttachmentAsync(
            InspirationWorkspace.Local, created.Id, "idea.png", $"inspirations/{created.Id}/idea.png", "image/png", 4);

        Assert.NotNull(attachment);
        var afterAdd = await repository.GetAsync(InspirationWorkspace.Local, created.Id);
        Assert.True(afterAdd!.UpdatedAtUtc > created.UpdatedAtUtc);
        Assert.Null(await repository.SetReviewForUnmodifiedItemAsync(
            InspirationWorkspace.Local, created.Id, created.UpdatedAtUtc,
            new InspirationReview(InspirationReviewState.PriorityReviewing, "旧正文", null, "model", null, null)));

        Assert.True(await repository.RemoveAttachmentAsync(InspirationWorkspace.Local, created.Id, attachment.Id));
        var afterRemove = await repository.GetAsync(InspirationWorkspace.Local, created.Id);
        Assert.True(afterRemove!.UpdatedAtUtc > afterAdd.UpdatedAtUtc);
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
    public async Task Applying_a_suggested_priority_uses_compare_and_set_without_rewriting_item_content()
    {
        var repository = new SqliteInspirationRepository(new LocalAppDataDirectoryProvider("GatewayData", _root));
        await repository.InitializeAsync();
        var created = await repository.CreateAsync(InspirationWorkspace.Local, "标题", "旧正文", InspirationPriority.P1);
        var withReview = await repository.SetReviewAsync(InspirationWorkspace.Local, created.Id,
            new InspirationReview(InspirationReviewState.PrioritySuggestionReady, "评审正文", InspirationPriority.P2,
                "decision-model", DateTime.UtcNow, null));
        var changed = await repository.UpdateAsync(InspirationWorkspace.Local, created.Id,
            "新标题", "新正文", InspirationPriority.P0, isReviewing: false);

        var staleApply = await repository.SetPriorityForUnmodifiedItemAsync(
            InspirationWorkspace.Local, created.Id, withReview!.UpdatedAtUtc, InspirationPriority.P2);
        var applied = await repository.SetPriorityForUnmodifiedItemAsync(
            InspirationWorkspace.Local, created.Id, changed!.UpdatedAtUtc, InspirationPriority.P3);

        Assert.Null(staleApply);
        Assert.NotNull(applied);
        Assert.Equal("新标题", applied.Title);
        Assert.Equal("新正文", applied.Body);
        Assert.Equal(InspirationPriority.P3, applied.Priority);
        Assert.True(applied.UpdatedAtUtc > changed.UpdatedAtUtc);
        Assert.Equal(InspirationReviewState.PrioritySuggestionReady, applied.Review.State);
        Assert.Equal(InspirationPriority.P2, applied.Review.SuggestedPriority);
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
    public async Task Purging_expired_archives_removes_dependent_rows_and_files_but_keeps_recent_and_active_items()
    {
        var directories = new LocalAppDataDirectoryProvider("GatewayData", _root);
        var repository = new SqliteInspirationRepository(directories);
        await repository.InitializeAsync();

        const string expiredWorkspace = "workspace-expired";
        var expired = await repository.CreateAsync(expiredWorkspace, "过期归档", "应被清理");
        var attachment = await repository.AddAttachmentAsync(
            expiredWorkspace, expired.Id, "idea.png", $"inspirations/{expired.Id}/idea.png", "image/png", 3);
        Assert.NotNull(attachment);
        var attachmentPath = directories.GetFilePath(attachment!.RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(attachmentPath)!);
        await File.WriteAllBytesAsync(attachmentPath, [1, 2, 3]);
        await repository.ArchiveAsync(expiredWorkspace, expired.Id);

        var recent = await repository.CreateAsync(InspirationWorkspace.Local, "近期归档", "应保留且可恢复");
        await repository.ArchiveAsync(InspirationWorkspace.Local, recent.Id);
        var active = await repository.CreateAsync(InspirationWorkspace.Local, "活动灵感", "不参与归档清理");

        var utcNow = new DateTime(2026, 9, 25, 12, 0, 0, DateTimeKind.Utc);
        var cutoffUtc = InspirationArchivePolicy.GetExpiryCutoffUtc(utcNow);
        var options = new DbContextOptionsBuilder<GatewayDbContext>()
            .UseSqlite($"Data Source={directories.GetFilePath("gateway.db")}")
            .Options;
        await using (var db = new GatewayDbContext(options))
        {
            await db.Database.ExecuteSqlRawAsync(
                "UPDATE inspiration_items SET ArchivedAtUtc = {0} WHERE Id = {1}",
                cutoffUtc.AddTicks(-1), expired.Id);
            await db.Database.ExecuteSqlRawAsync(
                "UPDATE inspiration_items SET ArchivedAtUtc = {0} WHERE Id = {1}",
                cutoffUtc.AddTicks(1), recent.Id);
        }

        Assert.Equal(1, await repository.PurgeExpiredArchivedAsync(utcNow));
        Assert.Equal(0, await repository.PurgeExpiredArchivedAsync(utcNow));
        Assert.Null(await repository.GetAsync(expiredWorkspace, expired.Id));
        Assert.False(File.Exists(attachmentPath));
        Assert.NotNull(await repository.GetAsync(InspirationWorkspace.Local, active.Id));

        var retained = await repository.GetAsync(InspirationWorkspace.Local, recent.Id);
        Assert.NotNull(retained);
        Assert.NotNull(retained!.ArchivedAtUtc);
        Assert.NotNull(await repository.RestoreAsync(InspirationWorkspace.Local, recent.Id));

        await using var verificationDb = new GatewayDbContext(options);
        Assert.False(await verificationDb.InspirationReviews.AnyAsync(row => row.ItemId == expired.Id));
        Assert.False(await verificationDb.InspirationAttachments.AnyAsync(row => row.ItemId == expired.Id));
        Assert.True(await verificationDb.InspirationReviews.AnyAsync(row => row.ItemId == recent.Id));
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

    [Fact]
    public async Task SetReviewingBatchAsync_updates_active_items_idempotently_and_skips_archived()
    {
        var directories = new LocalAppDataDirectoryProvider("GatewayData", _root);
        var repository = new SqliteInspirationRepository(directories);
        await repository.InitializeAsync();

        var item1 = await repository.CreateAsync(InspirationWorkspace.Local, "Item 1", "Body 1");
        var item2 = await repository.CreateAsync(InspirationWorkspace.Local, "Item 2", "Body 2");
        var item3 = await repository.CreateAsync(InspirationWorkspace.Local, "Item 3", "Body 3");
        var otherWorkspaceItem = await repository.CreateAsync("other-workspace", "Item Other", "Body Other");

        await repository.UpdateAsync(InspirationWorkspace.Local, item2.Id, item2.Title, item2.Body, item2.Priority, isReviewing: true);
        await repository.ArchiveAsync(InspirationWorkspace.Local, item3.Id);

        var updatedCount = await repository.SetReviewingBatchAsync(
            InspirationWorkspace.Local,
            [item1.Id, item2.Id, item3.Id, otherWorkspaceItem.Id, "non-existent-id"],
            isReviewing: true);

        Assert.Equal(1, updatedCount);

        var refreshed1 = await repository.GetAsync(InspirationWorkspace.Local, item1.Id);
        var refreshed2 = await repository.GetAsync(InspirationWorkspace.Local, item2.Id);
        var refreshed3 = (await repository.ListAsync(InspirationWorkspace.Local, includeArchived: true)).Single(i => i.Id == item3.Id);
        var refreshedOther = await repository.GetAsync("other-workspace", otherWorkspaceItem.Id);

        Assert.True(refreshed1!.IsReviewing);
        Assert.True(refreshed2!.IsReviewing);
        Assert.False(refreshed3.IsReviewing);
        Assert.False(refreshedOther!.IsReviewing);

        var secondRunCount = await repository.SetReviewingBatchAsync(
            InspirationWorkspace.Local,
            [item1.Id, item2.Id],
            isReviewing: true);
        Assert.Equal(0, secondRunCount);

        var unsetCount = await repository.SetReviewingBatchAsync(
            InspirationWorkspace.Local,
            [item1.Id, item2.Id],
            isReviewing: false);
        Assert.Equal(2, unsetCount);

        var refreshedUnset1 = await repository.GetAsync(InspirationWorkspace.Local, item1.Id);
        var refreshedUnset2 = await repository.GetAsync(InspirationWorkspace.Local, item2.Id);
        Assert.False(refreshedUnset1!.IsReviewing);
        Assert.False(refreshedUnset2!.IsReviewing);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
