using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;

namespace Dmm;

public sealed partial class MainWindow
{
    private string? DropSource(IDataObject data)
    {
        if(_shellBusy || marketJob!=null || !M.S.Managed || !data.GetDataPresent(DataFormats.FileDrop,false)
            || data.GetData(DataFormats.FileDrop,false) is not string[] { Length:1 } paths)return null;
        var path=paths[0];
        if(!Path.IsPathFullyQualified(path)) return null;
        return Directory.Exists(path)||(File.Exists(path)&&path.EndsWith(".zip",StringComparison.OrdinalIgnoreCase))?path:null;
    }

    private void EnableModDrops()
    {
        AllowDrop=true;
        void Over(object sender,DragEventArgs e)
        {
            if(!e.Data.GetDataPresent(DataFormats.FileDrop,false))return;
            e.Effects=DropSource(e.Data)==null?DragDropEffects.None:DragDropEffects.Copy;
            e.Handled=true;
        }
        PreviewDragEnter+=Over;
        PreviewDragOver+=Over;
        PreviewDrop+=(_,e)=>{
            if(!e.Data.GetDataPresent(DataFormats.FileDrop,false))return;
            e.Handled=true;
            string? path=DropSource(e.Data);
            if(path==null){ShellSetFeedback(L("请在管理游戏后，每次拖入一个 ZIP 或文件夹。","Manage the game first. Drop one ZIP or folder at a time."),"warning");return;}
            Dispatcher.InvokeAsync(()=>{if(!_shellBusy&&marketJob==null&&M.S.Managed) ToolsDialog(()=>ImportMod(File.Exists(path),path));});
        };
    }

    private UIElement ToolsCard()
    {
        var actions=Row(Btn(L("编辑配置","Edit configs"),()=>ToolsDialog(ConfigPicker)),
            Btn(L("联机对比","Compare playsets"),()=>ToolsDialog(CompareDialog)),
            Btn(L("检查冲突","Check conflicts"),()=>ToolsDialog(ConflictDialog)));
        actions.IsEnabled=M.S.Managed;
        return Card(Stack(ShellCardHeader(L("整合包工具","Playset tools"),M.S.Managed?M.S.Active:L("请先接管游戏","Set up game first")),
            Row(actions,Btn(L("下载管理","Downloads"),DownloadHistory))));
    }

    private void ToolsDialog(Action open)
    {
        try { open(); }
        catch(Exception ex){ ShellSetFeedback(ShellErrorText(ex),"error"); }
    }

    private Window ToolWindow(string title,out StackPanel body)
    {
        var win=ShellDialog(title,Math.Min(790,SystemParameters.WorkArea.Width-36),out body);
        ShellOwnDialog(win);
        return win;
    }

    private ScrollViewer ToolScroll(UIElement child) => new(){
        Content=child,MaxHeight=Math.Min(405,SystemParameters.WorkArea.Height*.48),
        VerticalScrollBarVisibility=ScrollBarVisibility.Auto
    };

    private void ConfigPicker()=>BuildConfigPicker().ShowDialog();
    private Window BuildConfigPicker()
    {
        var win=ToolWindow(L("BepInEx 配置","BepInEx settings")+" · "+M.S.Active,out var body);
        var list=Stack();
        var note=Txt(L("选择 UTF-8 .cfg 文件。关闭游戏后才能保存，原文件会自动备份。","Select a UTF-8 .cfg file. Close the game to save. Originals are backed up."),13);
        body.Children.Add(note);
        var files=M.ConfigFiles();
        if(files.Length==0)list.Children.Add(Txt(L("暂无配置，请运行游戏生成配置。","Run the game to generate configuration files.")));
        foreach(var name in files)
            list.Children.Add(Btn(name,()=>{
                try { var doc=M.OpenConfig(name);win.Close();EditConfig(name,doc); }
                catch(Exception ex){note.Text=ShellErrorText(ex);}
            }));
        body.Children.Add(ToolScroll(list));
        return win;
    }

    private void EditConfig(string name,ConfigDocument doc)=>BuildEditor(name,doc).ShowDialog();
    private Window BuildEditor(string name,ConfigDocument doc)
    {
        var win=ToolWindow(name,out var body);
        var editor=new TextBox{Text=doc.Text,AcceptsReturn=true,AcceptsTab=true,
            Height=Math.Min(380,SystemParameters.WorkArea.Height*.45),Padding=new Thickness(8),
            VerticalScrollBarVisibility=ScrollBarVisibility.Auto,HorizontalScrollBarVisibility=ScrollBarVisibility.Auto,
            FontFamily=new System.Windows.Media.FontFamily("Consolas"),FontSize=14};
        var note=Txt(L("请保留节名和键名，仅修改等号右边的值。","Keep sections and names. Edit values after =."),13,"#E8B45A");
        string initial=editor.Text;
        bool saved=false;
        win.Closing+=(_,e)=>{
            if(!saved && editor.Text!=initial && MessageBox.Show(win,L("放弃未保存的更改？","Discard unsaved edits?"),name,
                MessageBoxButton.YesNo,MessageBoxImage.Question)!=MessageBoxResult.Yes)e.Cancel=true;
        };
        body.Children.Add(Stack(editor,note,Row(Btn(L("备份并保存","Back up and save"),()=>{
            try {
                if(editor.Text==initial){win.Close();return;}
                var value=editor.Text.ReplaceLineEndings(doc.Text.Contains("\r\n")?"\r\n":"\n");
                var backup=M.SaveConfig(doc,value);
                saved=true;win.Close();RefreshView();
                ShellSetFeedback(L("已保存，原配置备份：","Saved. Backup: ")+backup,"success");
            }catch(Exception ex){note.Text=ShellErrorText(ex);}
        },true),Btn(L("撤销全部更改","Reset edits"),()=>editor.Text=initial))));
        return win;
    }

