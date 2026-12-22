using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Dmm;

public sealed partial class MainWindow
{
    private readonly NexusClient nexus = new();
    private NexusEntry[]? nexusRows;
    private bool discoverMode;
    private string discoveryQuery="";
    private int discoverySort;
    private string NexusCache => Path.Combine(M.L.Root,"nexus-darkwood-v1.json");
    private string NexusFolder => Path.Combine(M.L.Root,"NexusDownloads");
    private string AccountText => nexus.Connected ? nexus.Username+" · "+(nexus.Premium?"Premium":L("普通账号","Free")) : L("连接账号","Connect account");
    private static void OpenSite(string url) => Process.Start(new ProcessStartInfo(url){UseShellExecute=true});
    private void OpenNexusFolder()
    {
        Fs.Guard(NexusFolder);
        Directory.CreateDirectory(NexusFolder);
        OpenSite(NexusFolder);
    }
    private UIElement AccountCard()=>Card(Stack(Txt("Nexus Mods",17),
        Txt(L("本地测试 · 仅本次运行有效，退出即断开。","Local testing · Session only. Closing DMM disconnects the account."),13,"#AFBFB3"),
        Row(Btn(AccountText,AccountDialog,true),Btn(L("下载目录","Downloads"),OpenNexusFolder))));

    private void AccountDialog()
    {
        var window=ShellDialog("Nexus Mods",520,out var body);
        if(nexus.Connected){
            body.Children.Add(Stack(Txt(AccountText),Row(Btn(L("断开账号","Disconnect"),()=>{nexus.Disconnect();window.Close();},true),
                Btn(L("关闭","Close"),window.Close))));
        }else{
            using var cancel=new CancellationTokenSource(TimeSpan.FromMinutes(10));
            var password=new PasswordBox{Padding=new Thickness(9),MaxLength=4096,MinHeight=38};
            var hint=Txt(L("在 Nexus 账号设置中生成个人 API Key，粘贴到下方。不要输入账号密码。仅发往 api.nexusmods.com 验证，不写入磁盘。","Paste a personal API key from Nexus account settings. Do not enter your password. The key is sent only to api.nexusmods.com and kept in memory."),14);
            var error=Txt("",13,"#E8B45A");
            var login=Btn(L("验证并连接","Verify and connect"),()=>{},true);
            login.Click+=async (_,__)=>{
                if(!login.IsEnabled)return;
                login.IsEnabled=false;
                error.Text=L("验证中…","Validating…");
                try{
                    var task=nexus.ConnectAsync(password.Password,cancel.Token);
                    password.Clear();
                    await task;
                    if(window.IsVisible)window.Close();
                }catch(Exception e){error.Text=SafeNexusError(e);}
                finally{login.IsEnabled=true;}
            };
            body.Children.Add(Stack(hint,Btn(L("打开 Nexus API 设置 ↗","Open Nexus API settings ↗"),
                ()=>OpenSite("https://www.nexusmods.com/users/myaccount?tab=api")),password,error,
                Row(login,Btn(L("取消","Cancel"),window.Close))));
            window.Closed+=(_,__)=>{cancel.Cancel();password.Clear();};
            window.ShowDialog();
            RefreshView();
            return;
        }
        window.ShowDialog();
        RefreshView();
    }

    // Never display transport exceptions containing signed URLs or authentication fields.
    private string SafeNexusError(Exception e)=>e switch{
        OperationCanceledException=>L("已取消或超时。","Cancelled or timed out."),
        InvalidDataException=>L("文件、密钥或 NXM 链接无效。请检查账号、文件编号和过期时间。","Invalid file, key or NXM link. Check account, file ID and expiry."),
        IOException io when io.GetType()==typeof(IOException) && (io.Message.StartsWith("HTTP ")||io.Message.Contains(" / "))=>io.Message,
        _=>L("请求失败，请检查网络、权限及磁盘空间。","Request failed. Check network, permissions and disk space.")
    };

