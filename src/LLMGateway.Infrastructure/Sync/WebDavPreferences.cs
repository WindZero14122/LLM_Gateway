using System.Net;
using System.Text;
using System.Text.Json;
using LLMGateway.Core.Sync;
using LLMGateway.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace LLMGateway.Infrastructure.Sync;

// Optional sibling journal: legacy writers replace the base snapshot, never this head.
// Each commit is immutable; the local baseline is a separate SyncSpaces row in the same DB.
internal static class WebDavPreferences
{
    internal const string Domain = "extensions/preferences-v1";
    internal const string Background = "MainWindow.BackgroundMode";
    internal static readonly string[] Keys = ["Appearance.Theme", "MainWindow.MaterialStyle", Background,
        "Inspiration.HiddenTabs", "Inspiration.TabOrder", "Inspiration.ShowOpenAiOAuthQuota", "Inspiration.ShowGoogleOAuthQuota"];
    private static readonly string[] Tabs = ["inspiration", "files", "cost", "browser", "terminal", "tasks"];

    private static bool Valid(string key, string value) => key switch
    {
        "Appearance.Theme" => value is "system" or "light" or "dark",
        "MainWindow.MaterialStyle" => value is "mica" or "frosted-glass" or "liquid-glass",
        Background => value is "default" or "liquid-rainbow",
        "Inspiration.HiddenTabs" or "Inspiration.TabOrder" => ValidTabs(value, key == "Inspiration.HiddenTabs"),
        "Inspiration.ShowOpenAiOAuthQuota" or "Inspiration.ShowGoogleOAuthQuota" => value is "true" or "false",
        _ => false,
    };

    private static bool ValidTabs(string value, bool hidden)
    {
        if (value == "") return true; // explicit reset
        if (value.Length > 64) return false;
        var ids = value.Split(hidden ? ',' : '|');
        return ids.All(id => Tabs.Contains(id)) && ids.Distinct().Count() == ids.Length &&
            (!hidden || ids.Length < Tabs.Length);
    }

    private static bool Equal(Dictionary<string,string> a, Dictionary<string,string> b) =>
        a.Count == b.Count && a.All(p => b.GetValueOrDefault(p.Key) == p.Value);

    private static bool ValidId(string? id) => id is { Length: 32 } && id.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    private static byte[] Aad(string space, string objectId) => Encoding.UTF8.GetBytes($"{space}/{Domain}/{objectId}");

    private static Dictionary<string,string> Decode(byte[] encoded)
    {
        using var doc = JsonDocument.Parse(encoded);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 2 ||
            !root.TryGetProperty("version", out var v) || v.GetInt32() != 1 ||
            !root.TryGetProperty("values", out var values) || values.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("不支持的偏好同步版本或格式。");
        var result = new Dictionary<string,string>(StringComparer.Ordinal);
        foreach (var p in values.EnumerateObject())
            if (p.Value.ValueKind != JsonValueKind.String || p.Value.GetString() is not {} s ||
                !Valid(p.Name, s) || !result.TryAdd(p.Name, s))
                throw new InvalidDataException("云端偏好包含未知或无效的设置，未覆盖。");
        return result;
    }

    private sealed record CapturedSetting(string Value, long Ticks);
    private sealed record Publication(string Id, Dictionary<string,CapturedSetting> Captured, HashSet<string> ExplicitEdits);

