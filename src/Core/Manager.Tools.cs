using System.Text;
using System.Text.RegularExpressions;

namespace Dmm;

internal sealed record ConfigDocument(string Profile,string Path,string Hash,string Text,bool Bom);
internal sealed record PeerItem(string Kind,string Id,string Version,string Hash,string? WithoutName=null);
internal sealed record PeerReport(int Format,PeerItem[] Items);
internal sealed record PeerDifference(PeerItem? Local,PeerItem? Remote)
{
    public bool PlayerNameOnly => Local is {Kind:"config", WithoutName.Length:64} &&
        Local.Id==Manager.DmfAdapterId+".cfg" && Local.Version==Remote?.Version &&
        Local.WithoutName.All(Uri.IsHexDigit) && Local.WithoutName==Remote?.WithoutName;
}
internal sealed record BindingConflict(string Key,string[] Sources);

public sealed partial class Manager
{
    private const int MaxConfig = 1024 * 1024;
    private static readonly UTF8Encoding StrictText = new(false,true);

    private string LiveFolder(string kind)
    {
        var live=Path.Combine(S.Game,"BepInEx",kind);
        var folder=live;
        if(S.Mode=="link")
        {
            folder=Path.Combine(L.ProfileDir(S.Active),kind);
            if(!Links.Matches(live,folder)) throw new IOException("目录链接不匹配 / Unexpected junction");
        }
        else if(S.Mode!="copy") throw new IOException("未知部署方式 / Unknown deployment mode");
        Fs.Guard(folder);
        return folder;
    }