    private UIElement DiscoveryPage()
    {
        var search=new TextBox{MinWidth=215,Text=discoveryQuery,Padding=new Thickness(8),MinHeight=36};
        var sort=new ComboBox{ItemsSource=new[]{L("最近更新","Last updated"),L("下载量","Downloads"),L("名称","Name")},SelectedIndex=discoverySort,Height=36,MinWidth=112};
        var status=Txt("",13,"#E8B45A");
        var count=Txt("",13,"#BECDBF");
        var list=new StackPanel();
        var pager=new WrapPanel();
        int page=0;
        const int pageSize=10;
        var refresh=Btn(L("同步目录","Sync catalog"),()=>{},true);
        var tabs=Row(Btn(L("← 精选直装","← Featured"),()=>{discoverMode=false;ShowPage("market");}),
            Btn("Nexus Mods · "+AccountText,AccountDialog),Btn(L("下载目录","Downloads"),OpenNexusFolder),
            Btn(L("其他来源","Other sources"),OtherSources));
        var root=Stack(Txt(L("发现模组","Discover mods"),24,"#F5EFE2"),tabs,
            Txt(L("Nexus Mods 提供目录。收录不代表兼容或通过安全审核。请先阅读作者说明。","Catalog by Nexus Mods. Listings are not compatibility or safety endorsements. Read the author's instructions first."),13,"#BBC9C1"),
            Row(Txt(L("搜索","Search")),search,sort,refresh,count),status,pager,list);

        void Draw()
        {
            list.Children.Clear();pager.Children.Clear();
            var filtered=(nexusRows??Array.Empty<NexusEntry>()).Where(x=>
                (x.Name+" "+x.Author+" "+x.Summary+" "+x.ModId).Contains(discoveryQuery.Trim(),StringComparison.OrdinalIgnoreCase));
            var entries=(discoverySort switch{1=>filtered.OrderByDescending(x=>x.Downloads),2=>filtered.OrderBy(x=>x.Name),_=>filtered.OrderByDescending(x=>x.UpdatedAt)}).ToArray();
            count.Text=entries.Length+" / "+(nexusRows?.Length??0);
            int last=Math.Max(0,(entries.Length-1)/pageSize);
            page=Math.Min(page,last);
            for(int i=0;i<=last;i++){
                int index=i;
                pager.Children.Add(ShellActionBtn((i+1).ToString(),()=>{page=index;Draw();_shellScroll.ScrollToTop();},i==page));
            }
            foreach(var x in entries.Skip(page*pageSize).Take(pageSize))
            {
                var actions=Row(Btn(L("作者页面 ↗","Mod page ↗"),()=>OpenSite(x.Page)));
                if(x.ModId!=52)
                    actions.Children.Insert(0,ShellActionBtn(nexus.Connected?L("选择文件","Choose file"):L("官网下载 ↗","Files ↗"),()=>{
                        if(nexus.Connected) NexusFiles(x);
                        else OpenSite(x.Page+"?tab=files");
                    },true));
                var exact=Market.Items.FirstOrDefault(v=>v.Url==x.Page);
                if(exact!=null && M.S.Managed)
                    actions.Children.Add(ShellActionBtn(L("校验本地 ZIP","Verify local ZIP"),()=> {
                        discoverMode=false;marketFilter=2;marketQuery=exact.Id;ShowPage("market");
                    },false));
                var summary=Txt(x.Summary,13,"#BDCBBF");
                summary.MaxHeight=62;summary.TextTrimming=TextTrimming.CharacterEllipsis;
                summary.ToolTip=x.Summary;
                var card=Card(Stack(Txt(x.Name,17,"#F5EFE2"),
                    Txt($"#{x.ModId}   ·   {x.Author}   ·   v{x.Version}   ·   {x.UpdatedAt:yyyy-MM-dd}   ·   ↓ {x.Downloads:N0}",13,"#E8B45A"),summary,actions));
                card.Margin=new Thickness(0,0,0,10);
                list.Children.Add(card);
            }
            if(entries.Length==0)list.Children.Add(Txt(L("暂无匹配，请同步或更换关键词。","No matches. Sync or search another term.")));
        }

        async Task Sync()
        {
            if(!refresh.IsEnabled)return;
            refresh.IsEnabled=false;
            status.Text=L("正在同步 Darkwood 目录…","Syncing Darkwood catalog…");
            using var stop=new CancellationTokenSource(TimeSpan.FromMinutes(2));
            RoutedEventHandler cancel=(_,__)=>stop.Cancel();
            root.Unloaded+=cancel;
            try{
                var rows=await nexus.DiscoverAsync(stop.Token);
                stop.Token.ThrowIfCancellationRequested();
                nexusRows=rows;
                Draw();
                try{
                    Fs.Write(NexusCache,rows);
                    status.Text=L("最新同步  ","Synced  ")+DateTime.Now.ToString("g");
                }catch{status.Text=L("同步成功，但未保存本地缓存。","Synced. Local cache unavailable.");}
            }catch(Exception e){status.Text=SafeNexusError(e)+(nexusRows!=null?L("  正在显示上次结果。","  Showing previous results."):"");}
            finally{root.Unloaded-=cancel;refresh.IsEnabled=true;}
        }
        root.Loaded+=async (_,__)=>{
            bool stale=true;
            try{
                Fs.Guard(NexusCache);
                var f=new FileInfo(NexusCache);
                if(f.Exists && f.Length<8*1024*1024)
                {
                    var cached=Fs.Read<NexusEntry[]>(NexusCache);
                    if(cached.Length is >0 and <=5000 && cached.All(x=>x is {ModId:>0,Name:not null,Summary:not null})){
                        nexusRows??=cached;
                        status.Text=L("本地缓存  ","Cached  ")+f.LastWriteTime.ToString("g");
                        stale=DateTime.UtcNow-f.LastWriteTimeUtc>TimeSpan.FromHours(4);
                    }
                }
            }catch{ /* A broken cache should not prevent a live sync. */ }
            Draw();
            if(stale)await Sync();
        };
        refresh.Click+=async (_,__)=>await Sync();
        search.TextChanged+=(_,__)=>{discoveryQuery=search.Text;page=0;Draw();};
        sort.SelectionChanged+=(_,__)=>{discoverySort=sort.SelectedIndex;page=0;Draw();};
        return root;
    }