    internal static async Task<int> SyncAsync(GatewayDbContext db, WebDavSyncTransport dav, string space,
        string localSpaceKey, byte[] key, CancellationToken ct)
    {
        var root = $"LLMGateway/{space}";
        var dir = $"{root}/{Domain}";
        var headPath = dir + "/head.bin";
        foreach (var path in new[] { root + "/extensions", dir, dir + "/commits" })
            if (!await dav.CreateDirectoryAsync(path, ct)) throw new IOException("无法创建偏好同步目录。");

        var baselineKey = localSpaceKey + ":" + Domain;
        async Task<Dictionary<string,AppSettingRow>> ReadRows() =>
            await db.AppSettings.AsNoTracking().Where(s => Keys.Contains(s.Key)).ToDictionaryAsync(s => s.Key, ct);
        var originalRows = await ReadRows();
        var original = originalRows.ToDictionary(p => p.Key, p => p.Value.Value, StringComparer.Ordinal);
        async Task<bool> LocalUnchanged()
        {
            var current = await ReadRows();
            return current.Count == originalRows.Count && originalRows.All(p =>
                current.TryGetValue(p.Key, out var row) && row.Value == p.Value.Value && row.UpdatedAtUtc == p.Value.UpdatedAtUtc);
        }
        var scopedPrefix = baselineKey + ":";
        var open = await db.SyncConflicts.Where(c => c.UnitKind == nameof(SyncUnitKind.PortablePreference) &&
            !c.ResolutionApplied && c.UnitKey.StartsWith(scopedPrefix)).ToListAsync(ct);
        var baseline = await db.SyncSpaces.AsNoTracking().SingleOrDefaultAsync(s => s.SpaceId == baselineKey, ct);
        var oldId = baseline?.LastAppliedCommitId;
        var pending = await db.SyncPendingPublications.AsNoTracking().SingleOrDefaultAsync(s => s.CommitId == baselineKey, ct);
        string? expectedReceipt = pending?.PayloadRef;
        var receipt = expectedReceipt == null ? null : JsonSerializer.Deserialize<Publication>(expectedReceipt)
            ?? throw new InvalidDataException("本机待发布记录无法读取。");
        if (receipt != null && (!ValidId(receipt.Id) || receipt.Captured == null || receipt.ExplicitEdits == null || receipt.ExplicitEdits.Any(k => !Keys.Contains(k)) ||
            receipt.Captured.Any(p => p.Value == null || (!Valid(p.Key,p.Value.Value) && !(p.Key == Background && p.Value.Value == "local-image"))))) throw new InvalidDataException("本机待发布记录无效。");
        async Task CheckLocalJournal()
        {
            var latestId = await db.SyncSpaces.AsNoTracking().Where(s => s.SpaceId == baselineKey).Select(s => s.LastAppliedCommitId).SingleOrDefaultAsync(ct);
            var latestReceipt = await db.SyncPendingPublications.AsNoTracking().Where(s => s.CommitId == baselineKey).Select(s => s.PayloadRef).SingleOrDefaultAsync(ct);
            if (latestId != oldId || latestReceipt != expectedReceipt || !await LocalUnchanged())
                throw new IOException("同步时本机偏好或基线已变化，请重试。");
        }
        async Task<Dictionary<string,string>> Read(string id)
        {
            if (!ValidId(id)) throw new InvalidDataException("偏好同步版本标识无效。");
            var file = await dav.GetFileAsync($"{dir}/commits/{id}.bin", WebDavObjectKind.Preferences, ct);
            if (!file.Success || file.Content is null) throw new IOException("无法读取偏好同步版本。");
            return Decode(SyncVaultCrypto.DecryptBytes(file.Content, key, Aad(space, id)));
        }
        var head = await dav.GetFileAsync(headPath, WebDavObjectKind.Head, ct);
        string? headId = null;
        if (head.Success)
        {
            if (!System.Net.Http.Headers.EntityTagHeaderValue.TryParse(head.ETag, out var tag) ||
                tag.IsWeak || tag.Tag == "*" || head.Content is null) throw new IOException("偏好同步缺少强 ETag 或版本头。");
            headId = Encoding.UTF8.GetString(SyncVaultCrypto.DecryptBytes(head.Content, key, Aad(space, "head")));
            if (!ValidId(headId)) throw new InvalidDataException("偏好同步版本标识无效。");
        }
        else if (head.StatusCode != HttpStatusCode.NotFound || baseline is not null)
            throw new IOException("未能读取原有偏好同步头；未重新初始化。");

        var remote = headId is null ? new() : await Read(headId);
        var prior = oldId is null ? new() : oldId == headId ? remote : await Read(oldId);
        var merged = new Dictionary<string,string>(remote, StringComparer.Ordinal);
        var explicitEdits = new HashSet<string>(StringComparer.Ordinal);
        var conflicts = new List<string>();
        var currentConflicts = new HashSet<SyncConflictRow>();
        foreach (var k in Keys)
        {
            var l = original.GetValueOrDefault(k);
            var b = prior.GetValueOrDefault(k);
            var r = remote.GetValueOrDefault(k);
            if (k == Background && l == "local-image") l = null; // retain device-local override below
            if (l != null && !Valid(k, l)) throw new InvalidDataException("本机偏好值无法识别：" + k);
            // Absence is unknown, never a request to delete a peer's settings.
            // A prior conditional PUT may already have become visible without a local acknowledgement.
            // Treat post-capture edits (even edits back to the old value) as explicit intent on retry.
            var editedAfterCapture = l != null && receipt != null &&
                (receipt.ExplicitEdits.Contains(k) || !receipt.Captured.TryGetValue(k, out var captured) ||
                 captured.Value != l || captured.Ticks != originalRows[k].UpdatedAtUtc.Ticks);
            if (l != null && (l != b || editedAfterCapture)) explicitEdits.Add(k);
            if (l != null && r != null && l != r && (l != b || editedAfterCapture) && r != b)
            {
                var stamp = originalRows[k].UpdatedAtUtc.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture);
                var entry = open.FirstOrDefault(c => c.UnitKey == scopedPrefix + k && c.BaseRevision == oldId &&
                    c.RemoteRevision == headId && c.LocalRevision == stamp && c.LocalSummary == l && c.RemoteSummary == r);
                if (entry == null)
                {
                    entry = new SyncConflictRow { ConflictId = Guid.NewGuid().ToString("N"),
                        UnitKind = nameof(SyncUnitKind.PortablePreference), UnitKey = scopedPrefix + k,
                        Reason = "偏好设置冲突：" + k, LocalSummary = l, RemoteSummary = r,
                        BaseRevision = oldId, RemoteRevision = headId, LocalRevision = stamp };
                    db.SyncConflicts.Add(entry);
                }
                currentConflicts.Add(entry);
                if (entry.Resolution == nameof(SyncConflictResolution.KeepLocal)) merged[k] = l;
                else if (entry.Resolution == nameof(SyncConflictResolution.UseRemote)) merged[k] = r;
                else conflicts.Add(k);
                continue;
            }
            var selected = l != null && (l != b || editedAfterCapture) ? l : r ?? l ?? b;
            if (selected != null) merged[k] = selected;
        }
        if (conflicts.Count != 0)
        {
            foreach (var stale in open.Where(c => !currentConflicts.Contains(c))) stale.ResolutionApplied = true;
            await db.SaveChangesAsync(ct);
            throw new PreferenceConflict(conflicts);
        }

