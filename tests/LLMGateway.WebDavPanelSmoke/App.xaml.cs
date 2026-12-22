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
            foreach (var (width,theme) in new[]{(340,ElementTheme.Light),(900,ElementTheme.Dark)})
            {
                panel.RequestedTheme=theme;
                await Wait(()=>panel.XamlRoot != null && panel.IsLoaded);
                var scale=panel.XamlRoot.RasterizationScale;
                _window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32((int)Math.Round(width*scale),(int)Math.Round(520*scale)));
                await Wait(()=>Math.Abs(scroller.ActualWidth-width)<3 && panel.ActualWidth>0);
                panel.UpdateLayout();
                var boxes=Tree(panel).OfType<CheckBox>().Where(c=>c.Name.StartsWith("Sync",StringComparison.Ordinal)).ToList();
                Check(boxes.Count==5 && boxes.All(c=>c.ActualWidth>0 && c.TransformToVisual(panel).TransformPoint(new()).X+c.ActualWidth<=panel.ActualWidth+1),$"{width} DIP {theme}: all 5 scope boxes fit");
                var positions=boxes.Select(c=>c.TransformToVisual(panel).TransformPoint(new()).Y).ToArray();
                Check(positions.Zip(positions.Skip(1)).All(pair=>pair.Second-pair.First>=28),$"{width} DIP: separate clickable rows");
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
            Finish(null);
        }
        catch(Exception ex){ Finish(ex); }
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
