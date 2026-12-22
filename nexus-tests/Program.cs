using Dmm;
using System.Net;
using System.Text;
using System.Text.Json;
using System.IO.Compression;

string root=Path.Combine(Path.GetFullPath(args[0]),"nexus-test-"+Guid.NewGuid().ToString("N"));
var fixture=Path.GetFullPath(args[1]);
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
