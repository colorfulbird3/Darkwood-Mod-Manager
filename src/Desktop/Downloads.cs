using System;
using System.IO;
using System.Diagnostics;
using System.Linq;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace Dmm;

internal sealed record DownloadRecord(DateTime When,string Label,string State,string Mode,int NexusId,string[] Keys);

public sealed partial class MainWindow
{
    private string HistoryPath=>Path.Combine(M.L.Root,"download-history.json");
    private DownloadRecord[] ReadDownloads()
    {
        if(!File.Exists(HistoryPath))return Array.Empty<DownloadRecord>();
        Fs.Guard(HistoryPath);
        if(new FileInfo(HistoryPath).Length>1048576)throw new InvalidDataException("Download history too large");
        return Fs.Read<DownloadRecord[]>(HistoryPath).Where(r=>r is {Label.Length: <= 1024, Keys.Length: <= 128}).Take(50).ToArray();
    }

    private void LogDownload(string label,string mode,bool success,bool cancelled,int id=0,string[]? keys=null)
    {
        try
        {
            var row=new DownloadRecord(DateTime.UtcNow,label.Length>1000?label[..1000]+"…":label,
                success?"done":cancelled?"cancel":"failed",mode,id,keys??Array.Empty<string>());
            Fs.Write(HistoryPath,ReadDownloads().Prepend(row).Take(50).ToArray());
        }
        catch(Exception){ShellSetFeedback(L("下载历史写入失败","Could not save download history"),"warning");}
    }

    private sealed class SpeedMeter
    {
        private readonly Stopwatch watch=Stopwatch.StartNew();
        private long last;
        private string name="";
        private double speed;
        public string Show(MarketProgress p)
        {
            if(name!=p.Name||p.Bytes<last){name=p.Name;last=0;speed=0;watch.Restart();}
            if(watch.Elapsed.TotalSeconds>=.35){
                speed=(p.Bytes-last)/watch.Elapsed.TotalSeconds;last=p.Bytes;watch.Restart();
            }
            return $"{p.Name}  ·  {p.Bytes/1048576d:N2} MiB"+
                (p.Total>0?$" / {p.Total.Value/1048576d:N2} MiB  ({100d*p.Bytes/p.Total.Value:N0}%)":"")+
                (speed>0?$"  ·  {speed/1024:N0} KiB/s":"");
        }
    }

    private void DownloadHistory()=>ToolsDialog(()=>BuildHistory().ShowDialog());
    private Window BuildHistory()
    {
        var win=ToolWindow(L("下载管理","Downloads"),out var body);
        var list=Stack();
        var history=ReadDownloads();
        if(history.Length==0)list.Children.Add(Txt(L("暂无下载记录","No recent downloads")));
        if(marketJob!=null)body.Children.Add(Btn(L("取消当前下载","Cancel current download"),()=>marketJob?.Cancel()));
        foreach(var r in history)
        {
            var state=r.State=="done"?L("完成","Done"):r.State=="cancel"?L("已取消","Cancelled"):L("失败","Failed");
            var mode=r.Mode=="nexus"?"Nexus":r.Mode=="library"?L("下载","Download"):L("安装","Install");
            var row=Row(Txt($"{r.When.ToLocalTime():MM-dd HH:mm}   {mode} · {state}",13,
                r.State=="done"?"#8FD3A9":"#E8B45A"));
            if(r.State!="done"&&marketJob==null)
                row.Children.Add(Btn(L("重试","Retry"),()=>{win.Close();ToolsDialog(()=>RetryDownload(r));}));
            list.Children.Add(Card(Stack(Txt(r.Label,14),row)));
        }
        body.Children.Add(Stack(Row(Txt(L("最近 50 个任务","Last 50 transfers")),Btn(L("打开下载目录","Open folder"),OpenNexusFolder)),
            ToolScroll(list)));
        return win;
    }

    private void RetryDownload(DownloadRecord r)
    {
        if(marketJob!=null||_shellBusy)return;
        if(r.Mode=="nexus"&&r.NexusId>0)
        {
            if(!nexus.Connected){AccountDialog();return;}
            _=NexusFiles(new NexusEntry(r.NexusId,r.Label,"","",0,DateTime.MinValue,""));
            return;
        }
        if(r.Mode=="library"&&Community.For(r.NexusId) is Listing direct)
        {
            if(Confirm(L("重新下载 ","Download again: ")+direct.Name+" "+direct.Version))
                CommunityTransfer(direct,r.NexusId,false);
            return;
        }
        if(!M.S.Managed||r.Keys.Length==0)throw new InvalidOperationException(L("请先管理游戏","Set up the game first"));
        var entries=r.Keys.Select(Market.Resolve).ToArray();
        if(!Confirm(L("重新安装并启用到 ","Install and enable in ")+M.S.Active+"\n"+string.Join("\n",entries.Select(x=>x.Name+" "+x.Version))))return;
        string? source=null;
        if(entries.Any(x=>!x.Direct))
        {
            if(entries.Length!=1)throw new InvalidDataException("Invalid download plan");
            source=Pick("ZIP (*.zip)|*.zip");
            if(source==null)return;
        }
        discoverMode=false;
        retrySelection=(entries,source);
        ShowPage("market");
    }

    private (Listing[] Entries,string? Source)? retrySelection;
    private void CommunityTransfer(Listing item,int id,bool install)
    {
        if(marketJob!=null)return;
        using var job=new CancellationTokenSource();
        var win=ToolWindow(item.Name,out var body);
        var info=Txt(L("正在连接…","Connecting…"));
        var bar=new ProgressBar{Height=6,Minimum=0,Maximum=100,IsIndeterminate=true};
        var meter=new SpeedMeter();
        bool done=false,success=false;
        body.Children.Add(Stack(info,bar,Btn(L("取消下载","Cancel download"),()=>job.Cancel())));
        win.Closing+=(_,e)=>{if(!done){job.Cancel();e.Cancel=true;}};
        marketJob=job;
        var target=M.S.Active;
        var progress=new Progress<MarketProgress>(p=>{
            if(done)return;
            info.Text=meter.Show(p);bar.IsIndeterminate=p.Total is not >0;
            if(p.Total>0)bar.Value=100d*p.Bytes/p.Total.Value;
        });
        win.Loaded+=async (_,__)=>{
            try{
                if(install){
                    await Task.Run(()=>M.InstallMarketAsync(target,new[]{item},job.Token,progress));
                    ShellSetFeedback(L("已安装并启用至 ","Installed in ")+target,"success");
                }else{
                    var result=await Task.Run(()=>M.DownloadCommunityAsync(item,job.Token,progress));
                    ShellSetFeedback((Community.Manual(item)?L("已保存，未执行：","Saved, not run: "):L("已加入 MOD 库：","Added to library: "))+result,"success");
                }
                success=true;
            }catch(Exception ex){ShellSetFeedback(job.IsCancellationRequested?L("下载已取消","Download cancelled"):ShellErrorText(ex),"error");}
            finally{
                done=true;marketJob=null;
                LogDownload(item.Name+" "+item.Version,install?"install":"library",success,job.IsCancellationRequested,id,new[]{item.Key});
                win.Close();
            }
        };
        win.ShowDialog();
        if(install)RefreshView();

    }
}
