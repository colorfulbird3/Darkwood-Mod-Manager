using System.Security.Cryptography;

namespace Dmm;

public sealed partial class Manager
{
    public const string RuntimeZip = "BepInEx_win_x64_5.4.23.5.zip";
    private const string RuntimeHash = "82F9878551030F54657792C0740D9D51A09500EEAE1FBA21106B0C441E6732C4";

    private static bool CleanLoader(string game) =>
        !new[] { "winhttp.dll", "doorstop_config.ini", "BepInEx", ".doorstop_version",
            "version.dll", "dinput8.dll", "dxgi.dll", "MelonLoader", "doorstop_libs", "winmm.dll" }
            .Any(name => Fs.Exists(Path.Combine(game, name)));

    public static string LoaderPlan(string game)
    {
        if (CleanLoader(game)) return "将安装随附的 BepInEx 5.4.23.5（x64）。";
        if (Doctor.Baseline(game).Any(f => f.Level == "error"))
            throw new InvalidOperationException("已有加载器或组件不完整，未覆盖。请先保存文件夹设置，核对后在设置中修复。");
        return "复用已有 BepInEx 5，保留现有插件及配置。";
    }

    public void EnsureRuntime(bool repair = false)
    {
        string expected = S.Game;
        if (!repair && !CleanLoader(expected)) { LoaderPlan(expected); return; }
        string package = Path.Combine(AppContext.BaseDirectory, RuntimeZip);
        if (!File.Exists(package)) throw new InvalidOperationException("请完整解压 DMM，程序旁缺少 " + RuntimeZip);
        using var stream = File.OpenRead(package);
        if (Convert.ToHexString(SHA256.HashData(stream)) != RuntimeHash)
            throw new InvalidOperationException("随附 BepInEx 校验失败，请重新下载 DMM。");
        var tmp = Directory.CreateTempSubdirectory("dmm-runtime-");
        try
        {
            Packages.ExtractZip(package, tmp.FullName);
            RepairBaseChecked(tmp.FullName, game =>
            {
                if (!String.Equals(expected,game,StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("游戏目录已更改，请重新确认。");
                if (!CleanLoader(game))
                {
                    if (!repair) throw new InvalidOperationException("游戏目录已有加载器，请重新检查。");
                    foreach (string name in new[]{"winhttp.dll","doorstop_config.ini","BepInEx/core/BepInEx.dll"})
                    {
                        var path = Path.Combine(game,name);
                        Fs.Guard(path);
                        if (File.Exists(path) && Fs.Hash(path) != Fs.Hash(Path.Combine(tmp.FullName,name)))
                            throw new InvalidOperationException("现有组件与随附版本不同，已停止覆盖：" + name);
                    }
                    if (new[]{"version.dll","dinput8.dll","dxgi.dll","MelonLoader","doorstop_libs","winmm.dll"}
                        .Any(name => Fs.Exists(Path.Combine(game,name))))
                        throw new InvalidOperationException("检测到其他加载器，请先核对游戏目录。");
                }
            });
        }
        finally { tmp.Delete(true); }
    }

    // These directories belong to the loader, not the active plugin profile.
    public void InstallShared(string zip, string hash)
    {
        Locked(() =>
        {
            Ready();
            using var stream = File.OpenRead(zip);
            if (Fs.Hash(zip) != hash) throw new InvalidOperationException("压缩包已变更，请重新选择。");
            var tmp = Directory.CreateTempSubdirectory("dmm-shared-");
            var added = new List<string>();
            try
            {
                Packages.ExtractZip(zip, tmp.FullName);
                var plan = new List<(string source,string target)>();
                foreach (var file in Fs.Files(tmp.FullName))
                {
                    var parts = Path.GetRelativePath(tmp.FullName,file).Split(Path.DirectorySeparatorChar);
                    int i = Array.FindIndex(parts, s => s.Equals("BepInEx",StringComparison.OrdinalIgnoreCase));
                    if (i < 0 || i+2 >= parts.Length) continue;
                    var kind = parts[i+1].ToLowerInvariant();
                    if (kind != "patchers" && kind != "translation") continue;
                    var ext = Path.GetExtension(file).ToLowerInvariant();
                    if (!(ext is ".txt" or ".json" or ".cfg" or ".ini" or ".xml" or ".csv" or ".md" ||
                        (kind == "patchers" && ext == ".dll")))
                        throw new InvalidOperationException("不支持的共享文件：" + parts[^1]);
                    string dest = Path.Combine(S.Game,"BepInEx",Path.Combine(parts[(i+1)..]));
                    Fs.Guard(dest);
                    if (Fs.Exists(dest) && (!File.Exists(dest) || Fs.Hash(dest) != Fs.Hash(file)))
                        throw new InvalidOperationException("已存在其他版本，未覆盖：" + dest);
                    plan.Add((file,dest));
                }
                if (plan.Count == 0) throw new InvalidOperationException("ZIP 中没有 BepInEx/patchers 或 BepInEx/Translation。");
                foreach (var (source,target) in plan)
                {
                    Fs.Guard(target);
                    if (File.Exists(target) && Fs.Hash(target) == Fs.Hash(source)) continue;
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    File.Copy(source,target,false);
                    added.Add(target);
                    if (Fs.Hash(source) != Fs.Hash(target)) throw new IOException("写入校验失败：" + target);
                }
                foreach (string path in added) Log("安装共享组件：" + path);
            }
            catch
            {
                foreach (string path in added) { Fs.Guard(path); File.Delete(path); }
                throw;
            }
            finally { tmp.Delete(true); }
        });
    }
}
