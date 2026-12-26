using System.Net;
using System.Text.Json;
using System.Security.Cryptography;

namespace Dmm;

public sealed record Listing(string Name, string Id, string Version, string Url, string Sha256)
{
    public bool Direct => Url.StartsWith("https://github.com/", StringComparison.Ordinal);
    public string Repository => Direct ? string.Join("/", Url.Split('/').Skip(3).Take(2)) : "";
    public string Page => Direct ? "https://github.com/" + Repository + "/releases" : Url;
    public string Author => Id switch {Community.Night=>"Savalige",Community.Vault=>"ShimmyShimmyAye77",Community.Survival=>"Tbonex28B",_=>Direct ? Repository.Split('/')[0] : "Nexus Mods"};
    public string Key => Id + "@" + Version;
}

public sealed record MarketProgress(string Name, long Bytes, long? Total);
public sealed record MarketRelease(string Tag, long Downloads, DateTime Published, string Notes);

public static class Market
{
    private const long Limit = 128L * 1024 * 1024;
    private static readonly HttpClient Client = new(new HttpClientHandler {
        AllowAutoRedirect = false, UseCookies = false, MaxConnectionsPerServer = 4
    }) { Timeout = TimeSpan.FromSeconds(60) };
    public static IReadOnlyList<Listing> Items { get; } = Load();

    private static IReadOnlyList<Listing> Load()
    {
        using var s = typeof(Market).Assembly.GetManifestResourceStream("Dmm.market.json")!;
        var items = JsonSerializer.Deserialize<Listing[]>(s)!;
        if (items.DistinctBy(x => x.Key).Count() != items.Length ||
            items.Any(x => x.Sha256.Length != 64 || !x.Sha256.All(Uri.IsHexDigit) ||
            string.IsNullOrWhiteSpace(x.Id) || string.IsNullOrWhiteSpace(x.Version) ||
            !(x.Direct && x.Url.Contains("/releases/download/") && (x.Url.EndsWith(".zip") || Community.Packed(x) && x.Url.StartsWith(Community.Root,StringComparison.Ordinal)) ||
              x.Url.StartsWith("https://www.nexusmods.com/darkwood/mods/", StringComparison.Ordinal))))
            throw new InvalidDataException("Invalid embedded market catalog.");
        return Array.AsReadOnly(items);
    }

    public static Listing Resolve(string key) => Items.FirstOrDefault(x => x.Key == key)
        ?? throw new InvalidDataException("目录中没有该版本 / Unknown package: " + key);

    public static Listing[] ReadPlan(string json)
    {
        if (json.Length > 65536) throw new InvalidDataException("Playset too large.");
        var keys = JsonSerializer.Deserialize<string[]>(json) ?? throw new InvalidDataException();
        var entries = keys.Select(Resolve).ToArray();
        if (entries.Length == 0 || entries.DistinctBy(x => x.Id).Count() != entries.Length ||
            entries.Any(x => !x.Direct))
            throw new InvalidDataException("无效清单或需要手动下载 / Invalid plan or manual download required.");
        return entries;
    }