    private void OtherSources()
    {
        var win=ShellDialog(L("其他来源 · 手动安装","Other sources · Manual setup"),570,out var body);
        var sources=new (string Name,string Link)[]{
            ("Reoccurring Nightmare · Mod DB","https://www.moddb.com/mods/darkwood-reoccurring-nightmare"),
            ("Darkwood Multiplayer Framework · Mod DB","https://www.moddb.com/mods/darkwood-multiplayer-framework-dmf"),
            ("Darkwood · Mod DB","https://www.moddb.com/games/darkwood/mods"),
            ("Inventory Resizer · GitHub","https://github.com/xamionex/InventoryResizer"),
            ("Darkwood Save Editor · GitHub","https://github.com/deans-bradley/darkwood-editor"),
            ("Darkwood Hard Mod · GitHub","https://github.com/Keter-303/darkwood-hard-mod"),
            ("YokWare DWMP · GitHub","https://github.com/Warexpor/DarkwoodMP-YokWare"),
            ("Darkwood Co-op Launcher · GitHub","https://github.com/felipescoutfx/darkwood-coop-launcher")
        };
        body.Children.Add(Txt(L("大型改版、启动器和源码请按作者说明操作，不要直接导入插件目录。","Follow author instructions for overhauls, launchers and source projects. Do not install them as plugins.")));
        var stack=Stack();
        var scroll=new ScrollViewer{Content=stack,MaxHeight=320,VerticalScrollBarVisibility=ScrollBarVisibility.Auto};
        foreach(var x in sources)stack.Children.Add(ShellActionBtn(x.Name+" ↗",()=>OpenSite(x.Link),false));
        body.Children.Add(scroll);
        var extra=Btn(L("查找 GitHub 项目","Find GitHub projects"),()=>{});
        var hint=Txt(L("搜索结果仅提供仓库链接，未经验证。","Search results are unverified repository links."),12,"#E8B45A");
        body.Children.Add(hint);
        body.Children.Add(extra);
        using var cts=new CancellationTokenSource();
        win.Closed+=(_,__)=>cts.Cancel();
        extra.Click+=async (_,__)=> {
            if(!extra.IsEnabled)return;
            extra.IsEnabled=false;
            hint.Text=L("查询中…","Searching…");
            try{
                var repos=await Market.FindProjectsAsync(cts.Token);
                int added=0;
                foreach(string repo in repos){
                    string link="https://github.com/"+repo;
                    if(sources.Any(s=>s.Link.Equals(link,StringComparison.OrdinalIgnoreCase)))continue;
                    stack.Children.Add(ShellActionBtn(repo+" ↗",()=>OpenSite(link),false));
                    added++;
                }
                hint.Text=L("新增候选仓库（仅供查看） · ","New candidates · Links only · ")+added;
                scroll.ScrollToEnd();
            }catch{extra.IsEnabled=true;hint.Text=L("查询失败，请稍后重试。","Search unavailable. Retry later.");}
        };
        body.Children.Add(Btn(L("关闭","Close"),win.Close));
        win.ShowDialog();
    }

