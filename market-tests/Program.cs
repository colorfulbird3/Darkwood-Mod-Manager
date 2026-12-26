using Dmm;
using System.Text.Json;
using System.IO.Compression;
using System.Diagnostics;

if(args.Length!=3) throw new ArgumentException("Expected scratch parent, BepInEx ZIP, directory of ZIPs named by SHA-256.");
var root=Path.Combine(Path.GetFullPath(args[0]),"market-"+Guid.NewGuid().ToString("N"));
var watch=Stopwatch.StartNew();
var game=Path.Combine(root,"game");
var saves=Path.Combine(root,"saves");
var home=Path.Combine(root,"home");
Directory.CreateDirectory(saves);
Directory.CreateDirectory(game);
ZipFile.ExtractToDirectory(args[1],game);
Directory.CreateDirectory(Path.Combine(game,"BepInEx","plugins"));
Directory.CreateDirectory(Path.Combine(game,"BepInEx","config"));
File.WriteAllText(Path.Combine(game,"Darkwood.exe"),"test fixture, not executable");
var m=new Manager(home);
m.Configure(game,saves,true);
m.Adopt("Market");
string FileOf(Listing x)=>Path.Combine(Path.GetFullPath(args[2]),x.Sha256+".zip");
Listing Item(string name)=>Market.Items.First(x=>x.Name==name);
var a=Item("Forest Order");
var dmf=Item("Darkwood Multiplayer Framework");
var mp=Item("DarkwoodMP");
var variants=Market.Items.Where(x=>x.Name=="Darkwood Customizer").ToArray();
void Check(bool pass,string name){if(!pass)throw new Exception(name);}
async Task Reject(Func<Task> f,string expected){
    try{await f();}
    catch(Exception e) when(e.ToString().Contains(expected,StringComparison.OrdinalIgnoreCase)){return;}
    throw new Exception("Expected failure: "+expected);
}
Task Install(Listing x,CancellationToken token=default)=>m.InstallMarketAsync("Market",new[]{x},token,local:FileOf(x));
foreach(var x in Market.Items){
    var path=FileOf(x);
    Check(Fs.Hash(path).Equals(x.Sha256,StringComparison.OrdinalIgnoreCase),x.Key);
    if(Community.Packed(x)){
        var profile="Packed"+x.Id.Length;m.Create(profile);m.Switch(profile);
        await m.InstallMarketAsync(profile,new[]{x},default,local:path);
        Check(m.Current()!.Mods.Any(v=>v.Id==x.Id && v.Version==x.Version && v.Enabled),x.Key);
        m.Switch("Market");
        continue;
    }
    var preview=m.Preview(path);
    Check(!preview.NeedsMapping && preview.Mod.Id==x.Id && preview.Mod.Version==x.Version,x.Key);
}
Console.WriteLine("PASS "+Market.Items.Count+" archives");
for(int i=0;i<10000;i++){
    var plan=Market.ReadPlan(JsonSerializer.Serialize(new[]{dmf.Key,a.Key}));
    Check(plan[1]==a,"resolve");
}
Console.WriteLine("PASS 10000 plan parses");
foreach(var bad in new[]{"[]","[\"https://example.invalid/file.zip\"]",JsonSerializer.Serialize(new[]{a.Key,a.Key}),JsonSerializer.Serialize(new[]{variants[0].Key,variants[1].Key})}){
    try{Market.ReadPlan(bad);throw new Exception("accepted invalid plan");}catch(InvalidDataException){}
}
await Install(a);
await Install(dmf);
string Stamp()=>Fs.Tree(m.L.ProfileDir("Market"))+Fs.Tree(Path.Combine(game,"BepInEx","plugins"));
var before=Stamp();
await Reject(()=>Install(mp),"multiple-network-owners");
await Reject(()=>m.InstallMarketAsync("Other",new[]{a},default,local:FileOf(a)),"Active playset changed");
await Reject(()=>Install(a with{Url="https://example.invalid/x.zip"}),"Invalid install plan");
for(int i=0;i<40;i++){
    await Reject(()=>m.InstallMarketAsync("Market",new[]{a},default,local:FileOf(dmf)),"SHA-256 mismatch");
    await Reject(()=>Install(a,new CancellationToken(true)),"CanceledException");
}
Check(Stamp()==before,"mutation after failure");
Console.WriteLine("PASS conflicts, wrong profile, forged URL, 40 corrupt archives, 40 cancellations");
using var cancel=new CancellationTokenSource();
using var arrived=new ManualResetEventSlim();
using var resume=new ManualResetEventSlim();
var interrupted=Task.Run(()=>m.InstallMarketAsync("Market",new[]{dmf},cancel.Token,
    new Signal(_=>{arrived.Set();resume.Wait(TimeSpan.FromSeconds(10));}),FileOf(dmf)));
Check(arrived.Wait(TimeSpan.FromSeconds(5)),"progress");
try{
    await Task.WhenAll(Enumerable.Range(0,64).Select(_=>Reject(()=>Install(a),"Download in progress")));
}finally{cancel.Cancel();resume.Set();}
await Reject(()=>interrupted,"CanceledException");
Check(Stamp()==before,"cancel mutation");
await m.InstallMarketAsync("Market",Market.ReadPlan(JsonSerializer.Serialize(new[]{a.Key,dmf.Key})),default);
Check(m.Current()!.Mods.Count(x=>x.Enabled)==2,"cached plan");
try{
 await m.InstallMarketAsync("Market",new[]{a,mp},default);
 throw new Exception("invalid batch accepted");
}catch(InvalidOperationException e) when(e.Message.Contains("multiple-network-owners")){}
Check(m.Current()!.Mods.All(x=>x.Id!=mp.Id),"failed batch changed active profile");
Console.WriteLine("PASS cached batch, atomic conflict rejection");
Console.WriteLine("PASS 64 concurrent submissions and mid-transfer cancellation");
for(int i=0;i<24;i++){
    var v=variants[i%2];
    await Install(v);
    Check(m.Current()!.Mods.Single(x=>x.Id==v.Id).Version==v.Version,"wrong version");
}
Check(!Directory.EnumerateFiles(Path.Combine(home,"market-downloads")).Any(),"leaked download");
var prior=Profiles.History(m.L).Where(b=>b.Name=="Market").OrderByDescending(b=>b.CreatedUtc).First();
m.Rollback(prior.Id);
Check(m.Current()!.Mods.Single(x=>x.Id==variants[0].Id).Version==variants[0].Version,"rollback version");
Console.WriteLine("PASS rollback");
Console.WriteLine("PASS 24 version swaps; no leftover downloads; elapsed "+watch.Elapsed);
sealed class Signal:IProgress<MarketProgress>{ readonly Action<MarketProgress> notify; public Signal(Action<MarketProgress> f){notify=f;} public void Report(MarketProgress p)=>notify(p); }