    private static async Task<HttpResponseMessage> Request(Uri url, CancellationToken token)
    {
        for (int i = 0; i < 5; i++)
        {
            if (url.Scheme != "https" || !url.IsDefaultPort || url.UserInfo.Length != 0 ||
                url.Host is not ("github.com" or "api.github.com" or "release-assets.githubusercontent.com" or "objects.githubusercontent.com"))
                throw new InvalidDataException("不受信任的下载地址 / Untrusted download host.");
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd("Darkwood-Mod-Manager/0.2.0");
            var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.OK) return response;
            using (response)
            {
                if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308) || response.Headers.Location == null)
                    throw new HttpRequestException("GitHub HTTP " + (int)response.StatusCode, null, response.StatusCode);
                url = new Uri(url, response.Headers.Location);
            }
        }
        throw new HttpRequestException("Too many redirects.");
    }

    public static async Task<string[]> FindProjectsAsync(CancellationToken token)
    {
        const string endpoint="https://api.github.com/search/repositories?q=darkwood+in:name+language:C%23+fork:false&per_page=100";
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        using var response=await Request(new Uri(endpoint),timeout.Token).ConfigureAwait(false);
        await using var input=await response.Content.ReadAsStreamAsync(timeout.Token);
        using var buffer=new MemoryStream();
        await Transfer(input,buffer,4*1024*1024,null,timeout.Token);
        using var result=JsonDocument.Parse(buffer.ToArray());
        var projects=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var row in result.RootElement.GetProperty("items").EnumerateArray())
        {
            string name=row.GetProperty("full_name").GetString()??"";
            string about=row.GetProperty("description").GetString()??"";
            if(!System.Text.RegularExpressions.Regex.IsMatch(name,@"^[a-zA-Z0-9-]+/[a-zA-Z0-9][a-zA-Z0-9._-]*$") ||
               Items.Any(x=>x.Repository.Equals(name,StringComparison.OrdinalIgnoreCase)) ||
               row.GetProperty("disabled").GetBoolean())continue;
            var keywords=(name+" "+about).ToLowerInvariant();
            if(!new[]{"bepinex","mod for darkwood","modding","co-op","multiplayer","save file editor","inventory resizer"}.Any(keywords.Contains)
                || new[]{"trainer","hack","cheats","crack"}.Any(keywords.Contains))continue;
            projects.Add(name);
        }
        return projects.OrderBy(x=>x).ToArray();
    }


    // Remote metadata is for display only. It never grants permission to install a new binary.
    public static async Task<MarketRelease> LatestAsync(Listing item, CancellationToken token)
    {
        if (!Items.Contains(item) || !item.Direct) throw new ArgumentException();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        using var response = await Request(new Uri($"https://api.github.com/repos/{item.Repository}/releases?per_page=1"), timeout.Token).ConfigureAwait(false);
        using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
        using var buf = new MemoryStream();
        await Transfer(stream, buf, 1024*1024, null, timeout.Token);
        using var doc = JsonDocument.Parse(buf.ToArray());
        var r = doc.RootElement[0];
        var notes = r.GetProperty("body").GetString() ?? "";
        return new(r.GetProperty("tag_name").GetString()!,
            r.GetProperty("assets").EnumerateArray().Sum(a => a.GetProperty("download_count").GetInt64()),
            r.GetProperty("published_at").GetDateTime(), notes[..Math.Min(1800, notes.Length)]);
    }

    internal static async Task Transfer(Stream source, Stream output, long limit, Action<long>? tick, CancellationToken token)
    {
        byte[] buffer = new byte[81920];
        long total = 0;
        int n;
        while ((n = await source.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false)) > 0)
        {
            total += n;
            if (total > limit) throw new InvalidDataException("文件过大 / File too large.");
            await output.WriteAsync(buffer.AsMemory(0,n), token).ConfigureAwait(false);
            tick?.Invoke(total);
        }
        if (total == 0) throw new InvalidDataException("空文件 / Empty download.");
    }

    internal static async Task Fetch(Listing item, string dest, string? local, IProgress<MarketProgress>? progress, CancellationToken token)
    {
        if ((!Items.Contains(item) && !Community.Manual(item)) || local == null && !item.Direct) throw new InvalidDataException("Unknown source.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        using var resp = local == null ? await Request(new Uri(item.Url), timeout.Token).ConfigureAwait(false) : null;
        if (local != null) Fs.Guard(local);
        await using Stream input = resp == null ? File.OpenRead(local!) : await resp.Content.ReadAsStreamAsync(timeout.Token);
        long? size = resp == null ? input.Length : resp.Content.Headers.ContentLength;
        if (size > Limit) throw new InvalidDataException("File too large.");
        await using var output = new FileStream(dest, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, true);
        await Transfer(input, output, Limit, n => progress?.Report(new(item.Name,n,size)), timeout.Token);
        output.Position = 0;
        if (size.HasValue && size != output.Length ||
            Convert.ToHexString(await SHA256.HashDataAsync(output, timeout.Token)) != item.Sha256)
            throw new InvalidDataException("文件校验失败，未安装 / SHA-256 mismatch: " + item.Name);
    }
}