    private void NexusFiles(NexusEntry x)
    {
        var win=ShellDialog("Nexus Mods",590,out var body);
        var files=new ComboBox{Height=38,MaxDropDownHeight=230};
        var ticket=new PasswordBox{MaxLength=4096,MinHeight=36,Padding=new Thickness(8)};
        var chosen=Txt("",12,"#BAC8BE");
        files.SelectionChanged+=(_,__)=>{if(files.SelectedItem is NexusAsset f)chosen.Text=$"#{f.ModId} / {f.FileId}  ·  "+f.Name;};
        var info=Txt(L("读取文件列表…","Loading files…"),13,"#E8B45A");
        var get=Btn(L("下载到本机","Download"),()=>{},true);
        get.IsEnabled=false;
        var bar=new ProgressBar{Height=5,Minimum=0,Maximum=100};
        using var cancel=new CancellationTokenSource();
        string? saved=null;
        bool busy=false;
        var open=Btn(L("官网文件页 ↗","Files on Nexus ↗"),()=>OpenSite(x.Page+"?tab=files"));
        body.Children.Add(Stack(Txt(x.Name,17),files,chosen,Txt(nexus.Premium?
            L("Premium · 直接下载选中的文件。","Premium · Download the selected file directly."):
            L("普通账号 · 在原站点击 Mod manager download，复制对应文件的完整 nxm:// 链接并粘贴到下方。若网站不提供该链接，请手动下载。","Free account · Use Mod manager download on Nexus and paste the matching nxm:// link. If unavailable, use manual download."),14),
            ticket,bar,info,Row(get,open,Btn(L("取消","Cancel"),()=>{cancel.Cancel();if(!busy)win.Close();}))));
        if(nexus.Premium)ticket.Visibility=Visibility.Collapsed;
        win.Closing+=(_,e)=>{cancel.Cancel();if(busy)e.Cancel=true;};
        win.Loaded+=async (_,__)=>{
            try{
                var rows=await nexus.FilesAsync(x.ModId,cancel.Token);
                files.ItemsSource=rows;
                if(rows.Length>0)files.SelectedIndex=0;
                get.IsEnabled=rows.Length>0;
                info.Text=rows.Length>0?L("仅保存文件。ZIP 可在下载后预览导入。","Save only. ZIPs can be reviewed after download."):L("暂无可用文件。","No available files.");
            }catch(Exception e){info.Text=SafeNexusError(e);}
        };
        get.Click+=async (_,__)=>{
            if(busy || files.SelectedItem is not NexusAsset file)return;
            busy=true;get.IsEnabled=false;files.IsEnabled=false;
            info.Text=L("正在获取下载地址…","Requesting download…");
            try{
                var progress=new Progress<MarketProgress>(p=>{
                    if(!busy)return;
                    bar.IsIndeterminate=p.Total==null;
                    if(p.Total>0)bar.Value=p.Bytes*100.0/p.Total.Value;
                    info.Text=$"{p.Bytes/1024:N0} KB";
                });
                var task=nexus.DownloadAsync(file,ticket.Password,M.L.Root,progress,cancel.Token);
                ticket.Clear();
                saved=await task;
            }catch(Exception e){info.Text=SafeNexusError(e);}
            finally{
                busy=false;get.IsEnabled=true;files.IsEnabled=true;
                if(saved!=null||cancel.IsCancellationRequested)win.Close();
            }
        };
        win.ShowDialog();
        ticket.Clear();
        if(saved==null)return;
        ShellSetFeedback(L("下载完成：","Saved to ")+saved,"success");
        if(!M.S.Managed||!saved.EndsWith(".zip")||!Confirm(L("下载完成。预览此第三方 ZIP？请核对作者、文件和安装要求，仅安装可信插件。","Review this third-party ZIP? Verify the author, files and requirements. Install only trusted plugins.")+"\n"+saved))return;
        string target=M.S.Active;
        var preview=M.Preview(saved);
        try{
            if(preview.NeedsMapping)throw new InvalidOperationException(L("不是自动识别的插件。已保留下载文件，请先查看作者说明。","Unrecognized package. Download kept. Check author instructions."));
            if(PlaysetShowImportDialog(preview,out var draft,out var enabled,out var display))
                Run(()=>M.InstallForProfile(draft,enabled,target),L("已安装 ","Installed ")+display);
        }finally{Packages.DiscardMarketPreview(preview);}
    }
}
