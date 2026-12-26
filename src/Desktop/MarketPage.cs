using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Dmm;

public sealed partial class MainWindow
{
    private CancellationTokenSource? marketJob;
    private string marketQuery = "";
    private int marketFilter, marketSort;
    private bool marketRefreshing;
    private string refreshSummary = "";
    private readonly Dictionary<string,MarketRelease> releases = new();
    private readonly Dictionary<string,string> selectedVersions = new();
    private readonly HashSet<string> marketSelection = new();
    private string selectionProfile = "";

    private string MarketSummary(Listing x) => x.Name switch {
        "Darkwood Multiplayer Framework" => L("多人联机 · TCP 合作探索和队友救援。全员需使用相同版本。","TCP co-op and teammate revival. All players must use the same build."),
        "DarkwoodMP" => L("多人联机 · 与 DMF 冲突，须使用独立整合包。","Multiplayer. Use a separate playset from DMF."),
        "Forest Order" => L("背包整理 · DMF pre.7 已适配。与 DMF 同用时请在 dw.forestorder.backpack.cfg 中将 SortKey 从 F6 改为其他键。","Inventory sorting. With DMF, change SortKey from F6 in dw.forestorder.backpack.cfg to avoid a hotkey conflict."),
        "Night Explorer" => L("夜间探索插件 · Savalige","Night exploration by Savalige"),
        "Darkwood Survival Plus" => L("仅三个生存插件。时间控制插件启动时可能报错，随后会重试。","Three plugins only. Time Control may log an error before retrying at startup."),
        "I would not be caught dead Vaulting" => L("警告：翻越会导致角色死亡。","Warning: vaulting kills your character."),
        "Darkwood Randomizer" => L("随机化玩法 · 建议先备份存档并单独建包。","Randomized gameplay. Back up your saves and use a separate playset."),
        "Darkwood Customizer" => L("自定义游戏参数 · 调试发行版。","Customize gameplay settings. Debugging release."),
        "Darkwood Japanese" => L("日语本地化 · 包含翻译与字体资源。","Japanese translation and fonts."),
        "Graphics Settings" => L("画面设置 · 调整 Unity 图形选项。","Adjust Unity graphics settings."),
        "Configuration Manager" => L("插件设置 · 在游戏内管理 BepInEx 配置。","Edit BepInEx settings in game."),
        "Item Spawner" => L("物品生成 · 建议仅用于测试存档。","Spawn items. Recommended for test saves only."),
        "Gun Flashlight" => L("武器照明 · 枪械手电筒。","Flashlight for firearms."),
        _ => L("便捷操作 · 冲刺控制。","Quality of life sprint controls.")
    };

