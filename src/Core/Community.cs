using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using System.Security.Cryptography;

namespace Dmm;

public static class Community
{
    public const string Root="https://github.com/colorfulbird3/Darkwood-Mod-Repository/releases/download/catalog-1/";
    public const string Vault="ShimmyShimmyAye77.IWouldNotBeCaughtDeadVaulting";
    public const string Survival="dmm.bundle.survivalplus";
    public const string Night="com.savalige.plugin.night_explorer";
    public static Listing? For(int id) => id switch
    {
        1 or 6 or 9 => Installers.Single(x=>x.Id=="manual."+id),
        _ => Market.Items.FirstOrDefault(x=>x.Id==(id switch {
            10=>Night, 24=>Survival, 27=>"DarkwoodRandomizer", 28=>Vault,
            22=>"amione.DarkwoodCustomizer", 53=>Manager.DmfAdapterId, _=>"" }))
    };
    internal static readonly Listing[] Installers={
        new("Darkwood Guns","manual.1","1.6","https://github.com/colorfulbird3/Darkwood-Mod-Repository/releases/download/catalog-1/Darkwood-Guns-1-1-6-1632460645.exe","919E8464E79317746378882F8E33389D184091C0D7A77986B9FA937EAAF1A008"),
        new("Item stacks 999","manual.6","1.0","https://github.com/colorfulbird3/Darkwood-Mod-Repository/releases/download/catalog-1/Stack-999-6-1-0-1602427479.exe","D6AA2931A6530C274A26F8668DE0151D6C39186D50E37B69405CB55C416BDF4B"),
        new("The Mighty Spoon","manual.9","1.0","https://github.com/colorfulbird3/Darkwood-Mod-Repository/releases/download/catalog-1/Darkwood-Spoon-9-1-0-1637859818.exe","291A88AFDEE3670FBBA4C19027C936F66F3D00E1A5C6F318516B9AD188F6429B"),
    };
    public static bool Manual(Listing item)=>Installers.Contains(item);
    public static bool Packed(Listing item)=>item.Id is Vault or Survival;

    // Only the pinned, unmodified archive is passed to Windows tar. No paths from it are extracted.
    internal static async Task Prepare(Listing item,string file,CancellationToken ct)
    {
        if(!Packed(item))return;
        var members=item.Id==Vault?new[]{"Mod here/IWouldNotBeCaughtDeadVaulting.dll"}:
            new[]{"BepInEx/plugins/Flamethrowermod.dll","BepInEx/plugins/DarkwoodOvenPlus.dll","BepInEx/plugins/DarkwoodTimeControl.dll"};
        string output=file+".prepared";
        try
        {
            using(var input=File.Open(file,FileMode.Open,FileAccess.Read,FileShare.Read))
            {
                if(Convert.ToHexString(await SHA256.HashDataAsync(input,ct))!=item.Sha256)throw new InvalidDataException("Archive changed");
                using var zip=new ZipArchive(File.Open(output,FileMode.CreateNew,FileAccess.Write,FileShare.None),ZipArchiveMode.Create);
                if(item.Id==Survival){
                    using var meta=zip.CreateEntry("mod.json").Open();
                    JsonSerializer.Serialize(meta,new {item.Id,item.Name,item.Version,item.Author});
                }
                foreach(var member in members)
                {
                    var start=new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,"tar.exe")){
                        UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,
                        ArgumentList={"-xOf",file,member}};
                    using var child=Process.Start(start)??throw new IOException("Windows tar unavailable");
                    try{
                        using var dest=zip.CreateEntry("BepInEx/plugins/"+Path.GetFileName(member)).Open();
                        await Market.Transfer(child.StandardOutput.BaseStream,dest,1048576,null,ct);
                        await child.WaitForExitAsync(ct);
                        if(child.ExitCode!=0)throw new InvalidDataException("Cannot read "+member);
                    }finally{if(!child.HasExited)child.Kill();}
                }
            }
            File.Move(output,file,true);
        }
        finally{if(File.Exists(output))File.Delete(output);}
    }
}

public sealed partial class Manager
{
    public async Task<string> DownloadCommunityAsync(Listing item,CancellationToken token,IProgress<MarketProgress>? progress=null)
    {
        token.ThrowIfCancellationRequested();
        if(!Community.Manual(item)) EnsureGameNotRunning();
        if(!await marketGate.WaitAsync(0,token))throw new InvalidOperationException("下载中 / Download in progress");
        try{
            var folder=Path.Combine(L.Root,"NexusDownloads");
            Fs.Guard(folder);
            Directory.CreateDirectory(folder);
            var file=Path.Combine(folder,Guid.NewGuid().ToString("N")+".zip");
            try{
                await Market.Fetch(item,file,null,progress,token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if(Community.Manual(item)){
                    var target=Path.Combine(folder,Path.GetFileName(item.Url));
                    Fs.Guard(target);
                    if(!File.Exists(target))File.Move(file,target);
                    else if(!Fs.Hash(target).Equals(item.Sha256,StringComparison.OrdinalIgnoreCase))throw new IOException("同名文件不同 / File conflict");
                    return target;
                }
                await Community.Prepare(item,file,token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                return Locked<string>(()=>{
                    var draft=Packages.Inspect(L,file);
                    try{
                        if(draft.NeedsMapping||draft.Mod.Id!=item.Id||draft.Mod.Version!=item.Version)
                            throw new InvalidDataException("模组信息不符 / Package mismatch");
                        RestoreLibraryPackage(draft.Mod);
                        return Packages.Commit(L,draft).Name;
                    }finally{Packages.DiscardMarketPreview(draft);}
                });
            }finally{if(File.Exists(file))File.Delete(file);}
        }finally{marketGate.Release();}
    }
}
