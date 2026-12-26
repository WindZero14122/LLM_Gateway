using System.Net;
using System.Text;
using System.Text.Json;
using LLMGateway.App;
using LLMGateway.Core;
using LLMGateway.Core.Sync;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Infrastructure.Sync;

namespace LLMGateway.Tests;

public sealed class WebDavPreferencesTests : IDisposable
{
    private const string Space = "llm_gateway";
    private const string Prefix = "/dav/LLMGateway/llm_gateway/";
    private const string Root = Prefix + WebDavPreferences.Domain + "/";
    private const string Theme = "Appearance.Theme";
    private const string Hidden = "Inspiration.HiddenTabs";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "dav-prefs-" + Guid.NewGuid().ToString("N"));
    private readonly Server _server = new();
    private readonly WebDavSyncTransport _dav;
    public WebDavPreferencesTests() { _dav = new("https://example.invalid/dav", "user", "pass", _server); }
    private sealed class Protector : IReversibleSecretProtector
    {
        public string Protect(string value) => value;
        public string Unprotect(string value) => value;
    }
    private sealed class Server : HttpMessageHandler
    {
        public Dictionary<string, (byte[] bytes, int version)> Items { get; } = [];
        public bool RejectExtensionCas;
        public Func<Task>? AfterExtensionHeadWrite;
        public List<string> Paths { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            var path = r.RequestUri!.AbsolutePath;
            Paths.Add(path);
            if (r.Method.Method == "MKCOL") return new(HttpStatusCode.MethodNotAllowed);
            var exists = Items.TryGetValue(path, out var current);
            if (r.Method == HttpMethod.Get)
            {
                if (!exists) return new(HttpStatusCode.NotFound);
                var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(current.bytes) };
                response.Headers.ETag = new($"\"{current.version}\"");
                return response;
            }
            Assert.Equal(HttpMethod.Put, r.Method);
            if (RejectExtensionCas && path == Root + "head.bin") return new(HttpStatusCode.PreconditionFailed);
            if (r.Headers.IfNoneMatch.Any()) { if (exists) return new(HttpStatusCode.PreconditionFailed); }
            else if (!exists || r.Headers.IfMatch.Single().Tag != $"\"{current.version}\"") return new(HttpStatusCode.PreconditionFailed);
            Items[path] = (await r.Content!.ReadAsByteArrayAsync(ct), current.version + 1);
            if (path == Root+"head.bin" && AfterExtensionHeadWrite is { } edit) await edit();
            return new(HttpStatusCode.Created);
        }
    }
    private sealed record Device(SqliteGatewayConfigurationRepository Settings, WebDavSyncCoordinator Coordinator, SqliteSyncRepository Sync);
    private async Task<Device> Open(string id)
    {
        var dirs = new LocalAppDataDirectoryProvider("GatewayData", Path.Combine(_root,id));
        var settings = new SqliteGatewayConfigurationRepository(dirs);
        await settings.InitializeAsync();
        var sync = new SqliteSyncRepository(dirs);
        return new(settings, new(sync, dirs, new Protector()), sync);
    }
    private Task<SyncCycleResult> Cycle(Device device, bool enabled = true) =>
        device.Coordinator.ExecuteSyncAsync(_dav, Space, "test-passphrase", new(SyncSettings: enabled));
    private async Task Run(Device d, bool enabled = true) { var r = await Cycle(d, enabled); Assert.True(r.Succeeded, r.ErrorMessage); }
    private async Task<string?> Baseline(Device d) =>
        (await d.Sync.GetSyncSpaceAsync(SqliteSyncRepository.GetLocalSpaceKey(_dav.ServerIdentity, Space) + ":" + WebDavPreferences.Domain))?.LastAppliedCommitId;
    private byte[] Unwrap() => SyncVaultCrypto.UnlockDataKey(JsonSerializer.Deserialize<VaultHeader>(_server.Items[Prefix+"vault.json"].bytes)!, "test-passphrase");
    private byte[] AAD(string id) => Encoding.UTF8.GetBytes($"{Space}/{WebDavPreferences.Domain}/{id}");

    [Fact]
    public async Task LegacyHeadReplacementAndLocalOnlyPolicyDoNotEraseExtendedPreferences()
    {
        var a = await Open("a"); var b = await Open("b");
        await a.Settings.SetAppSettingAsync(Theme, "dark");
        await a.Settings.SetAppSettingAsync(Hidden, "files");
        await a.Settings.SetAppSettingAsync("Inspiration.TabOrder", "tasks|files|browser|terminal|inspiration|cost");
        await a.Settings.SetAppSettingAsync("MainWindow.MaterialStyle", "liquid-glass");
        await a.Settings.SetAppSettingAsync("Inspiration.ShowOpenAiOAuthQuota", "false");
        await a.Settings.SetAppSettingAsync(WebDavPreferences.Background, "liquid-rainbow");
        await a.Settings.SetAppSettingAsync("Inspiration.ShowGoogleOAuthQuota", "false");
        await a.Settings.SetAppSettingAsync("MainWindow.BackgroundImageFile", "private-file-name");
        await b.Settings.SetAppSettingAsync(WebDavPreferences.Background, "local-image");
        await Run(a);
        var extHead = _server.Items[Root+"head.bin"];
        // The pre-extension client creates a new immutable v1 commit and points only the v1 HEAD at it.
        var key = Unwrap();
        var previous = Encoding.UTF8.GetString(SyncVaultCrypto.DecryptBytes(_server.Items[Prefix+"head.bin"].bytes, key));
        var original = SyncVaultCrypto.DecryptBytes(_server.Items[Prefix+"commits/"+previous+".bin"].bytes, key, Encoding.UTF8.GetBytes(previous));
        Assert.DoesNotContain(Theme, Encoding.UTF8.GetString(original));
        var legacy = Guid.NewGuid().ToString("N");
        _server.Items[Prefix+"commits/"+legacy+".bin"] = (SyncVaultCrypto.EncryptBytes(original, key, Encoding.UTF8.GetBytes(legacy)),1);
        _server.Items[Prefix+"head.bin"] = (SyncVaultCrypto.EncryptBytes(Encoding.UTF8.GetBytes(legacy),key),9);
        await Run(b);
        Assert.Equal(extHead, _server.Items[Root+"head.bin"]);
        Assert.Equal("dark", await b.Settings.GetAppSettingAsync(Theme));
        Assert.Equal("tasks|files|browser|terminal|inspiration|cost",await b.Settings.GetAppSettingAsync("Inspiration.TabOrder"));
        Assert.Equal("liquid-glass",await b.Settings.GetAppSettingAsync("MainWindow.MaterialStyle"));
        Assert.Equal("false",await b.Settings.GetAppSettingAsync("Inspiration.ShowOpenAiOAuthQuota"));
        Assert.Equal("false", await b.Settings.GetAppSettingAsync("Inspiration.ShowGoogleOAuthQuota"));
        Assert.Equal("local-image", await b.Settings.GetAppSettingAsync(WebDavPreferences.Background));
        Assert.Null(await b.Settings.GetAppSettingAsync("MainWindow.BackgroundImageFile"));
        // Explicit defaults, including the empty hidden list, do propagate in the other direction.
        await b.Settings.SetAppSettingAsync(Theme,"system");
        await b.Settings.SetAppSettingAsync(Hidden,"");
        await Run(b); await Run(a);
        Assert.Equal("system", await a.Settings.GetAppSettingAsync(Theme));
        Assert.Equal("",await a.Settings.GetAppSettingAsync(Hidden));
        Assert.Equal("liquid-rainbow", await a.Settings.GetAppSettingAsync(WebDavPreferences.Background));
    }

    [Fact]
    public async Task ConflictDisabledAndFailedCasNeverAdvancePreferenceBaseline()
    {
        var a = await Open("a"); var b = await Open("b");
        await a.Settings.SetAppSettingAsync(Theme,"system"); await Run(a); await Run(b);
        var before = await Baseline(b);
        await a.Settings.SetAppSettingAsync(Theme,"light"); await Run(a);
        await b.Settings.SetAppSettingAsync(Theme,"dark");
        var head = _server.Items[Root+"head.bin"];
        _server.Paths.Clear(); await Run(b,false);
        Assert.DoesNotContain(_server.Paths, p=>p.Contains("/extensions"));
        var conflict = await Cycle(b);
        Assert.False(conflict.Succeeded); Assert.Equal(1,conflict.ConflictsCount);
        Assert.Contains(Theme,conflict.ErrorMessage);
        Assert.Equal("dark", await b.Settings.GetAppSettingAsync(Theme));
        Assert.Equal(before,await Baseline(b)); Assert.Equal(head,_server.Items[Root+"head.bin"]);
        var pending = Assert.Single(await b.Coordinator.ListConflictsAsync());
        Assert.Equal(SyncUnitKind.PortablePreference,pending.UnitKind);
        Assert.True(WebDavSyncCoordinator.MatchesSelectedSpace(pending,WebDavSyncTransport.GetSelectedLocalSpaceKey("https://example.invalid/dav/","user",Space)));
        Assert.False(WebDavSyncCoordinator.MatchesSelectedSpace(pending,WebDavSyncTransport.GetSelectedLocalSpaceKey("https://example.invalid/dav","other",Space)));
        Assert.False(WebDavSyncCoordinator.MatchesSelectedSpace(pending,WebDavSyncTransport.GetSelectedLocalSpaceKey("https://example.invalid/dav","user","other")));
        Assert.False(WebDavSyncCoordinator.MatchesSelectedSpace(pending,null));
        await b.Coordinator.ResolveConflictAsync(pending.ConflictId,SyncConflictResolution.UseRemote);
        await b.Settings.SetAppSettingAsync(Hidden,"browser");
        _server.RejectExtensionCas = true;
        var fail = await Cycle(b);
        Assert.False(fail.Succeeded); Assert.Equal(before,await Baseline(b)); Assert.Equal(head,_server.Items[Root+"head.bin"]);
        _server.RejectExtensionCas = false; await Run(b); await Run(a);
        Assert.Equal("browser",await a.Settings.GetAppSettingAsync(Hidden));
        Assert.Equal("light",await b.Settings.GetAppSettingAsync(Theme));
        Assert.Empty(await b.Coordinator.ListConflictsAsync());
    }

    [Fact]
    public async Task LocalEditDuringPublicationPreservedAndLocalBaselineUnchanged()
    {
        var a = await Open("a");
        await a.Settings.SetAppSettingAsync(Theme, "dark"); await Run(a);
        var old = await Baseline(a);
        await a.Settings.SetAppSettingAsync(Hidden, "tasks");
        _server.AfterExtensionHeadWrite = () => a.Settings.SetAppSettingAsync(Theme, "light");
        var result = await Cycle(a);
        Assert.False(result.Succeeded);
        Assert.Equal(old, await Baseline(a));
        Assert.Equal("light", await a.Settings.GetAppSettingAsync(Theme));
        _server.AfterExtensionHeadWrite = null;
        await Run(a);
        var b = await Open("b"); await Run(b);
        Assert.Equal("light", await b.Settings.GetAppSettingAsync(Theme));
        Assert.Equal("tasks", await b.Settings.GetAppSettingAsync(Hidden));
    }

    [Fact]
    public async Task ConflictChoiceRequiresExactRemoteCommitAndCanKeepLocal()
    {
        var a = await Open("a"); var b = await Open("b");
        await a.Settings.SetAppSettingAsync(Theme,"system"); await Run(a); await Run(b);
        await a.Settings.SetAppSettingAsync(Theme,"light"); await Run(a);
        await b.Settings.SetAppSettingAsync(Theme,"dark");
        Assert.False((await Cycle(b)).Succeeded);
        var first = Assert.Single(await b.Coordinator.ListConflictsAsync());
        await b.Coordinator.ResolveConflictAsync(first.ConflictId, SyncConflictResolution.KeepLocal);
        await a.Settings.SetAppSettingAsync(Hidden,"inspiration"); await Run(a);
        Assert.False((await Cycle(b)).Succeeded);
        var latest = Assert.Single(await b.Coordinator.ListConflictsAsync());
        Assert.NotEqual(first.ConflictId,latest.ConflictId); Assert.Null(latest.Resolution);
        await b.Coordinator.ResolveConflictAsync(latest.ConflictId,SyncConflictResolution.KeepLocal);
        await Run(b); await Run(a);
        Assert.Equal("dark",await a.Settings.GetAppSettingAsync(Theme));
        Assert.Equal("inspiration",await b.Settings.GetAppSettingAsync(Hidden));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RestartAfterAcceptedCasPreservesSameKeyEditBackToBaseline(bool responseLost)
    {
        var a = await Open("a");
        await a.Settings.SetAppSettingAsync(Theme,"system"); await Run(a);
        var old = await Baseline(a);
        await a.Settings.SetAppSettingAsync(Theme,"dark");
        _server.AfterExtensionHeadWrite = async () =>
        {
            await a.Settings.SetAppSettingAsync(Theme,"system");
            if (responseLost) throw new HttpRequestException("simulated connection loss after write");
        };
        Assert.False((await Cycle(a)).Succeeded);
        Assert.Equal(old,await Baseline(a)); _server.AfterExtensionHeadWrite = null;
        var restarted = await Open("a");
        var result = await Cycle(restarted);
        Assert.False(result.Succeeded); Assert.Equal(1,result.ConflictsCount);
        Assert.Equal("system",await restarted.Settings.GetAppSettingAsync(Theme));
        var prompt = Assert.Single(await restarted.Coordinator.ListConflictsAsync());
        await restarted.Coordinator.ResolveConflictAsync(prompt.ConflictId,SyncConflictResolution.KeepLocal);
        _server.RejectExtensionCas = true;
        Assert.False((await Cycle(restarted)).Succeeded);
        _server.RejectExtensionCas = false;
        var restartedAgain = await Open("a");
        _server.AfterExtensionHeadWrite = async () =>
            await Assert.ThrowsAsync<InvalidOperationException>(() => restartedAgain.Coordinator.ResolveConflictAsync(prompt.ConflictId,SyncConflictResolution.UseRemote));
        await Run(restartedAgain);
        await Assert.ThrowsAsync<InvalidOperationException>(() => restartedAgain.Coordinator.ResolveConflictAsync(prompt.ConflictId,SyncConflictResolution.UseRemote));
        _server.AfterExtensionHeadWrite = null;
        Assert.Equal("system",await restartedAgain.Settings.GetAppSettingAsync(Theme));
        var b = await Open("b"); await Run(b);
        Assert.Equal("system",await b.Settings.GetAppSettingAsync(Theme));
    }

    [Fact]
    public void SidebarDraftSurvivesThemeOnlyAndConcurrentOtherTabChanges()
    {
        HashSet<SidebarTab> saved = [SidebarTab.Browser];
        HashSet<SidebarTab> draft = [SidebarTab.Cost]; // user shows Browser and hides Cost
        Assert.True(draft.SetEquals(SidebarTabStripLogic.RebaseHiddenEdits(saved,draft,saved)));
        HashSet<SidebarTab> remote = [SidebarTab.Browser,SidebarTab.Files];
        Assert.True(new HashSet<SidebarTab> { SidebarTab.Cost, SidebarTab.Files }.SetEquals(
            SidebarTabStripLogic.RebaseHiddenEdits(saved,draft,remote)));
    }

    [Fact]
    public async Task CachedWindowCannotRevertImportedMaterialAndReloadUpdatesSharedSettings()
    {
        var a = await Open("a"); var b = await Open("b");
        await a.Settings.SetAppSettingAsync("MainWindow.MaterialStyle","mica");
        await Run(a); await Run(b);
        MainWindowBackgroundSettings NewWindow() => new(keys => b.Settings.GetAppSettingsAsync(keys),
            edits => b.Settings.SetAppSettingsAsync(edits), new MainWindowBackgroundImageStore(Path.Combine(_root,"appearance")));
        var window = NewWindow(); await window.LoadAsync();
        Assert.Equal(WindowMaterialStyle.Mica, window.MaterialStyle);
        await a.Settings.SetAppSettingAsync("MainWindow.MaterialStyle","liquid-glass"); await Run(a);
        var imported = await Cycle(b); Assert.True(imported.Succeeded,imported.ErrorMessage); Assert.True(imported.PortablePreferencesApplied);
        // Even during the gap between the completed import and the UI dispatcher callback an unrelated edit is safe.
        Assert.True(await window.SetModeAsync(MainWindowBackgroundMode.LiquidRainbow));
        Assert.Equal("liquid-glass",await b.Settings.GetAppSettingAsync("MainWindow.MaterialStyle"));
        await window.ReloadAfterSyncAsync(); Assert.Equal(WindowMaterialStyle.LiquidGlass,window.MaterialStyle);
        var reopened = NewWindow(); await reopened.LoadAsync(); Assert.Equal(WindowMaterialStyle.LiquidGlass,reopened.MaterialStyle);
        Assert.Equal(MainWindowBackgroundMode.LiquidRainbow,reopened.Mode);
        await Run(b); await Run(a);
        Assert.Equal("liquid-glass",await a.Settings.GetAppSettingAsync("MainWindow.MaterialStyle"));
    }

    [Theory]
    [InlineData("{\"version\":2,\"values\":{}}")]
    [InlineData("{\"version\":1,\"values\":{\"Appearance.Theme\":\"light\",\"Appearance.Theme\":\"dark\"}}")]
    [InlineData("{\"version\":1,\"values\":{\"MainWindow.BackgroundImageFile\":\"path\"}}")]
    [InlineData("{\"version\":1,\"values\":{\"Inspiration.TabOrder\":\"terminal,terminal\"}}")]
    public async Task InvalidOrFutureCommitIsNotApplied(string document)
    {
        var a = await Open("a");
        await a.Settings.SetAppSettingAsync(Theme, "light"); await Run(a);
        var baseline = await Baseline(a); var key = Unwrap(); var next = Guid.NewGuid().ToString("N");
        _server.Items[Root+"commits/"+next+".bin"] = (SyncVaultCrypto.EncryptBytes(Encoding.UTF8.GetBytes(document), key, AAD(next)),1);
        _server.Items[Root+"head.bin"] = (SyncVaultCrypto.EncryptBytes(Encoding.UTF8.GetBytes(next), key, AAD("head")),8);
        var bad = await Cycle(a);
        Assert.False(bad.Succeeded); Assert.Equal(baseline,await Baseline(a));
        Assert.Equal("light",await a.Settings.GetAppSettingAsync(Theme));
        Assert.Equal(8,_server.Items[Root+"head.bin"].version);
    }
    [Fact]
    public async Task PreferencesSync_WorksWithUnquotedStrongETagAndSendsItVerbatim()
    {
        var objects = new Dictionary<string, (byte[] bytes, string etag)>(StringComparer.Ordinal);
        var headIfMatches = new List<string>();
        var seq = 0;
        var handler = new UnquotedServer(objects, headIfMatches, () => $"raw_etag_{++seq}");
        using var dav = new WebDavSyncTransport("https://example.invalid/dav", "user", "pass", handler);

        var aDirs = new LocalAppDataDirectoryProvider("GatewayData", Path.Combine(_root, "unquoted-a"));
        var aSettings = new SqliteGatewayConfigurationRepository(aDirs);
        await aSettings.InitializeAsync();
        var a = new Device(aSettings, new(new SqliteSyncRepository(aDirs), aDirs, new Protector()), new SqliteSyncRepository(aDirs));

        await a.Settings.SetAppSettingAsync(Theme, "dark");
        var first = await a.Coordinator.ExecuteSyncAsync(dav, Space, "test-passphrase", new(SyncSettings: true));
        Assert.True(first.Succeeded, first.ErrorMessage);
        var firstPrefETag = objects[Root + "head.bin"].etag;

        await a.Settings.SetAppSettingAsync(Theme, "light");
        var second = await a.Coordinator.ExecuteSyncAsync(dav, Space, "test-passphrase", new(SyncSettings: true));
        Assert.True(second.Succeeded, second.ErrorMessage);
        Assert.Contains(firstPrefETag, headIfMatches);
    }

    private sealed class UnquotedServer(
        Dictionary<string, (byte[] bytes, string etag)> items,
        List<string> headIfMatches,
        Func<string> nextETag) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            var path = r.RequestUri!.AbsolutePath;
            if (r.Method.Method == "MKCOL") return new(HttpStatusCode.MethodNotAllowed);
            var exists = items.TryGetValue(path, out var current);
            if (r.Method == HttpMethod.Get)
            {
                if (!exists) return new(HttpStatusCode.NotFound);
                var getResp = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(current.bytes) };
                Assert.True(getResp.Headers.TryAddWithoutValidation("ETag", current.etag));
                return getResp;
            }
            Assert.Equal(HttpMethod.Put, r.Method);
            if (r.Headers.IfNoneMatch.Any())
            {
                if (exists) return new(HttpStatusCode.PreconditionFailed);
            }
            else
            {
                var ifMatch = Assert.Single(r.Headers.GetValues("If-Match"));
                if (path == Root + "head.bin") headIfMatches.Add(ifMatch);
                if (!exists || !string.Equals(ifMatch, current.etag, StringComparison.Ordinal))
                    return new(HttpStatusCode.PreconditionFailed);
            }
            var tag = nextETag();
            items[path] = (await r.Content!.ReadAsByteArrayAsync(ct), tag);
            var putResp = new HttpResponseMessage(HttpStatusCode.Created);
            Assert.True(putResp.Headers.TryAddWithoutValidation("ETag", tag));
            return putResp;
        }
    }

    [Fact]
    public async Task PreferencesSync_AcceptsCurrentSidebarDefaultOrderIncludingGitAndHiddenGit()
    {
        var a = await Open("git-tabs-a");
        var b = await Open("git-tabs-b");
        var defaultOrder = SidebarTabStripLogic.SerializeOrder(SidebarTabStripLogic.DefaultOrder);
        var reversedOrder = SidebarTabStripLogic.SerializeOrder(SidebarTabStripLogic.DefaultOrder.Reverse());
        var hideAllButGit = string.Join(',', SidebarTabStripLogic.DefaultOrder
            .Where(tab => tab != SidebarTab.Git)
            .Select(SidebarTabStripLogic.ToId));

        await a.Settings.SetAppSettingAsync(SidebarTabStripLogic.OrderSettingKey, reversedOrder);
        await a.Settings.SetAppSettingAsync(Hidden, "git");
        await Run(a);
        await Run(b);

        Assert.Equal(reversedOrder, await b.Settings.GetAppSettingAsync(SidebarTabStripLogic.OrderSettingKey));
        Assert.Equal("git", await b.Settings.GetAppSettingAsync(Hidden));

        await b.Settings.SetAppSettingAsync(SidebarTabStripLogic.OrderSettingKey, defaultOrder);
        await b.Settings.SetAppSettingAsync(Hidden, hideAllButGit);
        await Run(b);
        await Run(a);

        Assert.Equal(defaultOrder, await a.Settings.GetAppSettingAsync(SidebarTabStripLogic.OrderSettingKey));
        Assert.Equal(hideAllButGit, await a.Settings.GetAppSettingAsync(Hidden));
    }

    public void Dispose()
    {
        _dav.Dispose(); Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root)) Directory.Delete(_root,true);
    }
}