    private void CompareDialog()=>BuildCompareDialog().ShowDialog();
    private Window BuildCompareDialog()
    {
        var win=ToolWindow(L("联机对比","Compare playsets"),out var body);
        var result=Stack();
        var note=Txt(L("双方各自导出清单，交换后选择对方的 JSON。包含启用的模组版本、插件和 CFG 的相对文件名与 SHA-256，不包含配置正文。","Exchange reports with your teammate. Includes active mods, versions, relative plugin and CFG filenames and SHA-256 hashes, without file contents."),13);
        void Try(Action action){result.Children.Clear();try{action();}catch(Exception e){result.Children.Add(Txt(ShellErrorText(e),13,"#F29A8F"));}}
        body.Children.Add(Stack(note,Row(Btn(L("导出本机清单","Export report"),()=>Try(()=>{
            var save=new Microsoft.Win32.SaveFileDialog{FileName="DMM-peer.json",Filter="JSON|*.json"};
            if(save.ShowDialog(win)!=true)return;
            var snapshot=M.PeerSnapshot();
            Manager.ComparePeers(snapshot,snapshot);
            var bytes=JsonSerializer.SerializeToUtf8Bytes(snapshot);
            if(bytes.Length>4194304)throw new InvalidDataException("4 MiB limit");
            Fs.Guard(save.FileName);
            File.WriteAllBytes(save.FileName,bytes);
            result.Children.Add(Txt(L("已导出：","Saved: ")+save.FileName));
        }),true),Btn(L("选择队友清单","Compare report"),()=>Try(()=>{
            var open=new Microsoft.Win32.OpenFileDialog{Filter="JSON|*.json"};
            if(open.ShowDialog(win)!=true)return;
            Fs.Guard(open.FileName);
            using var input=File.OpenRead(open.FileName);
            if(input.Length>4194304)throw new InvalidDataException("4 MiB limit");
            var diff=Manager.ComparePeers(M.PeerSnapshot(),JsonSerializer.Deserialize<PeerReport>(input)!);
            result.Children.Add(Txt(diff.Length==0?L("清单一致。仍需确认游戏版本与网络设置。","Reports match. Check game versions and network separately."):L("差异项：","Differences: ")+diff.Length,16));
            foreach(var d in diff.Take(200)){
                var i=d.Local??d.Remote!;
                var why=d.PlayerNameOnly?L("仅 DMF 玩家名不同，无需改成同名","Only DMF player names differ. Keep your own name."):d.Local==null?L("本机缺少","Missing locally"):d.Remote==null?L("队友缺少","Missing on peer"):
                    d.Local.Version!=d.Remote.Version?L("本机 / 队友：","Local / peer: ")+d.Local.Version+" / "+d.Remote.Version:L("文件摘要不同","Hash mismatch");
                result.Children.Add(Txt(i.Kind+" · "+i.Id+"   —   "+why,13,d.PlayerNameOnly?"#AFCBBC":"#E8B45A"));
            }
            if(diff.Length>200)result.Children.Add(Txt(L("仅显示前 200 项","Showing first 200 items")));
        }))),ToolScroll(result)));
        return win;
    }

    private void ConflictDialog()=>BuildConflictDialog().ShowDialog();
    private Window BuildConflictDialog()
    {
        var win=ToolWindow(L("插件与快捷键冲突","Plugin and key conflicts"),out var body);
        var list=Stack();
        var profile=M.Current()??throw new InvalidOperationException();
        foreach(var f in Checks.Validate(M.L,profile).Where(f=>f.Level!="ok"))
            list.Children.Add(Txt(Diagnostic(f.Message),13,"#F29A8F"));
        var ids=profile.Mods.Where(m=>m.Enabled).Select(m=>m.Id).ToArray();
        var configs=new System.Collections.Generic.List<(string,string)>();
        foreach(var name in M.ConfigFiles().Where(n=>ids.Contains(Path.GetFileNameWithoutExtension(n),StringComparer.OrdinalIgnoreCase)))
        {
            try{ configs.Add((name,M.OpenConfig(name).Text)); }
            catch(Exception){list.Children.Add(Txt(L("未能检查：","Not checked: ")+name));}
        }
        foreach(var c in Manager.KeyConflicts(ids,configs))
            list.Children.Add(Txt(c.Key+"   ·   "+string.Join("  /  ",c.Sources),14,"#E8B45A"));
        if(list.Children.Count==0) list.Children.Add(Txt(L("未发现已知冲突","No known conflicts found"),15,"#8FD3A9"));
        body.Children.Add(Stack(Txt(L("检查启用模组的依赖、重复插件和冲突声明。按键提示基于匹配模组 ID 的配置及已知默认值，不会阻止启动。","Checks active dependencies, duplicate plugins and declared conflicts. Key hints use matching config IDs and known defaults. They do not block launch."),13),
            ToolScroll(list),Btn(L("编辑配置","Edit configs"),()=>{win.Close();ToolsDialog(ConfigPicker);})));
        return win;
    }
}