public sealed partial class Manager
{
    private readonly SemaphoreSlim marketGate = new(1,1);

    public async Task InstallMarketAsync(string target, Listing[] plan, CancellationToken token,
        IProgress<MarketProgress>? progress = null, string? local = null)
    {
        token.ThrowIfCancellationRequested();
        EnsureGameNotRunning();
        if (!await marketGate.WaitAsync(0,token)) throw new InvalidOperationException("下载中 / Download in progress.");
        try
        {
            var entries = plan.ToArray();
            if (entries.Length == 0 || entries.Any(x => !Market.Items.Contains(x)) ||
                entries.DistinctBy(x => x.Id).Count() != entries.Length || local != null && entries.Length != 1)
                throw new InvalidDataException("Invalid install plan.");
            string staging = Path.Combine(L.Root,"market-downloads");
            Fs.Guard(staging);
            Directory.CreateDirectory(staging);
            var paths = new List<string>();var expected = new List<string>();
            try
            {
                foreach (var item in entries)
                {
                    var dest = Path.Combine(staging,Guid.NewGuid().ToString("N")+".zip");
                    paths.Add(dest);
                    var cached = Path.Combine(L.Store,item.Id,item.Version,"original.zip");
                    string? source = local;
                    if (source == null && item.Direct && File.Exists(cached))
                    {
                        Fs.Guard(cached);
                        if (Fs.Hash(cached).Equals(item.Sha256,StringComparison.OrdinalIgnoreCase))
                            source = cached;
                    }
                    await Market.Fetch(item,dest,source,progress,token).ConfigureAwait(false);
                    await Community.Prepare(item,dest,token).ConfigureAwait(false);
                    expected.Add(Community.Packed(item)?Fs.Hash(dest):item.Sha256);
                }
                token.ThrowIfCancellationRequested();
                Locked(() =>
                {
                    Ready();
                    var active = OpsRequireActiveProfile();
                    if (active.Name != target) throw new InvalidOperationException("整合包已切换 / Active playset changed.");
                    var next = OpsCloneProfile(active, active.Name);
                    for (int i=0;i<entries.Length;i++)
                    {
                        token.ThrowIfCancellationRequested();
                        var item = entries[i];
                        using var hold = File.Open(paths[i],FileMode.Open,FileAccess.Read,FileShare.Read);
                        if (!Convert.ToHexString(SHA256.HashData(hold)).Equals(expected[i],StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Download changed.");
                        var preview = Packages.Inspect(L,paths[i]);
                        try
                        {
                            if (preview.NeedsMapping || preview.Mod.Id != item.Id || preview.Mod.Version != item.Version)
                                throw new InvalidDataException($"包信息与目录不符 / Package mismatch: {item.Key} → {preview.Mod.Id}@{preview.Mod.Version}");
                            var entry = OpsCloneMod(Packages.Commit(L,preview));
                            entry.Enabled = true;
                            MergeExistingDmf(next,entry);
                            int pos = next.Mods.FindIndex(x=>string.Equals(x.Id,entry.Id,StringComparison.OrdinalIgnoreCase));
                            if(pos<0) next.Mods.Add(entry); else next.Mods[pos]=entry;
                        }
                        finally { Packages.DiscardMarketPreview(preview); }
                    }
                    OpsEnsureErrors(Checks.Validate(L,next),"模组冲突 / Playset validation failed");
                    token.ThrowIfCancellationRequested();
                    Activate(next,"market");
                    Log("Market "+target+" "+string.Join(", ",entries.Select(x=>x.Key)));
                });
            }
            finally { foreach (var file in paths) if (File.Exists(file)) File.Delete(file); }
        }
        finally { marketGate.Release(); }
    }
}