    private UIElement MarketPage()
    {
        if(discoverMode)return DiscoveryPage();
        var target = M.S.Active;
        if (selectionProfile != target) { marketSelection.Clear(); selectionProfile=target; }
        var installed = M.S.Managed ? M.Current()?.Mods ?? new List<Mod>() : new List<Mod>();
        var catalog = Market.Items.GroupBy(x=>x.Id).Select(g=>g.ToArray()).ToArray();
        var search = new TextBox {Text=marketQuery,MinWidth=250,MinHeight=36,Padding=new Thickness(9,6,9,6),
            ToolTip=L("名称、作者、功能或 ID","Name, author, feature or ID")};
        var results = new StackPanel();
        var count = Txt("",13,"#BBCBC0");
        var progress = new ProgressBar { Height=5,Minimum=0,Maximum=100,Foreground=ShellBrush("#E8B45A") };
        var status = Txt("",13,"#DDE7DE");
        var taskPanel = Stack(progress, Row(status,Btn(L("取消下载","Cancel download"),()=>marketJob?.Cancel())));
        taskPanel.Visibility=Visibility.Collapsed;
        var content = Stack();
        var queue = Btn("",()=>MarketStart(target,marketSelection.Select(Market.Resolve).ToArray()),true);
        var filters = new WrapPanel();
        var online = Txt(refreshSummary,12,"#B7CCBC");
        var sync = Btn(L("刷新发布信息","Refresh releases"),()=>{});
        sync.IsEnabled=true;
        var sort = new ComboBox { ItemsSource=new[]{L("推荐顺序","Featured"),L("发布日期","Release date"),L("发布下载量","Release downloads"),L("名称","Name")}, SelectedIndex=marketSort, Height=36, MinWidth=110 };
        var heading = Row(Txt(L("模组市场","Mod Market"),25,"#F5EFE2"),
            ShellPill(M.S.Managed ? L("当前整合包  ","Active playset  ")+target : L("仅浏览","Browse only"),"#DDE7DE","#1B2A22","#355043"));
        var actions = Row(queue, Btn(L("下载管理","Downloads"),DownloadHistory), Btn(L("导出清单","Export list"),()=>ExportMarket(installed)),
            Btn(L("导入清单","Import list"),()=>{
                var path=Pick("DMM (*.json)|*.json");
                if(path==null) return;
                if(new FileInfo(path).Length>65536) throw new InvalidDataException("File too large.");
                MarketStart(target,Market.ReadPlan(File.ReadAllText(path)));
            }),Btn(L("切换整合包","Playsets"),()=>ShowPage("profiles")));
        content.Children.Add(Stack(Row(Txt(L("搜索","Search"),15),search,sort,sync,count),filters,actions,online,results));
        heading.Children.Add(ShellActionBtn(L("发现模组 · Nexus Mods","Discover · Nexus Mods"),()=>{discoverMode=true;ShowPage("market");},true));
        var root=Stack(heading,Txt(L("精选直装包按 SHA-256 校验。点击“发现模组”同步 N 网目录并连接账号。","Featured downloads are hash-verified. Open Discover to sync Nexus Mods and connect your account."),13,"#BAC6BD"),taskPanel,content);
        if(!M.S.Managed) root.Children.Insert(2,Btn(L("在设置中开始管理游戏","Set up game in Settings"),()=>ShowPage("settings"),true));

        void UpdateQueue()
        {
            queue.Content=L("安装所选","Install selected")+"  ("+marketSelection.Count+")";
            queue.IsEnabled=M.S.Managed && marketSelection.Count>0;
        }

        void MarketStart(string profile,Listing[] entries,string? local=null)
        {
            if(!M.S.Managed || entries.Length==0 || marketJob!=null) return;
            if(entries.Length>1 && !Confirm(L("安装并启用到 ","Install and enable in ")+profile+"\n\n"+
                string.Join("\n",entries.Select(x=>x.Name+"  "+x.Version))+
                L("\n同名版本将替换，其他模组保留。","\nMatching IDs will be replaced. Other mods stay installed.")))return;
            _shellScroll.ScrollToTop();
            _ = InstallSelection(entries,local);
        }

        async Task InstallSelection(Listing[] entries,string? local)
        {
            using var job=new CancellationTokenSource();
            marketJob=job;
            bool success=false;
            var meter=new SpeedMeter();
            taskPanel.Visibility=Visibility.Visible;
            content.IsEnabled=false;
            _shellNavPanel.IsEnabled=false;
            status.Text=L("正在连接…","Connecting…");
            progress.IsIndeterminate=true;
            try
            {
                var reporter=new Progress<MarketProgress>(p=>{
                    progress.IsIndeterminate=!p.Total.HasValue;
                    if(p.Total>0) progress.Value=p.Bytes*100.0/p.Total.Value;
                    status.Text=meter.Show(p)+"   "+(p.Bytes==p.Total?L("校验并安装中…","Verifying and installing…"):"");
                });
                await Task.Run(()=>M.InstallMarketAsync(target,entries,job.Token,reporter,local));
                success=true;
                foreach(var x in entries)marketSelection.Remove(x.Key);
                ShellSetFeedback(L("已安装并启用至 ","Installed and enabled in ")+target+" · "+string.Join(", ",entries.Select(x=>x.Name)),"success");
            }
            catch(OperationCanceledException){ShellSetFeedback(job.IsCancellationRequested?L("已取消下载","Download cancelled"):L("下载超时，请重试","Download timed out. Retry."),"warning");}
            catch(Exception ex){ShellSetFeedback(ShellErrorText(ex),"error");}
            finally
            {
                marketJob=null;
                LogDownload(string.Join(", ",entries.Select(x=>x.Name+" "+x.Version)),"install",success,job.IsCancellationRequested,0,entries.Select(x=>x.Key).ToArray());
                _shellNavPanel.IsEnabled=true;
                RefreshView();
            }
        }

        void Render()
        {
            results.Children.Clear();
            filters.Children.Clear();
            var labels=new[]{L("全部","All"),"GitHub",L("本地 ZIP","Local ZIP"),L("联机","Co-op"),L("已安装","Installed"),L("可更新","Updates"),L("整合包","Packs")};
            for(int i=0;i<labels.Length;i++){
                int ix=i;
                filters.Children.Add(ShellActionBtn(labels[i],()=>{marketFilter=ix;Render();},marketFilter==ix));
            }
            UpdateQueue();
            if(marketFilter==6)
            {
                void Pack(string name,params string[] names){
                    var items=names.Select(n=>Market.Items.First(x=>x.Name==n)).ToArray();
                    var install=Btn(L("安装整合包","Install pack"),()=>MarketStart(target,items),true);
                    install.IsEnabled=M.S.Managed;
                    results.Children.Add(Card(Stack(Txt(name,18),Txt(string.Join("   +   ",items.Select(x=>x.Name+" "+x.Version)),13,"#C7D9CB"),Row(install))));
                }
                Pack(L("合作探索 · 请为 Forest Order 更换默认 F6 快捷键","Co-op exploration · Rebind Forest Order’s F6 key"),"Darkwood Multiplayer Framework","Forest Order");
                Pack(L("设置工具","Settings toolkit"),"Configuration Manager","Graphics Settings");
                count.Text=L("2 套推荐组合","2 starter packs");
                return;
            }
            var ordered = marketSort switch {
                1=>catalog.OrderByDescending(g=>releases.GetValueOrDefault(g[0].Repository)?.Published),
                2=>catalog.OrderByDescending(g=>releases.GetValueOrDefault(g[0].Repository)?.Downloads),
                3=>catalog.OrderBy(g=>g[0].Name),
                _=>catalog.AsEnumerable()
            };
            foreach(var versions in ordered)
            {
                Listing first=versions[0];
                var old=installed.FirstOrDefault(m=>m.Id.Equals(first.Id,StringComparison.OrdinalIgnoreCase));
                bool update=old!=null && versions.Skip(1).Any(v=>v.Version==old.Version);
                if(marketFilter switch {1=>!first.Direct,2=>first.Direct,3=>first.Id is not (Manager.DmfAdapterId or "com.darkwoodmp.coop" or "dw.forestorder.backpack"),4=>old==null,5=>!update,_=>false})continue;
                if(!(first.Name+" "+first.Author+" "+first.Id+" "+MarketSummary(first)+" "+(first.Id==Manager.DmfAdapterId?"DMF":"")).Contains(marketQuery.Trim(),StringComparison.OrdinalIgnoreCase))continue;
                var x=versions.FirstOrDefault(v=>v.Version==selectedVersions.GetValueOrDefault(first.Id))??first;
                var controls=new WrapPanel();
                var same=old?.Version==x.Version && old.Enabled;
                if(versions.Length>1)
                {
                    var choose=new ComboBox{ItemsSource=versions.Select(v=>v.Version).ToArray(),SelectedItem=x.Version,MinWidth=105,Height=36,Margin=new Thickness(0,0,10,10)};
                    choose.SelectionChanged+=(_,__)=>{if(choose.SelectedItem is string v){selectedVersions[x.Id]=v;marketSelection.RemoveWhere(k=>Market.Resolve(k).Id==x.Id);Render();}};
                    controls.Children.Add(choose);
                }
                var label=same?L("已启用","Enabled"):!x.Direct?L("校验并导入 ZIP","Verify ZIP"):old==null?L("下载安装","Install"):old.Version==x.Version?L("重新启用","Enable"):L("切换到 ","Switch to ")+x.Version;
                var get=ShellActionBtn(label,()=>{
                    string? path=x.Direct?null:Pick("ZIP (*.zip)|*.zip");
                    if(!x.Direct && path==null)return;
                    MarketStart(target,new[]{x},path);
                },!same);
                get.IsEnabled=M.S.Managed && !same;
                controls.Children.Add(get);
                if(x.Direct && !same && M.S.Managed)
                    controls.Children.Add(ShellActionBtn(marketSelection.Contains(x.Key)?L("取消选择","Deselect"):L("加入多选","Select"),()=>{
                        if(!marketSelection.Remove(x.Key))marketSelection.Add(x.Key);
                        Render();
                    },false));
                controls.Children.Add(ShellActionBtn(x.Direct?"GitHub ↗":"Nexus Mods ↗",()=>Process.Start(new ProcessStartInfo(x.Page){UseShellExecute=true}),false));
                var detail=Stack(Txt(x.Id+"  ·  SHA-256\n"+x.Sha256,12,"#A4B9AD"));
                detail.Visibility=Visibility.Collapsed;
                var remote=Txt("",13,"#C5D8CF");
                if(x.Direct)detail.Children.Add(remote);
                controls.Children.Add(ShellActionBtn(L("版本详情","Details"),()=>{
                    detail.Visibility=detail.Visibility==Visibility.Visible?Visibility.Collapsed:Visibility.Visible;
                    if(detail.IsVisible && x.Direct && remote.Text=="")_ = DescribeMarket(x,remote);
                },false));
                var title=Row(Txt(x.Name,17,"#F5EFE2"),Txt("v"+x.Version,14,"#E8B45A"),Txt(x.Author,13,"#A9BFB0"));
                if(old!=null)title.Children.Add(Txt((old.Enabled?L("已启用 ","Active "):L("已禁用 ","Disabled "))+old.Version,13,"#9BD4B0"));
                var body=Stack(title,Txt(MarketSummary(x),14,"#CBD7CF"),controls,detail);
                if(releases.TryGetValue(x.Repository,out var info))
                    body.Children.Insert(2,Txt(L("上游发布 ","Upstream ")+info.Tag+"   ·   "+info.Published.ToString("yyyy-MM-dd")+"   ·   "+info.Downloads+L(" 次下载"," downloads"),12,"#D8B778"));
                var card=Card(body);
                card.Margin=new Thickness(0,0,0,12);
                results.Children.Add(card);
            }
            count.Text=results.Children.Count+L(" 个项目"," projects");
            if(results.Children.Count==0)results.Children.Add(Txt(L("没有匹配的项目，试试其他关键词或筛选。","No matches. Try another keyword or filter.")));
        }
        async Task Sync()
        {
            if(marketRefreshing)return;
            marketRefreshing=true;
            sync.IsEnabled=false;
            int ok=0;
            var repos=catalog.Select(g=>g[0]).Where(x=>x.Direct && !x.Url.StartsWith(Community.Root)).ToList();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(35));
            try{
                foreach(var item in repos){
                    if(!root.IsLoaded || deadline.IsCancellationRequested)break;
                    online.Text=L("正在查询 ","Checking ")+item.Name+"…";
                    try{ releases[item.Repository]=await Market.LatestAsync(item,deadline.Token);ok++; }
                    catch(System.Net.Http.HttpRequestException e) when(e.StatusCode is System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.TooManyRequests){break;}
                    catch(Exception){ /* Keep the embedded listing and previous metadata. */ }
                }
                refreshSummary=L("已刷新 ","Refreshed ")+ok+"/"+repos.Count+L(" 个来源。直装仅限已校验版本。"," sources. Only verified versions can be installed directly.");
                if(ok==0)refreshSummary=L("上游查询暂不可用或达到限额。仍可下载目录内的版本。","Release lookup unavailable or rate-limited. Catalog downloads still work.");
                online.Text=refreshSummary;
                Render();
            }finally{ marketRefreshing=false;sync.IsEnabled=true; }
        }
        sync.Click+=async (_,__)=>await Sync();
        sort.SelectionChanged+=(_,__)=>{marketSort=sort.SelectedIndex;Render();if(marketSort is 1 or 2 && releases.Count==0)_=Sync();};
        search.TextChanged+=(_,__)=>{marketQuery=search.Text;Render();};
        Render();
        if(retrySelection is {} pending)
        {
            retrySelection=null;
            root.Loaded+=Retry;
            void Retry(object sender,RoutedEventArgs e)
            {
                root.Loaded-=Retry;
                if(marketJob==null && target==M.S.Active)_=InstallSelection(pending.Entries,pending.Source);
            }
        }
        return root;
    }

    private async Task DescribeMarket(Listing x, TextBlock text)
    {
        if(x.Url.StartsWith(Community.Root,StringComparison.Ordinal)){
            text.Text=L("社区镜像 · 原作者 ","Community mirror · Creator ")+x.Author;
            return;
        }
        text.Text=L("查询作者发布页…","Checking author releases…");
        try{
            if(!releases.TryGetValue(x.Repository,out var r))
                releases[x.Repository]=r=await Market.LatestAsync(x,CancellationToken.None);
            text.Text=L("上游最新发布  ","Latest upstream release  ")+r.Tag+"  ·  "+r.Published.ToString("yyyy-MM-dd")+"  ·  "+r.Downloads+L(" 次下载"," downloads")+"\n"+r.Notes;
        }catch(Exception){text.Text=L("暂时无法查询上游版本。目录版本仍可下载。","Release lookup unavailable. Catalog downloads still work.");}
    }

    private void ExportMarket(List<Mod> installed)
    {
        var keys=new List<string>();
        var missing=new List<string>();
        foreach(var mod in installed.Where(m=>m.Enabled))
        {
            var x=Market.Items.FirstOrDefault(i=>i.Direct && i.Id==mod.Id && i.Version==mod.Version);
            if(x==null || !File.Exists(Path.Combine(M.L.Package(mod),"original.zip")) ||
                !Fs.Hash(Path.Combine(M.L.Package(mod),"original.zip")).Equals(x.Sha256,StringComparison.OrdinalIgnoreCase))
                missing.Add(mod.Name);
            else keys.Add(x.Key);
        }
        if(keys.Count==0)throw new InvalidOperationException(L("没有可分享的已启用市场模组。","No enabled catalog packages to share."));
        if(missing.Count>0 && !Confirm(L("以下项目不在直装目录内，将不包含在清单中。继续？\n","These entries cannot be shared. Continue without them?\n")+string.Join("\n",missing)))return;
        var dialog=new Microsoft.Win32.SaveFileDialog{Filter="DMM (*.json)|*.json",FileName="playset.json"};
        if(dialog.ShowDialog(this)==true) File.WriteAllText(dialog.FileName,JsonSerializer.Serialize(keys,new JsonSerializerOptions{WriteIndented=true}));
    }
}
