using Dmm;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Text.Json;

static class Stress
{
    const BindingFlags Flags=BindingFlags.NonPublic|BindingFlags.Instance;
    static void Check(bool ok,string msg){if(!ok)throw new Exception(msg);}
    static IEnumerable<DependencyObject> Tree(DependencyObject root)
    {
        foreach(var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        { yield return child; foreach(var x in Tree(child))yield return x; }
    }
    private sealed class CancelOnProgress : IProgress<MarketProgress>
    {
        private readonly CancellationTokenSource source;
        private readonly bool cancel;
        public CancelOnProgress(CancellationTokenSource source,bool cancel){ this.source=source;this.cancel=cancel; }
        public void Report(MarketProgress value){if(cancel)source.Cancel();}
    }

    public static void Run(string[] args)
    {
        string root=Path.GetFullPath(args[0]);
        if(!File.Exists(Path.Combine(root,"evidence","match","endpoints.jsonl"))||!root.Contains("_dmf_harness"))
            throw new ArgumentException("Expected isolated paired lab");
        var folder=Directory.CreateDirectory(Path.Combine(root,"evidence","tools-"+DateTime.Now.ToString("HHmmssfff"))).FullName;
        Console.WriteLine(folder);
        var host=new Manager(Path.Combine(root,"home-host"));
        var client=new Manager(Path.Combine(root,"home-client"));
        string cfg=Manager.DmfAdapterId+".cfg";
        var doc=host.OpenConfig(cfg);
        var before=host.PeerSnapshot();
        var other=client.PeerSnapshot();
        Check(Manager.ComparePeers(before,other).Single().PlayerNameOnly,"name only");
        for(int i=0;i<100;i++)
        {
            var saved=JsonSerializer.SerializeToUtf8Bytes(host.PeerSnapshot());
            Check(Manager.ComparePeers(JsonSerializer.Deserialize<PeerReport>(saved)!,client.PeerSnapshot()).Single().PlayerNameOnly,"peer check");
            Check(host.OpenConfig(cfg).Text==doc.Text,"config read");
        }
        File.WriteAllText(Path.Combine(folder,"host-report.json"),JsonSerializer.Serialize(before));
        File.WriteAllText(Path.Combine(folder,"client-report.json"),JsonSerializer.Serialize(other));
        var many=new PeerReport(1,Enumerable.Range(0,10000).Select(n=>new PeerItem("plugins","test/"+n,"",new string('a',64))).ToArray());
        var altered=new PeerReport(1,many.Items.Select((x,n)=>n%2==0?x with{Hash=new string('b',64)}:x).ToArray());
        for(int i=0;i<20;i++)Check(Manager.ComparePeers(many,altered).Length==5000,"diff");
        Console.WriteLine("PASS 100 disk report pairs + config reads, 20 x 10,000 items");
        var keys=Enumerable.Range(0,1000).Select(n=>("test"+n+".cfg","[Keys]\nHotKey = "+(n%2==0?"Ctrl + F6":"F6 + Control"))).ToArray();
        var ids=Enumerable.Range(0,1000).Select(n=>"test"+n).ToArray();
        for(int i=0;i<25;i++)Check(Manager.KeyConflicts(ids,keys).Single().Sources.Length==1000,"hotkeys");
        Check(Manager.KeyConflicts(new[]{Manager.DmfAdapterId,"dw.forestorder.backpack"},new[]{("dw.forestorder.backpack.cfg","sortkey = F7")}).Length==0,"SortKey");
        Console.WriteLine("PASS 25 x 1000 key conflicts, Ctrl/Control, SortKey override");
        var win=new MainWindow(host.L.Root);
        object Call(string name,params object[] values)=>typeof(MainWindow).GetMethod(name,Flags)!.Invoke(win,values)!;
        for(int i=0;i<100;i++)Call("LogDownload","sample "+i,"install",i%3==0,i%3==1,0,new[]{"demo@1"});
        Check(((Array)Call("ReadDownloads")).Length==50,"history");
        foreach(string name in new[]{"BuildEditor","BuildConfigPicker","BuildCompareDialog","BuildConflictDialog","BuildHistory"})
        {
            var popup=(Window)(name=="BuildEditor"?Call(name,cfg,doc):Call(name));
            var view=(FrameworkElement)popup.Content;
            view.Measure(new Size(790,850));
            view.Arrange(new Rect(0,0,790,view.DesiredSize.Height));view.UpdateLayout();
            if(name=="BuildEditor"){
                var edit=Tree(view).OfType<TextBox>().Single();
                var initial=edit.Text;
                for(int i=0;i<50;i++)edit.Text=initial.Replace("PlayerName = host","PlayerName = sample"+i);
                edit.Text=initial;
            }
            var image=new RenderTargetBitmap(790,(int)Math.Ceiling(view.ActualHeight),96,96,PixelFormats.Pbgra32);
            image.Render(view);
            var enc=new PngBitmapEncoder();enc.Frames.Add(BitmapFrame.Create(image));
            using(var fs=File.Create(Path.Combine(folder,name+".png")))enc.Save(fs);
            popup.Close();
        }
        Console.WriteLine("PASS WPF rendered five views, 50 edits, 100 download records");
        var temp=new Layout(Path.Combine(folder,"preview"));
        var entry=Market.Items.Single(i=>i.Id=="QOLSprint");
        string zip=Path.Combine(args[1],entry.Sha256+".zip");
        var src=Path.Combine(folder,"drop");
        System.IO.Compression.ZipFile.ExtractToDirectory(zip,src);
        for(int i=0;i<100;i++){
            var path=i%2==0?zip:src;
            Check((string)Call("DropSource",new DataObject(DataFormats.FileDrop,new[]{path}))==path,"drop");
            var preview=Packages.Inspect(temp,path);
            try{Check(preview.Mod.Id==entry.Id,"preview");}
            finally{Packages.DiscardMarketPreview(preview);}
            Check(!Directory.Exists(preview.Folder),"leaked preview");
        }
        Console.WriteLine("PASS 50 ZIP and 50 directory drop previews with cleanup");
        var tempRoot=Directory.CreateDirectory(Path.Combine(folder,"editor")).FullName;
        var tempConfig=Path.Combine(tempRoot,"test.cfg");
        File.WriteAllText(tempConfig,doc.Text,new System.Text.UTF8Encoding(true));
        string previous=doc.Text;
        for(int n=0;n<80;n++)
        {
            var copy=new ConfigDocument("Tools",tempConfig,Fs.Hash(tempConfig).ToUpperInvariant(),previous,true);
            string next=doc.Text.Replace("PlayerName = host","PlayerName = Player"+n);
            string backup=Manager.WriteConfigFile(new Layout(tempRoot),copy,next);
            Check(File.ReadAllText(backup)==previous && File.ReadAllText(tempConfig)==next,"save & backup");
            Check(File.ReadAllBytes(tempConfig).AsSpan().StartsWith(System.Text.Encoding.UTF8.Preamble),"BOM");
            previous=next;
            try{ Manager.WriteConfigFile(new Layout(tempRoot),copy,"[x]\nx=y");throw new Exception("stale write"); }
            catch(IOException){}
        }
        foreach(string invalid in new[]{"","[Broken","[abc]\ninvalid","bad\0=x",new string('x',1048577)})
        {
            try{Manager.WriteConfigFile(new Layout(tempRoot),doc with{ Path=tempConfig },invalid);throw new Exception("unexpected save");}
            catch(InvalidDataException){}
        }
        Check(File.ReadAllText(tempConfig)==previous,"unchanged");
        Console.WriteLine("PASS 80 atomic config saves with backups, BOM, stale and invalid input");
        foreach(var id in new[]{Manager.DmfAdapterId,"com.darkwoodmp.coop","dw.forestorder.backpack"})
        {
            var listing=Market.Items.First(x=>x.Id==id);
            var preview=Packages.Inspect(temp,Path.Combine(args[1],listing.Sha256+".zip"));
            try{Packages.Commit(temp,preview);}
            finally{Packages.DiscardMarketPreview(preview);}
        }
        var profile=new Profile{Name="Conflicts",Mods=Packages.List(temp).ToList()};
        foreach(var mod in profile.Mods)mod.Enabled=true;
        Check(Checks.Validate(temp,profile).Any(f=>f.Code=="multiple-network-owners"),"co-op owner detection");
        var realIds=profile.Mods.Select(m=>m.Id);
        Check(Manager.KeyConflicts(realIds,new[]{("dw.forestorder.backpack.cfg","SortKey = F6")}).Single().Key=="F6","F6 overlap");
        Check(!Manager.KeyConflicts(realIds,new[]{("dw.forestorder.backpack.cfg","SortKey = F7")}).Any(),"F7 clear");
        Console.WriteLine("PASS real DMF + DarkwoodMP conflict, Forest Order F6 and F7");
        var wrong=Path.Combine(folder,"corrupt.zip");
        File.WriteAllText(wrong,"broken");
        Parallel.For(0,64,new ParallelOptions{MaxDegreeOfParallelism=4},n=>{
            var dest=Path.Combine(folder,n+".part");
            try{
                using var stop=new CancellationTokenSource();
                try{
                    Market.Fetch(entry,dest,n%2==0?wrong:zip,new CancelOnProgress(stop,n%2==1),stop.Token).GetAwaiter().GetResult();
                    throw new Exception("invalid download accepted");
                }
                catch(OperationCanceledException) when(n%2==1){}
                catch(InvalidDataException) when(n%2==0){}
                File.Delete(dest);
                Market.Fetch(entry,dest,zip,null,default).GetAwaiter().GetResult();
                Check(Fs.Hash(dest).Equals(entry.Sha256,StringComparison.OrdinalIgnoreCase),"retry mismatch");
            }finally{File.Delete(dest);}
        });
        Console.WriteLine("PASS 32 corrupt, 32 cancelled, 64 local retries");
        if(Doctor.Running(host.S.Game)){
            try{host.SaveConfig(doc,doc.Text);throw new Exception("write guard");}catch(InvalidOperationException){}
            Check(host.OpenConfig(cfg).Hash==doc.Hash,"write protection");
            Console.WriteLine("PASS game-running lock");
        }
        win.Close();
        if(args[2]=="network"){
            var item=Community.For(27)!;
            string target=Path.Combine(folder,"verified.zip");
            using var stop=new CancellationTokenSource(TimeSpan.FromSeconds(50));
            Market.Fetch(item,target,null,null,stop.Token).GetAwaiter().GetResult();
            Check(Fs.Hash(target).Equals(item.Sha256,StringComparison.OrdinalIgnoreCase),"network");
            Console.WriteLine("PASS real GitHub download SHA-256 "+item.Sha256);
        }
    }
}