    internal string[] ConfigFiles()
    {
        OpsRequireActiveProfile();
        var root=LiveFolder("config");
        return Fs.Files(root).Where(x=>x.EndsWith(".cfg",StringComparison.OrdinalIgnoreCase))
            .Select(x=>Path.GetRelativePath(root,x)).OrderBy(x=>x,StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal ConfigDocument OpenConfig(string name)
    {
        if(!ConfigFiles().Contains(name,StringComparer.Ordinal)) throw new IOException("无效配置 / Invalid config");
        var path=Path.Combine(LiveFolder("config"),name);
        Fs.Guard(path);
        using var stream=File.OpenRead(path);
        if(stream.Length>MaxConfig) throw new IOException("配置超过 1 MiB / Config exceeds 1 MiB");
        var bytes=new byte[stream.Length];
        stream.ReadExactly(bytes);
        bool bom=bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble);
        string text=StrictText.GetString(bytes,bom?3:0,bytes.Length-(bom?3:0));
        if(text.Contains('\0')) throw new InvalidDataException("需要 UTF-8 / UTF-8 required");
        return new(S.Active,path,Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)),text,bom);
    }

    internal string SaveConfig(ConfigDocument original,string text) => Locked<string>(() =>
    {
        Ready();
        OpsRequireActiveProfile();
        string root=LiveFolder("config");
        string path=original.Path;
        if(S.Active!=original.Profile || !ConfigFiles().Any(n=>Path.Combine(root,n)==path))
            throw new IOException("整合包已切换 / Playset changed");
        return WriteConfigFile(L,original,text);
    });

    internal static string WriteConfigFile(Layout layout,ConfigDocument original,string text)
    {
        string path=original.Path;
        if(string.IsNullOrWhiteSpace(text)||text.Contains('\0')||StrictText.GetByteCount(text)+(original.Bom?3:0)>MaxConfig)
            throw new InvalidDataException("配置无效或过大 / Invalid or oversized config");
        foreach(var raw in text.Split('\n'))
        {
            var line=raw.Trim();
            if(line.Length==0||line.StartsWith('#')||line.StartsWith(';')) continue;
            if(line.StartsWith('[') ? !line.EndsWith(']')||line.Length<3 : line.IndexOf('=')<1)
                throw new InvalidDataException("请检查节名或键值对 / Check section or key syntax");
        }
        var backup=Path.Combine(layout.Backups,"config-edits",layout.NewId(),Path.GetFileName(path));
        Fs.Guard(backup);
        Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
        string temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        Fs.Guard(path);
        try
        {
            using(var input=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete))
            {
                if(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(input))!=original.Hash)
                    throw new IOException("配置已被外部修改，请重新打开 / Config changed on disk");
                input.Position=0;
                using(var copy=new FileStream(backup,FileMode.CreateNew)) input.CopyTo(copy);
                using(var output=new FileStream(temp,FileMode.CreateNew))
                using(var writer=new StreamWriter(output,new UTF8Encoding(original.Bom,true))) writer.Write(text);
                Fs.Guard(path);
                if(!Fs.Hash(path).Equals(original.Hash,StringComparison.OrdinalIgnoreCase)) throw new IOException("Config changed");
                File.Replace(temp,path,null);
            }
            return backup;
        }
        finally { if(File.Exists(temp)) File.Delete(temp); }
    }

    // A secondary digest is advisory only. Keep the raw digest for every comparison.
    private static string? WithoutPlayerName(string path,string hash)
    {
        using var stream=File.OpenRead(path);
        if(stream.Length>MaxConfig)return null;
        var bytes=new byte[stream.Length];
        stream.ReadExactly(bytes);
        if(!Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).Equals(hash,StringComparison.OrdinalIgnoreCase))
            throw new IOException("配置已变化，请重试 / Config changed. Retry.");
        string text;
        try { text=StrictText.GetString(bytes); } catch(DecoderFallbackException){return null;}
        var lines=text.Split('\n');
        bool gameplay=false,found=false;
        for(int i=0;i<lines.Length;i++)
        {
            string line=lines[i].TrimStart('\uFEFF').Trim();
            if(line.StartsWith('['))gameplay=line=="[Gameplay]";
            int at=lines[i].IndexOf('=');
            if(!gameplay||at<0||lines[i][..at].Trim()!="PlayerName")continue;
            if(found)return null;
            found=true;
            lines[i]=lines[i][..(at+1)]+(lines[i].EndsWith('\r')?"\r":"");
        }
        return found?Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            StrictText.GetBytes(string.Join("\n",lines)))):null;
    }

    internal PeerReport PeerSnapshot()
    {
        var profile=OpsRequireActiveProfile();
        var items=profile.Mods.Where(m=>m.Enabled).Select(m=>new PeerItem("mod",m.Id,m.Version,m.Sha256)).ToList();
        foreach(string folder in new[]{"plugins","config"})
        {
            string root=LiveFolder(folder);
            foreach(var path in Fs.Files(root))
            {
                if(folder=="config"&&!path.EndsWith(".cfg",StringComparison.OrdinalIgnoreCase)) continue;
                string id=Path.GetRelativePath(root,path).Replace('\\','/');
                var hash=Fs.Hash(path);
                var hint=folder=="config"&&id==DmfAdapterId+".cfg"?WithoutPlayerName(path,hash):null;
                items.Add(new PeerItem(folder,id,"",hash,hint));
            }
        }
        return new(1,items.ToArray());
    }

    internal static PeerDifference[] ComparePeers(PeerReport local,PeerReport remote)
    {
        static Dictionary<string,PeerItem> Index(PeerReport report)
        {
            if(report is not {Format:1, Items.Length: <= 10000}) throw new InvalidDataException("Invalid DMM report");
            var map=new Dictionary<string,PeerItem>(StringComparer.OrdinalIgnoreCase);
            foreach(var i in report.Items)
                if(i==null||i.Kind is not ("mod" or "plugins" or "config")||string.IsNullOrWhiteSpace(i.Id)||
                   i.Id.Length>512||i.Id.Any(char.IsControl)||i.Version==null||i.Version.Length>128||i.Version.Any(char.IsControl)||
                   i.Hash is not {Length:64}||!i.Hash.All(Uri.IsHexDigit)||!map.TryAdd(i.Kind+"/"+i.Id,i))
                    throw new InvalidDataException("无效或重复的清单项 / Invalid or duplicate report item");
            return map;
        }
        var a=Index(local);var b=Index(remote);
        return a.Keys.Union(b.Keys,StringComparer.OrdinalIgnoreCase).OrderBy(k=>k,StringComparer.OrdinalIgnoreCase)
            .Select(k=>new PeerDifference(a.GetValueOrDefault(k),b.GetValueOrDefault(k)))
            .Where(d=>d.Local==null||d.Remote==null||d.Local.Version!=d.Remote.Version||
                !string.Equals(d.Local.Hash,d.Remote.Hash,StringComparison.OrdinalIgnoreCase)).ToArray();
    }

    internal static BindingConflict[] KeyConflicts(IEnumerable<string> enabled,IEnumerable<(string Name,string Text)> configs)
    {
        var ids=enabled.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var bindings=new Dictionary<string,List<string>>(StringComparer.OrdinalIgnoreCase);
        void Add(string key,string label)
        {
            if(!bindings.TryGetValue(key,out var list))bindings[key]=list=new();
            list.Add(label);
        }
        if(ids.Contains(DmfAdapterId))Add("F6","DMF");
        bool sort=false;
        foreach(var (name,text) in configs)
        {
            string id=Path.GetFileNameWithoutExtension(name);
            if(!ids.Contains(id))continue;
            string section="";
            foreach(var raw in text.Split('\n'))
            {
                string line=raw.Trim();
                if(line.StartsWith('[')){section=line;continue;}
                int at=line.IndexOf('=');
                if(at<1||line.StartsWith('#')||line.StartsWith(';'))continue;
                string field=line[..at].Trim(),value=line[(at+1)..].Trim();
                if(id.Equals("dw.forestorder.backpack",StringComparison.OrdinalIgnoreCase)&&field.Equals("SortKey",StringComparison.OrdinalIgnoreCase))sort=true;
                if(!Regex.IsMatch(field,@"(?i)(key|shortcut|bind|toggle|按键|快捷键)")||value.Length>80)continue;
                var keys=value.ToUpperInvariant().Split('+',StringSplitOptions.TrimEntries)
                    .Select(k=>k=="CTRL"?"CONTROL":k).ToArray();
                if(keys.All(k=>Regex.IsMatch(k,@"^(F([1-9]|1[0-5])|[A-Z]|ALPHA[0-9]|MOUSE[0-6]|(LEFT|RIGHT)?(ALT|SHIFT|CONTROL)|CTRL|SPACE|TAB|RETURN|INSERT|DELETE|HOME|END|ESCAPE|BACKQUOTE|KEYPAD[0-9])$")))
                    Add(string.Join("+",keys.OrderBy(k=>k,StringComparer.Ordinal)),name+" "+section+" "+field);
            }
        }
        if(!sort&&ids.Contains("dw.forestorder.backpack"))Add("F6","Forest Order · SortKey");
        return bindings.Where(p=>p.Value.Count>1).Select(p=>new BindingConflict(p.Key,p.Value.ToArray())).ToArray();
    }
}
