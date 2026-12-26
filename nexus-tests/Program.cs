using Dmm;
using System.Net;
using System.Text;
using System.Text.Json;
using System.IO.Compression;

string root=Path.Combine(Path.GetFullPath(args[0]),"nexus-test-"+Guid.NewGuid().ToString("N"));
var fixture=Path.GetFullPath(args[1]);
var downloads=Directory.CreateDirectory(Path.Combine(root,"browser")).FullName;
var expected=new NexusAsset(19,82,"QOLSprint-19-1-1723696753.zip","1","MAIN",new FileInfo(fixture).Length);
File.Copy(fixture,Path.Combine(downloads,expected.Name));
var watch=new BrowserDownload(downloads,expected);
Check(watch.Page.EndsWith("19?tab=files&file_id=82"),"file link");
var inbox=new Manager(Path.Combine(root,"browser-home"));
using(var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(15))){
    var waiting=watch.WaitAsync(inbox.L.Root,timeout.Token);
    File.Copy(fixture,Path.Combine(downloads,"different.zip"));
    File.Copy(fixture,Path.Combine(downloads,expected.Name+".crdownload"));
    var next=Path.Combine(downloads,expected.Name.Replace(".zip"," (2).zip"));
    using(var write=File.Open(next,FileMode.CreateNew,FileAccess.Write,FileShare.None)){
        write.WriteByte(1);write.Flush();
        await Task.Delay(1900);
        Check(!waiting.IsCompleted,"ignore unrelated files and partial copies");
        write.SetLength(0);write.Position=0;write.Write(File.ReadAllBytes(fixture));write.Flush();
        await Task.Delay(1950);
        Check(!waiting.IsCompleted,"locked file");
    }
    var received=await waiting;
    Check(File.Exists(next)&&Fs.Hash(received)==Fs.Hash(fixture),"browser handoff");
    Check(inbox.AddDownloadToLibrary(received)?.Id=="QOLSprint"&&inbox.LibraryItems().Count==1&&!inbox.S.Managed,"library only");
}
await Reject(()=>new BrowserDownload(downloads,expected).WaitAsync(inbox.L.Root,new CancellationToken(true)));
await Reject(()=>Task.Run(()=>new BrowserDownload(downloads,expected with{Name="../escape.zip"})));
var broken=new BrowserDownload(downloads,expected);
File.WriteAllBytes(Path.Combine(downloads,expected.Name.Replace(".zip"," (3).zip")),new byte[expected.Bytes]);
using(var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(8))){
    try{await broken.WaitAsync(inbox.L.Root,deadline.Token);throw new Exception("corrupt accepted");}catch(InvalidDataException){}
}
Check(!Directory.EnumerateFiles(Path.Combine(inbox.L.Root,"NexusDownloads"),"*.part").Any(),"temp leak");
Console.WriteLine("PASS browser download, duplicates, partial, locked, unrelated, cancellation, invalid names, broken ZIP, library only");

