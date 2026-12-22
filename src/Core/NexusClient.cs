using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Dmm;

public sealed record NexusEntry(int ModId,string Name,string Author,string Version,long Downloads,DateTime UpdatedAt,string Summary)
{
    public string Page => $"https://www.nexusmods.com/darkwood/mods/{ModId}";
}
public sealed record NexusAsset(int ModId,int FileId,string Name,string Version,string Category,long Bytes)
{
    public override string ToString()=> $"{Category}  ·  {Version}  ·  {Name}  ({Bytes/1024:N0} KB)";
}
public sealed class NexusClient : IDisposable
{
    private readonly HttpClient http;
    private string? key;
    private long account;
    public bool Connected => key!=null;
    public bool Premium {get;private set;}
    public string Username {get;private set;}="";
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);
    public NexusClient():this(new HttpClientHandler{AllowAutoRedirect=false, UseCookies=false, AutomaticDecompression=DecompressionMethods.All}){}
    internal NexusClient(HttpMessageHandler handler)
    {
        http=new HttpClient(handler){Timeout=TimeSpan.FromSeconds(35)};
    }
    public void Disconnect(){key=null;Premium=false;Username="";account=0;}
    public void Dispose(){Disconnect();http.Dispose();}

    private static HttpRequestMessage Api(string path,string? secret=null)
    {
        var req=new HttpRequestMessage(HttpMethod.Get,"https://api.nexusmods.com/"+path);
        req.Headers.UserAgent.ParseAdd("Darkwood-Mod-Manager/0.2.0");
        req.Headers.Add("Application-Name","Darkwood Mod Manager");
        req.Headers.Add("Application-Version","0.2.0");
        req.Headers.Add("Protocol-Version","1.0.0");
        if(secret!=null) req.Headers.Add("apikey",secret);
        return req;
    }

    private async Task<HttpResponseMessage> Send(HttpRequestMessage req,CancellationToken ct)
    {
        HttpResponseMessage resp;
        try{resp=await http.SendAsync(req,HttpCompletionOption.ResponseHeadersRead,ct).ConfigureAwait(false);}
        catch(HttpRequestException){throw new IOException("连接失败 / Connection failed.");}
        if(resp.StatusCode==HttpStatusCode.OK)return resp;
        var code=(int)resp.StatusCode;
        resp.Dispose();
        throw new IOException(code switch{
            401=>"授权无效，请重新连接 / Invalid API key. Reconnect.",
            403=>"没有下载权限或链接过期 / Access denied or link expired.",
            429=>"已达请求上限，请稍后重试 / Rate limit reached. Try later.",
            _=>"HTTP "+code
        });
    }
    private async Task<JsonElement> Json(HttpRequestMessage req,CancellationToken ct)
    {
        using(req)
        using(var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(35));
            using var resp=await Send(req,timeout.Token).ConfigureAwait(false);
            await using var stream=await resp.Content.ReadAsStreamAsync(timeout.Token);
            using var mem=new MemoryStream();
            await Market.Transfer(stream,mem,4*1024*1024,null,timeout.Token);
            using var doc=JsonDocument.Parse(mem.ToArray());
            return doc.RootElement.Clone();
        }
    }
    public async Task ConnectAsync(string secret,CancellationToken ct)
    {
        secret=secret.Trim();
        if(secret.Length is < 10 or > 4096 || secret.Any(c=>c<33||c>126))throw new InvalidDataException("Invalid API key format.");
        var user=await Json(Api("v1/users/validate.json",secret),ct);
        long userId=user.GetProperty("user_id").GetInt64();
        string display=user.GetProperty("name").GetString()??"";
        bool paid=user.GetProperty("is_premium").GetBoolean();
        if(userId<=0)throw new InvalidDataException("Invalid account.");
        ct.ThrowIfCancellationRequested();
        account=userId;Premium=paid;Username=display;key=secret;
    }
    public async Task<NexusEntry[]> DiscoverAsync(CancellationToken ct)
    {
        var entries=new Dictionary<int,NexusEntry>();
        for(int offset=0;offset<5000;)
        {
            var query="query { mods(filter:{gameDomainName:[{op:EQUALS,value:\"darkwood\"}]}, count:50, offset:"+offset+
                ") { totalCount nodes { modId name author version downloads updatedAt summary } } }";
            var req=Api("v2/graphql");
            req.Method=HttpMethod.Post;
            req.Content=JsonContent.Create(new{query});
            var root=await Json(req,ct);
            if(root.TryGetProperty("errors",out _))throw new InvalidDataException("Nexus catalog query failed.");
            var page=root.GetProperty("data").GetProperty("mods");
            var rows=page.GetProperty("nodes").Deserialize<NexusEntry[]>(Options)!;
            int previous=entries.Count;
            foreach(var x in rows)
            {
                if(x.ModId<=0 || string.IsNullOrWhiteSpace(x.Name))continue;
                string summary=Regex.Replace(x.Summary??"",@"\s+"," ").Trim();
                entries[x.ModId]=x with {Summary=summary[..Math.Min(summary.Length,650)],Author=x.Author??"",Version=x.Version??""};
            }
            offset+=rows.Length;
            if(offset>=page.GetProperty("totalCount").GetInt32())break;
            if(previous==entries.Count)throw new InvalidDataException("Incomplete catalog.");
            await Task.Delay(1000,ct);
        }
        if(entries.Count==0)throw new InvalidDataException("Empty catalog.");
        return entries.Values.ToArray();
    }

    public async Task<NexusAsset[]> FilesAsync(int mod,CancellationToken ct)
    {
        if(mod<1 || key==null)throw new InvalidOperationException("Connect to Nexus Mods.");
        var data=await Json(Api($"v1/games/darkwood/mods/{mod}/files.json",key),ct);
        return data.GetProperty("files").EnumerateArray()
            .Where(f=>f.GetProperty("category_id").GetInt32() is 1 or 2 or 3 or 4 or 5)
            .Select(f=>new NexusAsset(mod,f.GetProperty("file_id").GetInt32(),f.GetProperty("file_name").GetString()!,
                f.GetProperty("version").GetString()??"",f.GetProperty("category_name").GetString()??"",
                f.TryGetProperty("size_in_bytes",out var b)&&b.TryGetInt64(out var bytes)?bytes:0))
            .Where(f=>f.FileId>0&&!string.IsNullOrWhiteSpace(f.Name)).ToArray();
    }

    private string Ticket(NexusAsset file,string link)
    {
        if(Premium && string.IsNullOrWhiteSpace(link))return "";
        if(link.Length>4096 || !Uri.TryCreate(link.Trim(),UriKind.Absolute,out var u) ||
            u.Scheme!="nxm" || u.Host!="darkwood" || u.UserInfo!="" || u.Fragment!="" || !u.IsDefaultPort ||
            u.AbsolutePath!=$"/mods/{file.ModId}/files/{file.FileId}")
            throw new InvalidDataException("请选择对应文件的 NXM 链接 / NXM link does not match this file.");
        var q=System.Web.HttpUtility.ParseQueryString(u.Query);
        string? k=q["key"];
        if(string.IsNullOrEmpty(k)||k.Contains(',') || !long.TryParse(q["expires"],out long expiry) ||
           expiry<=DateTimeOffset.UtcNow.ToUnixTimeSeconds() || !long.TryParse(q["user_id"],out long id) || id!=account)
            throw new InvalidDataException("链接已失效或不属于当前账号 / Invalid, expired or wrong-account link.");
        return "?key="+Uri.EscapeDataString(k)+"&expires="+expiry;
    }

    private static bool Allowed(Uri u)=>u.Scheme=="https" && u.IsDefaultPort && u.UserInfo=="" &&
        (u.IdnHost.EndsWith(".nexus-cdn.com",StringComparison.OrdinalIgnoreCase) ||
         u.IdnHost.EndsWith(".nexusmods.com",StringComparison.OrdinalIgnoreCase));
    public async Task<string> DownloadAsync(NexusAsset file,string nxm,string home,
        IProgress<MarketProgress>? progress,CancellationToken ct)
    {
        const long max=1024L*1024*1024;
        if(key==null || file.ModId<=0 || file.FileId<=0)throw new InvalidOperationException("Connect to Nexus Mods.");
        var ext=Path.GetExtension(file.Name).ToLowerInvariant();
        if(ext is not (".zip" or ".7z" or ".rar") || file.Bytes>max)
            throw new InvalidDataException("仅支持不超过 1 GB 的 ZIP、7z、RAR / Use the website for other formats.");
        var path=$"v1/games/darkwood/mods/{file.ModId}/files/{file.FileId}/download_link.json"+Ticket(file,nxm);
        var data=await Json(Api(path,key),ct);
        var url=data.EnumerateArray().Select(x=>x.GetProperty("URI").GetString())
            .Select(s=>Uri.TryCreate(s,UriKind.Absolute,out var u)?u:null).FirstOrDefault(u=>u!=null&&Allowed(u));
        if(url==null)throw new InvalidDataException("No supported Nexus CDN.");
        string folder=Path.Combine(home,"NexusDownloads");
        Fs.Guard(folder);
        Directory.CreateDirectory(folder);
        var slug=Regex.Replace(Path.GetFileNameWithoutExtension(file.Name),@"[^a-zA-Z0-9_-]","_");
        slug=slug[..Math.Min(46,slug.Length)];
        string target=Path.Combine(folder,$"darkwood-{file.ModId}-{file.FileId}-{slug}-{Guid.NewGuid():N}"+ext);
        string temp=target+".part";
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(15));
        try
        {
            // The CDN never receives the Nexus API key or a browser cookie.
            using var request=new HttpRequestMessage(HttpMethod.Get,url);
            using var response=await Send(request,timeout.Token);
            long? size=response.Content.Headers.ContentLength;
            if(size>max || response.Content.Headers.ContentType?.MediaType=="text/html")throw new InvalidDataException("Unexpected download.");
            await using var input=await response.Content.ReadAsStreamAsync(timeout.Token);
            await using(var output=new FileStream(temp,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None,81920,true))
            {
                await Market.Transfer(input,output,max,n=>progress?.Report(new(file.Name,n,size)),timeout.Token);
                if((size.HasValue && size!=output.Length) || (file.Bytes>0 && file.Bytes!=output.Length))
                    throw new InvalidDataException("Incomplete download.");
                output.Position=0;
                var head=new byte[6];
                output.ReadExactly(head);
                var magic=Convert.ToHexString(head);
                if(!magic.StartsWith(ext switch {".7z"=>"377ABCAF271C",".rar"=>"526172211A07",_=>"504B0304"},StringComparison.Ordinal))
                    throw new InvalidDataException("Archive header mismatch.");
                if(ext==".zip"){
                    output.Position=0;
                    using var archive=new System.IO.Compression.ZipArchive(output,System.IO.Compression.ZipArchiveMode.Read,true);
                    if(archive.Entries.Count==0)throw new InvalidDataException("Empty ZIP.");
                }
            }
            timeout.Token.ThrowIfCancellationRequested();
            File.Move(temp,target);
            return target;
        }
        finally{if(File.Exists(temp))File.Delete(temp);}
    }
}