        var nextId = headId;
        if (!Equal(merged, remote))
        {
            nextId = Guid.NewGuid().ToString("N");
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new { version = 1, values = merged });
            var upload = await dav.PutFileAsync($"{dir}/commits/{nextId}.bin",
                SyncVaultCrypto.EncryptBytes(bytes, key, Aad(space, nextId)), ifNoneMatch: true, cancellationToken: ct);
            if (!upload.Success) throw new IOException("无法上传不可变偏好版本。");
            // Commit the receipt BEFORE the remote CAS. Keep it on all unsuccessful/ambiguous exits;
            // only the same transaction that applies values and advances the baseline may retire it.
            await using (var capture = await db.Database.BeginTransactionAsync(ct))
            {
                await CheckLocalJournal();
                var state = await db.SyncPendingPublications.SingleOrDefaultAsync(s => s.CommitId == baselineKey, ct);
                if (state == null)
                    db.SyncPendingPublications.Add(state = new() { CommitId = baselineKey, SpaceId = baselineKey });
                expectedReceipt = JsonSerializer.Serialize(new Publication(nextId, originalRows.ToDictionary(p => p.Key, p => new CapturedSetting(p.Value.Value, p.Value.UpdatedAtUtc.Ticks)), explicitEdits));
                state.PayloadRef = expectedReceipt; state.ExpectedRemoteETag = head.ETag; state.Phase = "prefs-cas";
                await db.SaveChangesAsync(ct);
                await capture.CommitAsync(ct);
            }
            var advance = await dav.PutFileAsync(headPath, SyncVaultCrypto.EncryptBytes(Encoding.UTF8.GetBytes(nextId), key, Aad(space,"head")),
                ifMatchETag: head.ETag, ifNoneMatch: headId is null, cancellationToken: ct);
            if (!advance.Success) throw new IOException("偏好同步头写入失败或已被其他设备更新，请重试。");
        }
        else if (headId != null)
        {
            var check = await dav.GetFileAsync(headPath, WebDavObjectKind.Head, ct);
            if (!check.Success || check.ETag != head.ETag || check.Content is null || !check.Content.SequenceEqual(head.Content!))
                throw new IOException("偏好同步头已改变，请重试。");
        }
        if (nextId is null) return 0;

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await CheckLocalJournal();
        var row = await db.SyncSpaces.SingleOrDefaultAsync(s => s.SpaceId == baselineKey, ct);
        if (row?.LastAppliedCommitId != oldId) throw new IOException("本机偏好同步基线已改变，请重试。");
        var modified = 0;
        foreach (var (k, value) in merged)
        {
            if (original.GetValueOrDefault(k) == value || k == Background && original.GetValueOrDefault(k) == "local-image") continue;
            var setting = await db.AppSettings.FindAsync([k], ct);
            if (setting == null) db.AppSettings.Add(new() { Key = k, Value = value, UpdatedAtUtc = DateTime.UtcNow });
            else { setting.Value = value; setting.UpdatedAtUtc = DateTime.UtcNow; }
            modified++;
        }
        if (row == null) db.SyncSpaces.Add(new() { SpaceId = baselineKey, DeviceId = Environment.MachineName, LastAppliedCommitId = nextId, IsInitialized = true });
        else if (row.LastAppliedCommitId != nextId) { row.LastAppliedCommitId = nextId; row.UpdatedAtUtc = DateTime.UtcNow; }
        foreach (var handled in open) handled.ResolutionApplied = true;
        if (expectedReceipt != null)
        {
            var done = await db.SyncPendingPublications.SingleAsync(s => s.CommitId == baselineKey, ct);
            db.SyncPendingPublications.Remove(done);
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return modified;
    }

    internal sealed class PreferenceConflict(List<string> keys) : Exception("在冲突列表中选择保留本地或采用云端，然后重试：" + string.Join("、", keys))
    {
        internal int Count => keys.Count;
    }
}
