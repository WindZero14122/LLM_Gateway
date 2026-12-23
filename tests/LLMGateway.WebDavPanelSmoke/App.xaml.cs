using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using LLMGateway.App.Controls;
using LLMGateway.Core.Sync;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Infrastructure.Sync;
using LLMGateway.Server.Logging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LLMGateway.App;

// An offline control host: no production application startup, tray, provider, HTTP listener or registry manager.
public sealed partial class App : Application
{
    private Window? _window;
    private readonly string _run = Path.Combine(AppContext.BaseDirectory,"smoke-output",Guid.NewGuid().ToString("N"));
    private readonly List<string> _checks = [];
    public App()
    {
        InitializeComponent(); Directory.CreateDirectory(_run);
        UnhandledException += (_, args) => Finish(args.Exception);
    }
    internal Task ReloadPortablePreferencesAsync() => throw new InvalidOperationException("This fixture never starts a live WebDAV sync.");
    internal static void WriteDiagnosticLog(GatewayLogEvent kind,Exception? error,string? component = null)
    { if(error != null) ((App)Current).Finish(error); }
    private sealed class NoSecrets : IReversibleSecretProtector
    {
        public string Protect(string x) => throw new InvalidOperationException("No credentials allowed");
        public string Unprotect(string x) => throw new InvalidOperationException("No credentials allowed");
    }
    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        try
        {
            const string server = "https://example.invalid/dav/";
            var dirs = new LocalAppDataDirectoryProvider("Smoke",Path.Combine(_run,"db"));
            var repo = new SqliteGatewayConfigurationRepository(dirs);
            await repo.InitializeAsync();
            await repo.SetAppSettingsAsync(new Dictionary<string,string>{
                [WebDavSyncPanel.ServerUrlSettingKey]=server,[WebDavSyncPanel.UserNameSettingKey]="test-a",
                [WebDavSyncPanel.SpaceIdSettingKey]="test",[WebDavSyncPanel.AutoSyncEnabledSettingKey]="false"});
            var sync = new SqliteSyncRepository(dirs);
            var coordinator = new WebDavSyncCoordinator(sync,dirs,new NoSecrets());
            foreach (var account in new[]{"test-a","test-b"})
            {
                var key=WebDavSyncTransport.GetSelectedLocalSpaceKey(server,account,"test")!;
                await sync.AddConflictAsync(new(account,SyncUnitKind.PortablePreference,
                    key+":extensions/preferences-v1:Appearance.Theme","fixture "+account,"light","dark","base","local","remote",DateTime.UtcNow));
            }
            var panel = new WebDavSyncPanel { ExternalAutoSyncManaged = true };
            T Named<T>(string name) where T:FrameworkElement => (T)panel.FindName(name);
            // Disable every path which could initiate network traffic, before attaching to a window.
            Named<Button>("TestConnectionButton").IsEnabled=false; Named<Button>("SyncNowButton").IsEnabled=false;
            Named<ToggleSwitch>("AutoSyncSwitch").IsEnabled=false;
            var scroller = new ScrollViewer { Content = panel, HorizontalScrollMode = ScrollMode.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
            _window = new Window {Title="WebDAV offline UI acceptance",Content=scroller};
            _window.Activate(); await panel.InitializeAsync(coordinator,new NoSecrets(),repo);
            var cards = Named<StackPanel>("ConflictItemsPanel");
            var memoryScope = Named<CheckBox>("SyncProjectMemoriesCheckBox");
            var memoryDescription = Named<TextBlock>("ProjectMemoriesScopeDescription");
            var memoryCards = Named<StackPanel>("MemoryConflictItemsPanel");
            Check(memoryScope.IsChecked == false, "project-memory sync disabled by default");
            foreach (var (width,theme) in new[]{(340,ElementTheme.Light),(900,ElementTheme.Dark)})
            {
                panel.RequestedTheme=theme;
                await Wait(()=>panel.XamlRoot != null && panel.IsLoaded);
                var scale=panel.XamlRoot.RasterizationScale;
                _window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32((int)Math.Round(width*scale),(int)Math.Round(520*scale)));
                await Wait(()=>Math.Abs(scroller.ActualWidth-width)<3 && panel.ActualWidth>0);
                panel.UpdateLayout();
                var boxes=Tree(panel).OfType<CheckBox>().Where(c=>c.Name.StartsWith("Sync",StringComparison.Ordinal)).ToList();
                Check(boxes.Count==6 && boxes.All(c=>c.ActualWidth>0 && c.TransformToVisual(panel).TransformPoint(new()).X+c.ActualWidth<=panel.ActualWidth+1),$"{width} DIP {theme}: all 6 scope boxes fit");
                var positions=boxes.Select(c=>c.TransformToVisual(panel).TransformPoint(new()).Y).ToArray();
                Check(positions.Zip(positions.Skip(1)).All(pair=>pair.Second-pair.First>=28),$"{width} DIP: separate clickable rows");
                Check(memoryDescription.TextWrapping==TextWrapping.Wrap && !memoryDescription.IsTextTrimmed &&
                    memoryDescription.ActualHeight>0 && memoryDescription.TransformToVisual(panel).TransformPoint(new()).X+memoryDescription.ActualWidth<=panel.ActualWidth+1,
                    $"{width} DIP: project-memory scope explanation fits and wraps");
                var prefs=Named<CheckBox>("SyncSettingsCheckBox");
                ((IToggleProvider)new CheckBoxAutomationPeer(prefs)).Toggle();await Wait(()=>prefs.IsChecked==false);
                ((IToggleProvider)new CheckBoxAutomationPeer(prefs)).Toggle();await Wait(()=>prefs.IsChecked==true);
                Check(true,$"{width} DIP: preference checkbox toggled through automation peer");
                var description=Tree(panel).OfType<TextBlock>().First(b=>b.Text.Contains("侧栏标签和额度"));
                Check(!description.IsTextTrimmed && description.TextWrapping==TextWrapping.Wrap && description.ActualHeight>0,$"{width} DIP: scope description wraps without ellipsis");
                Check(cards.Children.Count==1 && Tree(cards).OfType<TextBlock>().Any(t=>t.Text=="fixture test-a"),$"{width} DIP: current account conflict visible");
            }
            Named<TextBox>("UserNameBox").Text="test-b";
            await Wait(()=>Tree(cards).OfType<TextBlock>().Any(t=>t.Text=="fixture test-b"));
            Check(cards.Children.Count==1 && !Tree(cards).OfType<TextBlock>().Any(t=>t.Text=="fixture test-a"),"switching accounts hides the other conflict");
            var target=Tree(cards).OfType<Button>().Single(b=>Equals(b.Content,"采用云端"));
            target.StartBringIntoView(); await Task.Delay(200);
            ((IInvokeProvider)new ButtonAutomationPeer(target)).Invoke();
            await Wait(()=>Tree(cards).OfType<TextBlock>().Any(t=>t.Text.Contains("已选择")));
            var states=await coordinator.ListConflictsAsync();
            Check(states.Single(c=>c.ConflictId=="test-b").Resolution==SyncConflictResolution.UseRemote &&
                states.Single(c=>c.ConflictId=="test-a").Resolution==null,"actual conflict button applies only to selected account");
            string Space(string account,string name="test") => WebDavSyncTransport.GetSelectedMemorySpaceKey(server,account,name)!;
            async Task UntilScope(string space,bool expected)
            {
                for(var i=0;i<120;i++) { if(await coordinator.GetProjectMemoryScopeAsync(space)==expected)return; await Task.Delay(50); }
                throw new TimeoutException("Scope was not persisted to the correct synthetic account.");
            }
            void ToggleMemory() => ((IToggleProvider)new CheckBoxAutomationPeer(memoryScope)).Toggle();
            bool HasChoice(string text) => Tree(memoryCards).OfType<Button>().Any(b=>Equals(b.Content,text));
            var names = Named<TextBox>("UserNameBox"); var vault = Named<TextBox>("SpaceIdBox");
            var a = Space("test-a"); var b = Space("test-b"); var other = Space("test-a","other");
            Check(!await coordinator.GetProjectMemoryScopeAsync(a) && !await coordinator.GetProjectMemoryScopeAsync(b),
                "both accounts default to memory off without opting in");
            names.Text="test-a"; await Wait(()=>Tree(cards).OfType<TextBlock>().Any(t=>t.Text=="fixture test-a") && memoryScope.IsEnabled && memoryScope.IsChecked==false);
            ToggleMemory(); await UntilScope(a,true); await Wait(()=>memoryScope.IsEnabled && memoryScope.IsChecked==true);
            // The consent change intentionally advances the memory revision clock and makes older decisions stale.
            await AddSyntheticMemoryDecision(dirs,a,1);
            vault.Text="other"; await Wait(()=>memoryScope.IsChecked==false && memoryScope.IsEnabled);
            vault.Text="test"; await Wait(()=>HasChoice("保留本机"));
            Check(!HasChoice("使用云端") && !await coordinator.GetProjectMemoryScopeAsync(b),
                "enabling account A persists without Save; local-only conflict offers no remote action");
            vault.Text="other"; await Wait(()=>memoryScope.IsChecked==false && !HasChoice("保留本机") && memoryScope.IsEnabled);
            Check(!await coordinator.GetProjectMemoryScopeAsync(other),"sibling space remains off and hides old actions");
            vault.Text="test"; await Wait(()=>memoryScope.IsChecked==true && HasChoice("保留本机") && memoryScope.IsEnabled);
            Check(true,"switch back to the same account and space reloads opt-in and conflict");
            names.Text="test-b"; await Wait(()=>memoryScope.IsChecked==false && !HasChoice("保留本机") && memoryScope.IsEnabled);
            ToggleMemory(); await UntilScope(b,true); await Wait(()=>memoryScope.IsEnabled && memoryScope.IsChecked==true);
            await AddSyntheticMemoryDecision(dirs,b,2); await AddSyntheticMemoryDecision(dirs,a,1);
            vault.Text="other"; await Wait(()=>memoryScope.IsChecked==false && memoryScope.IsEnabled);
            vault.Text="test"; await Wait(()=>HasChoice("使用云端"));
            Check(!HasChoice("保留本机"),"account B remote-only conflict offers no local action");
            var memoryChoice=Tree(memoryCards).OfType<Button>().Single(t=>Equals(t.Content,"使用云端"));
            memoryChoice.StartBringIntoView(); await Task.Delay(120); ((IInvokeProvider)new ButtonAutomationPeer(memoryChoice)).Invoke();
            await Wait(()=>!HasChoice("使用云端") && memoryScope.IsEnabled && memoryScope.IsChecked==true);
            Check((await coordinator.GetProjectMemoryConflictsAsync(b)).Count==0 &&
                (await coordinator.GetProjectMemoryConflictsAsync(a)).Count==1,
                "memory decision removed only B's pending card; A's remains");
            ToggleMemory();await UntilScope(b,false); await Wait(()=>memoryScope.IsChecked==false);
            Check(await coordinator.GetProjectMemoryScopeAsync(a),"revoking B's consent leaves A's consent unchanged");
            await CheckKeyInbox(panel, scroller);
            await CheckKeyPublisher(panel, scroller);
            await CheckKeyEnrollment(panel, scroller);
            Finish(null);
        }
        catch(Exception ex){ Finish(ex); }
    }
    // Mock only the already-detected conflict state (the full memory sync engine and edge cases
    // have their own two-device mock transport tests). No real note, tags or remote credentials.
    private static async Task AddSyntheticMemoryDecision(IDataDirectoryProvider dirs,string space,int allowed)
    {
        await using var db=new GatewayDbContext(new DbContextOptionsBuilder<GatewayDbContext>()
            .UseSqlite(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource=dirs.GetFilePath("gateway.db") }.ToString()).Options);
        var clock=await db.Database.SqlQueryRaw<long>("SELECT rev AS Value FROM memory_sync_clock WHERE singleton=1").SingleAsync();
        var entry=new {Space=space,Parent="synthetic-parent",Id=Guid.NewGuid().ToString("N"),Base="",Head=new string('a',32),Clock=clock,
            Revision=0L,Local=new string('1',64),Remote=new string('2',64),Allowed=allowed};
        var handle=Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(entry)));
        await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO memory_sync_decision (proof, space, approved, id, parent, base, head, clock, rev, local_fp, remote_fp, allowed) VALUES ({handle},{space},0,{entry.Id},{entry.Parent},{entry.Base},{entry.Head},{clock},{entry.Revision},{entry.Local},{entry.Remote},{allowed})");
    }
    private void Check(bool ok,string description)
    {if(!ok)throw new InvalidOperationException(description);_checks.Add(description);}
    private static async Task Wait(Func<bool> predicate)
    {for(var i=0;i<160;i++){if(predicate())return;await Task.Delay(50);}throw new TimeoutException("UI state timeout");}
    private static IEnumerable<DependencyObject> Tree(DependencyObject root)
    {yield return root;for(var i=0;i<VisualTreeHelper.GetChildrenCount(root);i++)foreach(var item in Tree(VisualTreeHelper.GetChild(root,i)))yield return item;}
    private void Finish(Exception? error)
    {
        if(error!=null)_checks.Add("FAIL: "+error);
        File.WriteAllLines(Path.Combine(_run,"result.txt"),_checks);
        Environment.Exit(error==null?0:1);
    }
}
