namespace Dmm;
public sealed class Settings {
 public string Game {get;set;} = "";
 public string Saves {get;set;} = "";
 public string Active {get;set;} = "";
 public string Previous {get;set;} = "";
 public bool ForceCopy {get;set;}
 public bool Multiplayer {get;set;}
 public string PeerLock {get;set;} = "";
 public bool Managed {get;set;}
 public string Mode {get;set;} = "";
 public string Session {get;set;} = "";
 public string LastError {get;set;} = "";
}
public sealed class Mod {
 public string Id {get;set;}="";
 public string Name {get;set;}="";
 public string Version {get;set;}="";
 public string Author {get;set;}="";
 public string Description {get;set;}="";
 public string[] Tags {get;set;}=Array.Empty<string>();
 public string[] Conflicts {get;set;}=Array.Empty<string>();
 public Dictionary<string,string> Dependencies {get;set;}=new();
 public string Sha256 {get;set;}="";
 public bool Enabled {get;set;}=true;
}
public sealed class Profile {
 public string Name {get;set;}="";
 public List<Mod> Mods {get;set;}=new();
}
public sealed record PluginInfo(string Guid,string Name,string Version);
public sealed record Finding(string Level,string Code,string Message) { internal string? DetectedDmfVersion { get; init; } }
public sealed record Snapshot(string Id,string Reason,DateTime CreatedUtc,int Count,long Bytes);
public sealed record Preview(string Source, string Folder, Mod Mod, string[] Files, bool NeedsMapping, string Hint);
public sealed record ProfileBackup(string Id,string Name,DateTime CreatedUtc);
public sealed class Layout {
 public string Root {get;}
 public Layout(string root) {Root=Path.GetFullPath(root);}
 public string Store=>Path.Combine(Root,"store");
 public string Profiles=>Path.Combine(Root,"profiles");
 public string Config=>Path.Combine(Root,"settings.json");
 public string Backups=>Path.Combine(Root,"backups");
 public string Temp=>Path.Combine(Root,"temp");
 public string Logs=>Path.Combine(Root,"logs");
 public string ProfileDir(string name)=>Path.Combine(Profiles,Fs.Name(name));
 public string Package(Mod m)=>Path.Combine(Store,Fs.Name(m.Id),Fs.Name(m.Version));
 public string Payload(Mod m)=>Path.Combine(Package(m),"payload");
 public string SavesDir=>Path.Combine(Backups,"saves");
 public string NewId()=>DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff")+"-"+Guid.NewGuid().ToString("N")[..8];
}
