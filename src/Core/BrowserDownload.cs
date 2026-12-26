using System.IO.Compression;
using System.Text.RegularExpressions;

namespace Dmm;

// A single user-initiated download. Never scan or install unrelated files.
public sealed class BrowserDownload
{
    private readonly NexusAsset asset;
    private readonly string folder;
    private readonly Regex match;
    private readonly HashSet<string> old;
    private const long Limit=1024L*1024*1024;

    public BrowserDownload(string directory,NexusAsset file)
    {
        folder=Path.GetFullPath(directory);
        asset=file;
        string ext=Path.GetExtension(file.Name).ToLowerInvariant();
        if(file.ModId<=0 || file.FileId<=0 || file.Bytes<0 || file.Bytes>Limit ||
           ext is not (".zip" or ".rar" or ".7z") || string.IsNullOrWhiteSpace(Path.GetFileNameWithoutExtension(file.Name)) ||
           file.Name.IndexOfAny(Path.GetInvalidFileNameChars())>=0)
            throw new InvalidDataException("Unsupported file");
        match=new Regex("^"+Regex.Escape(Path.GetFileNameWithoutExtension(file.Name))+@"(?: ?\([1-9][0-9]*\))?"+Regex.Escape(ext)+"$",
            RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
        old=Candidates().ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    public string Page=>$"https://www.nexusmods.com/darkwood/mods/{asset.ModId}?tab=files&file_id={asset.FileId}";
    private IEnumerable<string> Candidates()=>Directory.EnumerateFiles(folder,"*"+Path.GetExtension(asset.Name))
        .Where(f=>match.IsMatch(Path.GetFileName(f)));

    public async Task<string> WaitAsync(string home,CancellationToken ct)
    {
        using var stop=CancellationTokenSource.CreateLinkedTokenSource(ct);
        stop.CancelAfter(TimeSpan.FromMinutes(20));
        var token=stop.Token;
        var stable=new Dictionary<string,(long Size,long Modified)>();
        while(true)
        {
            await Task.Delay(850,token).ConfigureAwait(false);
            foreach(var path in Candidates())
            {
                if(old.Contains(path))continue;
                FileStream input;
                try{
                    var f=new FileInfo(path);
                    if(!f.Exists || (f.Attributes&FileAttributes.ReparsePoint)!=0 || f.Length==0 ||
                        f.Length>Limit || asset.Bytes>0 && f.Length!=asset.Bytes)continue;
                    var stamp=(f.Length,f.LastWriteTimeUtc.Ticks);
                    if(!stable.TryGetValue(path,out var last)||last!=stamp){stable[path]=stamp;continue;}
                    input=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.None,81920,true);
                }catch(IOException){continue;}
                using(input){
                    if(input.Length!=stable[path].Size)continue;
                    var dir=Path.Combine(home,"NexusDownloads");
                    Fs.Guard(dir);
                    Directory.CreateDirectory(dir);
                    var target=Path.Combine(dir,$"darkwood-{asset.ModId}-{asset.FileId}-{Guid.NewGuid():N}"+Path.GetExtension(path).ToLowerInvariant());
                    var tmp=target+".part";
                    try{
                        using(var output=new FileStream(tmp,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None,81920,true)){
                            await Market.Transfer(input,output,Limit,null,token).ConfigureAwait(false);
                            output.Position=0;
                            if(target.EndsWith(".zip")){
                                using var zip=new ZipArchive(output,ZipArchiveMode.Read,true);
                                if(zip.Entries.Count==0)throw new InvalidDataException("Empty archive");
                            }
                        }
                        token.ThrowIfCancellationRequested();
                        File.Move(tmp,target);
                        return target;
                    }finally{if(File.Exists(tmp))File.Delete(tmp);}
                }
            }
        }
    }
}