var adapter=new TestService(File.ReadAllBytes(fixture));
using var nexus=new NexusClient(adapter);
void Check(bool ok,string msg){if(!ok)throw new Exception(msg);}
async Task Reject(Func<Task> task){
    try{await task();}
    catch(Exception e)when(e is IOException or InvalidDataException or InvalidOperationException or OperationCanceledException){
        Check(!e.ToString().Contains(TestService.Key) && !e.ToString().Contains("ticket_test"),"credential exposure");return;
    }
    throw new Exception("unexpected success");
}
var links=await nexus.DiscoverAsync(default);
Check(links.Length==85,"pagination/deduplication");
Console.WriteLine("PASS 2 pages, 85 unique records");
await Reject(()=>nexus.ConnectAsync("invalid",default));
foreach(var status in new[]{401,403,429,502,301}){
    adapter.Status=status;
    await Reject(()=>nexus.ConnectAsync(TestService.Key,default));
    Check(!nexus.Connected,"invalid sign-in");
}
adapter.Status=200;
await nexus.ConnectAsync(TestService.Key,default);
Check(nexus.Connected&&!nexus.Premium,"free account");
var file=(await nexus.FilesAsync(19,default)).Single();
string nxm="nxm://darkwood/mods/19/files/75?key=ticket_test&expires=4102444800&user_id=7";
Task<string> Get(string link)=>nexus.DownloadAsync(file,link,root,null,default);
foreach(var l in new[]{"",nxm.Replace("darkwood","othergame"),nxm.Replace("75","999"),nxm.Replace("19","31"),nxm.Replace("4102444800","1"),nxm.Replace("user_id=7","user_id=1"),nxm+"&key=duplicate"}){
    await Reject(()=>Get(l));
}
Check(adapter.Tickets==0,"invalid ticket requested");
var saved=await Get(nxm);
Check(Fs.Hash(saved)==Fs.Hash(fixture),"download bytes");
Console.WriteLine("PASS free account, ticket matching, archive fidelity and errors");
nexus.Disconnect();
await Reject(()=>Get(nxm));
adapter.Premium=true;
await nexus.ConnectAsync(TestService.Key,default);
Check(nexus.Premium,"premium");
foreach(var bad in new[]{"https://cdn.nexusmods.com.invalid/abc","http://cdn.nexusmods.com/abc","https://example.com/","https://other@cdn.nexusmods.com/file"}){
    adapter.Cdn=bad; await Reject(()=>Get(""));
}
adapter.Cdn=TestService.Host;
adapter.Corrupt=true;
await Reject(()=>Get(""));
adapter.Corrupt=false;
using(var interrupted=new CancellationTokenSource()){
    await Reject(()=>nexus.DownloadAsync(file,"",root,new StopProgress(interrupted),interrupted.Token));
}
var files=await Task.WhenAll(Enumerable.Range(0,60).Select(_=>Get("")));
Check(files.Distinct().Count()==60 && files.All(path=>Fs.Hash(path)==Fs.Hash(fixture)),"corrupt or colliding files");
Check(!Directory.GetFiles(root,"*.part",SearchOption.AllDirectories).Any(),"partial leak");
Console.WriteLine("PASS premium, 60 simulated concurrent transfers, CDN restrictions, cancellation and corrupt payload");
var game=Path.Combine(root,"game");
ZipFile.ExtractToDirectory(args[2],game);
Directory.CreateDirectory(Path.Combine(game,"BepInEx","plugins"));
Directory.CreateDirectory(Path.Combine(game,"BepInEx","config"));
File.WriteAllText(Path.Combine(game,"Darkwood.exe"),"test fixture");
var m=new Manager(Path.Combine(root,"home"));
var saves=Directory.CreateDirectory(Path.Combine(root,"saves")).FullName;
m.Configure(game,saves,true);
m.Adopt("test");
var preview=m.Preview(saved);
try{
    await Reject(()=>Task.Run(()=>m.InstallForProfile(preview,true,"other")));
    m.InstallForProfile(preview,true,"test");
    Check(m.Current()!.Mods.Any(x=>x.Id==preview.Mod.Id),"install");
}finally{Packages.DiscardMarketPreview(preview);}
Console.WriteLine("PASS playset guard and install "+preview.Mod.Id);
sealed class StopProgress : IProgress<MarketProgress>{
    private readonly CancellationTokenSource c;
    public StopProgress(CancellationTokenSource token){c=token;}
    public void Report(MarketProgress value)=>c.Cancel();
}
sealed class TestService:HttpMessageHandler {
    public const string Key="offline-nexus-test-key";
    public const string Host="https://mirror.nexus-cdn.com/test.zip";
    public int Status=200, Tickets;
    public bool Premium,Corrupt;
    public string Cdn=Host;
    readonly byte[] archive;
    public TestService(byte[] data){archive=data;}
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r,CancellationToken ct){
        var uri=r.RequestUri!;
        var answer=new HttpResponseMessage((HttpStatusCode)Status);
        if(Status!=200)return answer;
        bool auth=r.Headers.TryGetValues("apikey",out var v)&&v.Single()==Key;
        if(uri.Host=="mirror.nexus-cdn.com"){
            if(auth||r.Headers.Contains("Cookie"))throw new Exception("credentials sent to CDN");
            answer.Content=new ByteArrayContent(Corrupt?new byte[archive.Length]:archive);
            return answer;
        }
        if(uri.Host!="api.nexusmods.com")throw new Exception("wrong host");
        object payload;
        if(uri.AbsolutePath=="/v2/graphql"){
            if(auth)throw new Exception("public request with secret");
            bool second=(await r.Content!.ReadAsStringAsync(ct)).Contains("offset:50");
            var nodes=Enumerable.Range(second?50:1,second?36:50).Select(i=>new{modId=i,name="Entry"+i,author="a",version="1",downloads=20,updatedAt="2026-01-02T00:00:00Z",summary="example"});
            payload=new{data=new{mods=new{totalCount=86,nodes}}};
        }
        else if(!auth)throw new Exception("missing key");
        else if(uri.AbsolutePath=="/v1/users/validate.json")payload=new{user_id=7,name="test",is_premium=Premium};
        else if(uri.AbsolutePath=="/v1/games/darkwood/mods/19/files.json"){
            payload=new{files=new[]{new{file_id=75,file_name="qol.zip",category_id=1,category_name="MAIN",version="1",size_in_bytes=archive.Length}}};
        }
        else if(uri.AbsolutePath=="/v1/games/darkwood/mods/19/files/75/download_link.json"){
            Interlocked.Increment(ref Tickets);
            if(Premium?uri.Query!="":uri.Query!="?key=ticket_test&expires=4102444800")throw new Exception("invalid parameters");
            payload=new[]{new{URI=Cdn}};
        }else throw new Exception("unexpected request");
        answer.Content=new StringContent(JsonSerializer.Serialize(payload),Encoding.UTF8,"application/json");return answer;
    }
}
