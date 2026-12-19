using Dmm;
using System.IO.Compression;

namespace Dmm.Tests;

internal static class RuntimeTests
{
    internal static void Check(string root)
    {
        var game = Path.Combine(root,"Darkwood");
        var saves = Path.Combine(root,"saves");
        Directory.CreateDirectory(game);
        Directory.CreateDirectory(saves);
        File.WriteAllText(Path.Combine(game,"Darkwood.exe"),"offline");
        var manager = new Manager(Path.Combine(root,"home"));
        manager.Configure(game,saves,true);
        var proxy = Path.Combine(game,"winhttp.dll");
        var bep = Path.Combine(game,"BepInEx");
        File.WriteAllText(proxy,"unknown");
        try { manager.EnsureRuntime(); throw new Exception("Unknown proxy accepted"); }
        catch (InvalidOperationException) { }
        if (File.ReadAllText(proxy)!="unknown") throw new Exception("Proxy overwritten");
        File.Delete(proxy);
        manager.EnsureRuntime();
        if (Doctor.Baseline(game).Any(x=>x.Level=="error")) throw new Exception("Incomplete runtime");
        var fresh = new Manager(Path.Combine(root,"clean-home"));
        string second = Path.Combine(root,"fresh");
        Directory.CreateDirectory(second);
        File.WriteAllText(Path.Combine(second,"Darkwood.exe"),"offline");
        fresh.Configure(second,saves,false);
        fresh.EnsureRuntime();
        fresh.Adopt("clean");
        if (!fresh.S.Managed) throw new Exception("Clean adoption failed");
        var plugins = Directory.CreateDirectory(Path.Combine(bep,"plugins")).FullName;
        var config = Directory.CreateDirectory(Path.Combine(bep,"config")).FullName;
        File.WriteAllText(Path.Combine(config,"example.cfg"),"keep");
        File.Copy(typeof(RuntimeTests).Assembly.Location,Path.Combine(plugins,"Example.dll"));
        var before = Fs.Tree(bep);
        manager.EnsureRuntime();
        if (before!=Fs.Tree(bep)) throw new Exception("Reuse changed files");
        File.Delete(proxy);
        manager.EnsureRuntime(true);
        if (before!=Fs.Tree(bep) || !File.Exists(proxy)) throw new Exception("Repair changed files");
        manager.Adopt("existing");
        var zip=Path.Combine(root,"shared.zip");
        using (var archive=ZipFile.Open(zip,ZipArchiveMode.Create))
        {
            foreach (string name in new[]{"patchers/test.dll","Translation/zh-CN/Text/test.txt"})
            {
                using var w=new StreamWriter(archive.CreateEntry("BepInEx/"+name).Open());
                w.Write("example");
            }
        }
        manager.InstallShared(zip,Fs.Hash(zip));
        manager.InstallShared(zip,Fs.Hash(zip));
        var path=Path.Combine(bep,"Translation/zh-CN/Text/test.txt");
        if (File.ReadAllText(path)!="example" || !File.Exists(Path.Combine(bep,"patchers/test.dll")))
            throw new Exception("Shared files missing");
        File.WriteAllText(path,"edited");
        try { manager.InstallShared(zip,Fs.Hash(zip)); throw new Exception("Conflict accepted"); }
        catch (InvalidOperationException) { }
        if (File.ReadAllText(path)!="edited") throw new Exception("Translation overwritten");
    }
}
