using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Dmm;

namespace Dmm.Tests;

// DMM 生命周期离线回归。只在传入的唯一测试子目录内构造假游戏、假存档、可信基线与
// 假模组源；不执行任何程序集、进程、界面或网络操作，不触碰真实游戏与真实存档。
public static class LifecycleTests
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly Version ExpectedFakeBaseVersion = new(5, 4, 23, 0);

    private static int _assertions;
    private static string _layer = "";

    public static void Run(string root)
    {
        if (string.IsNullOrWhiteSpace(root))
            throw new InvalidOperationException("LifecycleTests.Run: root 不能为空。");
        if (!Path.IsPathFullyQualified(root))
            throw new InvalidOperationException("LifecycleTests.Run: root 必须是绝对路径：" + root);

        string rootFull = Path.GetFullPath(root);
        if (!Directory.Exists(rootFull))
            Directory.CreateDirectory(rootFull);

        string uniqueRoot;
        do
        {
            uniqueRoot = Path.Combine(
                rootFull,
                "lifecycle-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff") + "-" + Guid.NewGuid().ToString("N")[..8]);
        }
        while (Directory.Exists(uniqueRoot) || Fs.Exists(uniqueRoot));
        Directory.CreateDirectory(uniqueRoot);

        string fakeBase = ResolveFakeBase();
        _assertions = 0;
        Console.WriteLine("[lifecycle] unique root = " + uniqueRoot);
        Console.WriteLine("[lifecycle] fake base = " + fakeBase + " (AssemblyVersion " + ExpectedFakeBaseVersion + ")");

        Fixture fx = BuildFixture(uniqueRoot, fakeBase);

        if (Environment.GetEnvironmentVariable("DMM_TEST_DMF_BASE") is string baseZip &&
            Environment.GetEnvironmentVariable("DMM_TEST_DMF6") is string zip6)
            Layer("manual-dmf", () =>
            {
                var t = BuildFixture(Path.Combine(uniqueRoot, "manual-dmf"), fakeBase);
                t.M.Configure(t.Game, t.Saves, true);
                t.M.Adopt("Default");
                t.M.Install(t.M.Preview(baseZip));
                var newer = t.M.Preview(zip6);
                string src = Path.Combine(newer.Folder, "payload");
                void CopyUpdate()
                {
                    foreach (var file in Directory.GetFiles(src))
                        File.Copy(file, Path.Combine(t.GamePlugins, Path.GetFileName(file)), true);
                }
                CopyUpdate();
                var before = t.M.Inspect();
                var detected = before.Single(x => x.Code == "dmf.manual");
                Check(detected.DetectedDmfVersion == "0.8.9.4-pre.6", "detect pre.6");
                Check(!before.Any(x => x.Code == "tampered"), "group verified update");
                foreach (string name in new[] { "Telepathy.dll", "DarkwoodMultiplayerFramework.Core.dll" })
                {
                    File.AppendAllText(Path.Combine(t.GamePlugins, name), "changed");
                    var invalid = t.M.Inspect();
                    Check(invalid.Any(x => x.Code == "tampered") && !invalid.Any(x => x.Code == "dmf.manual"), name);
                    bool blocked = false;
                    try { t.M.SyncManualDmf("Default", detected); }
                    catch (InvalidOperationException) { blocked = true; }
                    Check(blocked, "stale approval");
                    CopyUpdate();
                }
                string core = Path.Combine(t.GamePlugins, "DarkwoodMultiplayerFramework.Core.dll");
                File.Delete(core);
                Check(t.M.Inspect().Any(x => x.Code == "missing-file"), "missing DMF component");
                CopyUpdate();
                string extra = Path.Combine(t.GamePlugins, "Unexpected.dll");
                File.Copy(fakeBase, extra);
                Check(t.M.Inspect().Any(x => x.Code == "extra-dll"), "extra DLL remains blocked");
                File.Delete(extra);
                t.M.SyncManualDmf("Default", detected);
                var after = t.M.Inspect();
                Check(!after.Any(x => x.Level == "error"), string.Join("; ", after.Where(x => x.Level == "error")));
                Check(t.M.LibraryItems().Count(x => x.Id == Manager.DmfAdapterId) == 2, "preserve both versions");
            });
        foreach(bool copy in new[]{true,false})
        {
            Layer(copy?"tools-copy":"tools-link",()=>{
                var t=BuildFixture(Path.Combine(uniqueRoot,copy?"toolsCopy":"toolsLink"),fakeBase);
                t.M.Configure(t.Game,t.Saves,copy);
                t.M.Adopt("Tools");
                string config="legacy.cfg";
                var old=t.M.OpenConfig(config);
                string text="[General]\nSortKey = F6\n# private-123\n";
                var backup=t.M.SaveConfig(old,text);
                Check(File.ReadAllText(backup)==old.Text,"saved original");
                Check(t.M.OpenConfig(config).Text==text,"config persisted");
                void Reject(Action fn){
                    try{fn();}catch(Exception){Check(true,"rejected");return;}
                    Check(false,"expected rejection");
                }
                Reject(()=>t.M.SaveConfig(old,"a=b"));
                Reject(()=>t.M.OpenConfig("../legacy.cfg"));
                Reject(()=>t.M.SaveConfig(t.M.OpenConfig(config),"[Missing"));
                var first=t.M.PeerSnapshot();
                var json=JsonSerializer.Serialize(first);
                Check(!json.Contains("private-123")&&!json.Contains(t.Game),"no config contents or game path");
                Check(Manager.ComparePeers(first,JsonSerializer.Deserialize<PeerReport>(json)!).Length==0,"no differences");
                t.M.SaveConfig(t.M.OpenConfig(config),text.Replace("F6","F7"));
                Check(Manager.ComparePeers(first,t.M.PeerSnapshot()).Single().Local!.Kind=="config","changed cfg");
                Reject(()=>Manager.ComparePeers(first,new PeerReport(1,first.Items.Concat(first.Items).ToArray())));
                var mods=first.Items.Single(x=>x.Kind=="mod");
                var peer=new PeerReport(1,new[]{mods with { Version="other" }});
                var diff=Manager.ComparePeers(first,peer);
                Check(diff.Any(x=>x.Local==mods&&x.Remote?.Version=="other")&&diff.Any(x=>x.Remote==null),"version and missing files");
                var ids=new[]{Manager.DmfAdapterId,"dw.forestorder.backpack"};
                Check(Manager.KeyConflicts(ids,Array.Empty<(string,string)>()).Single().Key=="F6","known default");
                Check(!Manager.KeyConflicts(ids,new[]{("dw.forestorder.backpack.cfg","SortKey = F7")}).Any(),"custom key");
                Check(Manager.KeyConflicts(new[]{"a","b"},new[]{("a.cfg","Key = F6 + LeftShift"),("b.cfg","Shortcut = leftshift + F6")}).Length==1,"normalized shortcut");
            });
        }

        Layer("baseline", () => BaselineLayer(fx));
        Layer("adopt-ordinary-directory", () => AdoptLayer(fx));
        Layer("config-preservation-link", () => ConfigLinkLayer(fx));
        Layer("install-switch-rollback", () => InstallSwitchRollbackLayer(fx));
        Layer("fault-injection-after-plugins-link", () => FaultInjectionLinkLayer(fx));
        Layer("vault-snapshot-restore-and-guards", () => VaultLayer(fx));
        Layer("copy-mode-config-preservation-and-lost-repair", () => CopyModeLayer(fx));
        Layer("junction-mode-lost-repair", () => LinkRepairLayer(fx));
        Layer("multiplayer-wrong-lock-rejection", () => MultiplayerLayer(fx));
        Layer("activation-fault-recovery", () => FaultRecoveryLayer(fx));
        Layer("baseline-repair-with-trusted", () => BaselineRepairLayer(fx));
        Layer("final-persistence", () => FinalPersistenceLayer(fx));

        Console.WriteLine("[lifecycle] ALL PASS total_assertions=" + _assertions);
    }

    // -----------------------------------------------------------------
    // 夹具
    // -----------------------------------------------------------------

    private sealed class Fixture
    {
        public Fixture(string uniqueRoot, string fakeBase)
        {
            UniqueRoot = uniqueRoot;
            FakeBase = fakeBase;
            Game = Path.Combine(uniqueRoot, "game");
            Saves = Path.Combine(uniqueRoot, "saves");
            Home = Path.Combine(uniqueRoot, "home");
            Trusted = Path.Combine(uniqueRoot, "trusted");
            Sources = Path.Combine(uniqueRoot, "sources");
            Peer = Path.Combine(uniqueRoot, "peer");
            M = new Manager(Home);
            L = new Layout(Home);
        }

        public string UniqueRoot { get; }
        public string FakeBase { get; }
        public string Game { get; }
        public string Saves { get; }
        public string Home { get; }
        public string Trusted { get; }
        public string Sources { get; }
        public string Peer { get; }
        public Manager M { get; }
        public Layout L { get; }
        public string ConfigV1 { get; set; } = "";
        public string ConfigV2 { get; set; } = "";

        public string GamePlugins => Path.Combine(Game, "BepInEx", "plugins");
        public string GameConfig => Path.Combine(Game, "BepInEx", "config");
        public string GameCore => Path.Combine(Game, "BepInEx", "core");
        public string SettingsPath => Path.Combine(Home, "settings.json");
        public string ProfileDir(string name) => L.ProfileDir(name);
        public string ProfilePlugins(string name) => Path.Combine(L.ProfileDir(name), "plugins");
        public string ProfileConfig(string name) => Path.Combine(L.ProfileDir(name), "config");
    }

    private static string ResolveFakeBase()
    {
        string? raw = Environment.GetEnvironmentVariable("DMM_FAKE_BASE");
        if (string.IsNullOrWhiteSpace(raw))
            throw new InvalidOperationException("环境变量 DMM_FAKE_BASE 未设置，无法取得离线模拟 BepInEx.dll。");
        if (!Path.IsPathFullyQualified(raw))
            throw new InvalidOperationException("环境变量 DMM_FAKE_BASE 必须是绝对路径：" + raw);

        string full = Path.GetFullPath(raw);
        if (!File.Exists(full))
            throw new InvalidOperationException("DMM_FAKE_BASE 指向的文件不存在：" + full);

        Version actual;
        try
        {
            AssemblyName assemblyName = AssemblyName.GetAssemblyName(full);
            actual = assemblyName.Version ?? new Version(0, 0, 0, 0);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("无法以只读元数据方式读取模拟 BepInEx.dll 的程序集版本：" + full, ex);
        }

        if (actual != ExpectedFakeBaseVersion)
            throw new InvalidOperationException(
                "DMM_FAKE_BASE 程序集版本应为 " + ExpectedFakeBaseVersion + "，实际为 " + actual + "：" + full);
        return full;
    }

    private static string DoorstopText()
    {
        return "[General]\n"
            + "enabled = true\n"
            + "target_assembly = BepInEx\\core\\BepInEx.Preloader.dll\n";
    }

    private static Fixture BuildFixture(string uniqueRoot, string fakeBase)
    {
        Fixture fx = new Fixture(uniqueRoot, fakeBase);

        string gameBepInEx = Path.Combine(fx.Game, "BepInEx");
        Directory.CreateDirectory(fx.Game);
        Directory.CreateDirectory(Path.Combine(gameBepInEx, "core"));
        Directory.CreateDirectory(Path.Combine(gameBepInEx, "plugins", "LegacySub"));
        Directory.CreateDirectory(Path.Combine(gameBepInEx, "config"));
        File.WriteAllText(Path.Combine(fx.Game, "Darkwood.exe"), "offline fake game launcher (never executed)", Utf8NoBom);
        File.WriteAllText(Path.Combine(fx.Game, "winhttp.dll"), "game-winhttp-v1", Utf8NoBom);
        File.WriteAllText(Path.Combine(fx.Game, "doorstop_config.ini"), DoorstopText(), Utf8NoBom);
        File.Copy(fakeBase, Path.Combine(fx.GameCore, "BepInEx.dll"), true);
        File.WriteAllText(Path.Combine(fx.GameCore, "BepInEx.Preloader.dll"), "offline preloader placeholder", Utf8NoBom);
        File.WriteAllText(Path.Combine(fx.GameCore, "0Harmony.dll"), "offline harmony placeholder", Utf8NoBom);
        File.Copy(fakeBase, Path.Combine(fx.GamePlugins, "Legacy.dll"), true);
        File.WriteAllText(Path.Combine(fx.GamePlugins, "LegacyData.txt"), "legacy-plugin-data", Utf8NoBom);
        File.WriteAllText(Path.Combine(fx.GamePlugins, "LegacySub", "nested.txt"), "legacy-nested", Utf8NoBom);
        File.WriteAllText(Path.Combine(fx.GameConfig, "legacy.cfg"), "legacy-v1", Utf8NoBom);

        string trustedBepInEx = Path.Combine(fx.Trusted, "BepInEx");
        Directory.CreateDirectory(Path.Combine(trustedBepInEx, "core"));
        File.WriteAllText(Path.Combine(fx.Trusted, "Darkwood.exe"), "offline fake trusted baseline launcher (never executed)", Utf8NoBom);
        File.WriteAllText(Path.Combine(fx.Trusted, "winhttp.dll"), "trusted-winhttp-baseline", Utf8NoBom);
        File.WriteAllText(Path.Combine(fx.Trusted, "doorstop_config.ini"), DoorstopText(), Utf8NoBom);
        File.Copy(fakeBase, Path.Combine(trustedBepInEx, "core", "BepInEx.dll"), true);
        File.WriteAllText(Path.Combine(trustedBepInEx, "core", "BepInEx.Preloader.dll"), "trusted preloader placeholder", Utf8NoBom);
        File.WriteAllText(Path.Combine(trustedBepInEx, "core", "0Harmony.dll"), "trusted harmony placeholder", Utf8NoBom);

        Directory.CreateDirectory(Path.Combine(fx.Saves, "nested"));
        File.WriteAllText(Path.Combine(fx.Saves, "slot1.sav"), "slot1-v1\n", Utf8NoBom);
        File.WriteAllText(Path.Combine(fx.Saves, "nested", "slot2.sav"), "slot2-v1\n", Utf8NoBom);

        Directory.CreateDirectory(fx.Sources);
        Directory.CreateDirectory(fx.Peer);
        return fx;
    }

    private static string CreateModSource(
        string sourcesDir, string folderName, string id, string name, string version, string dllName, string fakeBase)
    {
        string src = Path.Combine(sourcesDir, folderName);
        string plugins = Path.Combine(src, "plugins");
        Directory.CreateDirectory(plugins);
        string manifest =
            "{\n" +
            "  \"id\": \"" + id + "\",\n" +
            "  \"name\": \"" + name + "\",\n" +
            "  \"version\": \"" + version + "\",\n" +
            "  \"author\": \"DMM Tests\",\n" +
            "  \"description\": \"Lifecycle offline fixture\",\n" +
            "  \"tags\": [\"fixture\"],\n" +
            "  \"conflicts\": [],\n" +
            "  \"dependencies\": {},\n" +
            "  \"enabled\": true\n" +
            "}\n";
        File.WriteAllText(Path.Combine(src, "mod.json"), manifest, Utf8NoBom);
        File.Copy(fakeBase, Path.Combine(plugins, dllName), true);
        return src;
    }

    // -----------------------------------------------------------------
    // 断言与观察辅助
    // -----------------------------------------------------------------

    private static void Layer(string name, Action body)
    {
        string previous = _layer;
        _layer = name;
        int before = _assertions;
        try
        {
            body();
            Console.WriteLine("[PASS] lifecycle/" + name + " (" + (_assertions - before) + " assertions)");
        }
        catch (Exception ex)
        {
            Console.WriteLine("[FAIL] lifecycle/" + name + " after " + (_assertions - before) + " assertions: " + ex.Message);
            throw new InvalidOperationException("LifecycleTests 层失败 [" + name + "]：" + ex.Message, ex);
        }
        finally
        {
            _layer = previous;
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException("断言失败[" + _layer + "]：" + message);
        _assertions++;
    }

    private static void Equal(string expected, string actual, string what)
    {
        Check(
            string.Equals(expected, actual, StringComparison.Ordinal),
            what + "：期望“" + expected + "”，实际“" + actual + "”");
    }

    private static void CheckContains(string text, string part, string what)
    {
        Check(
            text != null && text.Contains(part, StringComparison.Ordinal),
            what + "：应包含“" + part + "”，实际“" + (text ?? "(null)") + "”");
    }

    private static bool SamePath(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)) return false;
        try
        {
            string a = Path.TrimEndingDirectorySeparator(Path.GetFullPath(left));
            string b = Path.TrimEndingDirectorySeparator(Path.GetFullPath(right));
            return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static void CheckSamePath(string expected, string? actual, string what)
    {
        Check(
            SamePath(expected, actual),
            what + "：期望路径“" + expected + "”，实际“" + (actual ?? "(null)") + "”");
    }

    private static void CheckTreeEqual(string expectedPath, string actualPath, string what)
    {
        Check(Directory.Exists(expectedPath), what + "：期望目录不存在：" + expectedPath);
        Check(Directory.Exists(actualPath), what + "：实际目录不存在：" + actualPath);
        string expected = Fs.Tree(expectedPath);
        string actual = Fs.Tree(actualPath);
        Check(
            string.Equals(expected, actual, StringComparison.Ordinal),
            what + "：目录树摘要不一致（期望 " + expected + "，实际 " + actual + "）");
    }

    private static T Throws<T>(Action action, string what, string? messagePart = null) where T : Exception
    {
        try
        {
            action();
        }
        catch (T ex)
        {
            if (!string.IsNullOrEmpty(messagePart) && !ex.Message.Contains(messagePart!, StringComparison.Ordinal))
                throw new InvalidOperationException(
                    "断言失败[" + _layer + "]：" + what + "：异常消息应包含“" + messagePart + "”，实际为“" + ex.Message + "”");
            _assertions++;
            return ex;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                "断言失败[" + _layer + "]：" + what + "：期望抛出 " + typeof(T).Name
                + "，实际抛出 " + ex.GetType().Name + "：" + ex.Message, ex);
        }
        throw new InvalidOperationException("断言失败[" + _layer + "]：" + what + "：期望抛出 " + typeof(T).Name + "，但未抛出异常");
    }

    private static List<string> ListDirs(string path)
    {
        if (!Directory.Exists(path)) return new List<string>();
        var list = Directory.GetDirectories(path).Select(p => Path.GetFullPath(p)).ToList();
        list.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a, b));
        return list;
    }

    private static string DescribeFindings(IEnumerable<Finding>? findings)
    {
        if (findings is null) return "(null)";
        var items = new List<string>();
        foreach (Finding item in findings)
        {
            if (item is null) continue;
            items.Add((item.Level ?? "") + ":" + (item.Code ?? "") + ":" + (item.Message ?? ""));
        }
        return items.Count == 0 ? "(none)" : string.Join(" | ", items);
    }

    private static bool HasFinding(List<Finding> findings, string code, string level)
    {
        foreach (Finding item in findings)
        {
            if (item is null) continue;
            if (!string.Equals(item.Code ?? "", code, StringComparison.Ordinal)) continue;
            if (!string.Equals(item.Level ?? "", level, StringComparison.OrdinalIgnoreCase)) continue;
            return true;
        }
        return false;
    }

    private static void NoErrors(List<Finding> findings, string what)
    {
        var errors = new List<string>();
        foreach (Finding item in findings)
        {
            if (item is null) continue;
            if (!string.Equals(item.Level ?? "", "error", StringComparison.OrdinalIgnoreCase)) continue;
            errors.Add((item.Code ?? "") + ":" + (item.Message ?? ""));
        }
        Check(
            errors.Count == 0,
            what + "：不应存在 error 级发现，实际 [" + string.Join("; ", errors) + "]；全部：" + DescribeFindings(findings));
    }

    private static void AssertInspectNoErrors(Fixture fx, string what)
    {
        List<Finding> findings = fx.M.Inspect();
        NoErrors(findings, what + "（Manager.Inspect）");
    }

    private static void AssertActivated(Fixture fx, string profileName, string mode, string what)
    {
        Check(fx.M.S.Managed, what + "：Managed 应为 true");
        Equal(profileName, fx.M.S.Active ?? "", what + "：Active");
        Equal(mode, fx.M.S.Mode ?? "", what + "：Mode");
        Check(fx.M.S.ForceCopy == string.Equals(mode, "copy", StringComparison.Ordinal), what + "：ForceCopy 应与模式一致");
        Check(Directory.Exists(fx.ProfileDir(profileName)), what + "：活动配置目录应存在：" + fx.ProfileDir(profileName));
        if (string.Equals(mode, "link", StringComparison.Ordinal))
        {
            Check(Links.Target(fx.GamePlugins) != null, what + "：game plugins 应为 junction");
            Check(Links.Matches(fx.GamePlugins, fx.ProfilePlugins(profileName)), what + "：game plugins 必须精确指向活动 profile/plugins");
            Check(Links.Matches(fx.GameConfig, fx.ProfileConfig(profileName)), what + "：game config 必须精确指向活动 profile/config");
            Check(Fs.Exists(fx.GamePlugins) && Fs.Exists(fx.GameConfig), what + "：游戏 junction 路径应存在");
        }
        else
        {
            Check(Links.Target(fx.GamePlugins) is null, what + "：复制模式 game plugins 不得是 junction");
            Check(Links.Target(fx.GameConfig) is null, what + "：复制模式 game config 不得是 junction");
            CheckTreeEqual(fx.ProfilePlugins(profileName), fx.GamePlugins, what + "：复制模式 plugins 目录树");
            CheckTreeEqual(fx.ProfileConfig(profileName), fx.GameConfig, what + "：复制模式 config 目录树");
        }
    }

    private static void AssertSettingsPersisted(Fixture fx, string what)
    {
        Settings disk = Fs.Read<Settings>(fx.SettingsPath);
        Settings mem = fx.M.S;
        Check(
            disk.Managed == mem.Managed && disk.ForceCopy == mem.ForceCopy && disk.Multiplayer == mem.Multiplayer,
            what + "：settings.json 布尔字段与内存不一致（managed/forceCopy/multiplayer）");
        Equal(mem.Active ?? "", disk.Active ?? "", what + "：settings.json active");
        Equal(mem.Previous ?? "", disk.Previous ?? "", what + "：settings.json previous");
        Equal(mem.Mode ?? "", disk.Mode ?? "", what + "：settings.json mode");
        Equal(mem.PeerLock ?? "", disk.PeerLock ?? "", what + "：settings.json peerLock");
        CheckSamePath(mem.Game, disk.Game, what + "：settings.json game");
        CheckSamePath(mem.Saves, disk.Saves, what + "：settings.json saves");
    }

    private static void AssertLockMatchesProfile(Fixture fx, string what)
    {
        string activeName = fx.M.S.Active ?? "";
        Check(activeName.Length > 0, what + "：Active 不能为空");
        Profile profile = Profiles.Load(fx.L, activeName);
        string lockPath = Path.Combine(fx.ProfileDir(profile.Name), "lock.json");
        Check(File.Exists(lockPath), what + "：profile lock.json 必须存在：" + lockPath);
        string diskLock = File.ReadAllText(lockPath);
        string expectedLock = Checks.Lock(profile);
        Check(Checks.SameLock(expectedLock, diskLock), what + "：profile/lock.json 必须与 Checks.Lock(profile) 一致");
    }

    private static Mod? FindMod(Profile profile, string id)
    {
        if (profile.Mods is null) return null;
        foreach (Mod mod in profile.Mods)
        {
            if (mod is null) continue;
            if (string.Equals(mod.Id ?? "", id, StringComparison.OrdinalIgnoreCase)) return mod;
        }
        return null;
    }

    private static long SavesBytes(Fixture fx)
    {
        long total = 0;
        foreach (string file in Fs.Files(fx.Saves))
            total += new FileInfo(file).Length;
        return total;
    }

    private static bool BackupHasOnlyLegacy(Layout layout, string backupId)
    {
        string dir = Profiles.BackupPath(layout, backupId);
        string profileJson = Path.Combine(dir, "profile.json");
        if (!File.Exists(profileJson)) return false;
        Profile p = Fs.Read<Profile>(profileJson);
        return p.Mods is not null
            && p.Mods.Count == 1
            && p.Mods[0] is not null
            && string.Equals(p.Mods[0].Id ?? "", "legacy.local", StringComparison.Ordinal);
    }

    // -----------------------------------------------------------------
    // 分层场景
    // -----------------------------------------------------------------

    private static void BaselineLayer(Fixture fx)
    {
        List<Finding> gameBase = Doctor.Baseline(fx.Game);
        Check(gameBase.Count > 0, "Doctor.Baseline(game) 应返回检查结果");
        NoErrors(gameBase, "假游戏基线");
        List<Finding> trustedBase = Doctor.Baseline(fx.Trusted);
        Check(trustedBase.Count > 0, "Doctor.Baseline(trusted) 应返回检查结果");
        NoErrors(trustedBase, "可信基线");

        Check(Links.Supports(fx.Game), "假游戏目录所在卷必须支持 NTFS junction 才能验证 junction 模式：" + fx.Game);
        Check(Links.Supports(fx.Home), "管理器目录所在卷必须支持 NTFS junction 才能验证 junction 模式：" + fx.Home);
        Check(Links.Target(fx.GamePlugins) is null, "接管前游戏 plugins 应为普通目录");
        Check(Links.Target(fx.GameConfig) is null, "接管前游戏 config 应为普通目录");
        Equal(
            Fs.Hash(fx.FakeBase),
            Fs.Hash(Path.Combine(fx.GameCore, "BepInEx.dll")),
            "假游戏 BepInEx/core/BepInEx.dll 应为 DMM_FAKE_BASE 的完整副本");
        Equal(
            Fs.Hash(fx.FakeBase),
            Fs.Hash(Path.Combine(fx.Trusted, "BepInEx", "core", "BepInEx.dll")),
            "可信基线 BepInEx/core/BepInEx.dll 应为 DMM_FAKE_BASE 的完整副本");
    }

    private static void AdoptLayer(Fixture fx)
    {
        string originalPluginsTree = Fs.Tree(fx.GamePlugins);
        string originalConfigTree = Fs.Tree(fx.GameConfig);
        string originalSavesTree = Fs.Tree(fx.Saves);
        long originalSavesBytes = SavesBytes(fx);
        List<string> activationBefore = ListDirs(Path.Combine(fx.Home, "backups", "activation"));

        fx.M.Configure(fx.Game, fx.Saves, false);
        Check(!fx.M.S.Managed, "Configure 后尚未接管，Managed 应为 false");
        Check(!fx.M.S.ForceCopy, "Configure(forceCopy=false) 后 ForceCopy 应为 false");
        CheckSamePath(fx.Game, fx.M.S.Game, "Configure 后 S.Game");
        CheckSamePath(fx.Saves, fx.M.S.Saves, "Configure 后 S.Saves");

        fx.M.Adopt("Default");

        Check(fx.M.S.Managed, "接管后 Managed 应为 true");
        Equal("Default", fx.M.S.Active ?? "", "接管后 Active");
        Equal("", fx.M.S.Previous ?? "", "首次接管后 Previous 应为空");
        AssertActivated(fx, "Default", "link", "接管后");

        Profile captured = Profiles.Load(fx.L, "Default");
        Equal("Default", captured.Name, "捕获配置名称");
        Check(captured.Mods is not null && captured.Mods.Count == 1, "接管捕获应只包含一个 legacy 包");
        Mod legacy = captured.Mods![0];
        Equal("legacy.local", legacy.Id, "legacy 包 Id");
        Check(legacy.Enabled, "legacy 包应启用");
        Equal(originalPluginsTree, legacy.Sha256, "legacy 包 Sha256 应等于原 plugins 树摘要");
        Equal(originalPluginsTree[..12], legacy.Version, "legacy 包 Version 应为原 plugins 树摘要前 12 位");
        Equal(originalPluginsTree, Fs.Tree(fx.ProfilePlugins("Default")), "接管后 profile/plugins 应保持原 plugins 内容");
        Equal(originalConfigTree, Fs.Tree(fx.ProfileConfig("Default")), "接管后 profile/config 应保持原 config 内容");
        string legacyPayload = fx.L.Payload(legacy);
        Check(Directory.Exists(legacyPayload), "legacy 包 payload 应存在：" + legacyPayload);
        Equal(originalPluginsTree, Fs.Tree(legacyPayload), "legacy 包 payload 应等于原 plugins 树");
        Check(File.Exists(Path.Combine(fx.L.Package(legacy), "mod.json")), "legacy 包应包含 mod.json");
        string lockPath = Path.Combine(fx.ProfileDir("Default"), "lock.json");
        Check(File.Exists(lockPath), "接管后 profile/lock.json 应存在");
        Check(Checks.SameLock(Checks.Lock(captured), File.ReadAllText(lockPath)), "接管后 lock.json 应与 Checks.Lock 一致");

        List<string> activationAfter = ListDirs(Path.Combine(fx.Home, "backups", "activation"));
        var newWorkDirs = activationAfter
            .Where(d => !activationBefore.Any(b => SamePath(b, d)))
            .ToList();
        Check(newWorkDirs.Count == 1, "接管应创建一个激活事务工作目录，实际 " + newWorkDirs.Count + "：" + string.Join(",", newWorkDirs));
        string oldPluginsBackup = Path.Combine(newWorkDirs[0], "original-plugins");
        string oldConfigBackup = Path.Combine(newWorkDirs[0], "original-config");
        Check(Directory.Exists(oldPluginsBackup), "接管必须完整保全原 plugins 目录到管理器备份：" + oldPluginsBackup);
        Equal(originalPluginsTree, Fs.Tree(oldPluginsBackup), "接管保全的原 plugins 目录树");
        Check(Directory.Exists(oldConfigBackup), "接管必须完整保全原 config 目录到管理器备份：" + oldConfigBackup);
        Equal(originalConfigTree, Fs.Tree(oldConfigBackup), "接管保全的原 config 目录树");

        List<Snapshot> snapshots = Vault.List(fx.L);
        Check(snapshots.Count == 1, "首次接管应创建 1 个存档快照，实际 " + snapshots.Count);
        Snapshot adoptSnapshot = snapshots[0];
        CheckContains(adoptSnapshot.Reason, "激活前快照：adopt", "接管前快照原因");
        Check(adoptSnapshot.Count == 2, "接管前快照文件数应为 2，实际 " + adoptSnapshot.Count);
        Check(adoptSnapshot.Bytes == originalSavesBytes, "接管前快照字节数不符：期望 " + originalSavesBytes + "，实际 " + adoptSnapshot.Bytes);
        Equal(originalSavesTree, Fs.Tree(Path.Combine(fx.L.SavesDir, adoptSnapshot.Id, "data")), "接管前快照副本树");

        AssertSettingsPersisted(fx, "接管后");
        AssertInspectNoErrors(fx, "接管后");

        Manager reloaded = new Manager(fx.Home);
        Check(reloaded.S.Managed, "重新加载 Manager 后 Managed 应保持 true");
        Equal("Default", reloaded.S.Active ?? "", "重新加载 Manager 后 Active");
        Equal("link", reloaded.S.Mode ?? "", "重新加载 Manager 后 Mode");
        Check(!reloaded.S.ForceCopy, "重新加载 Manager 后 ForceCopy 应保持 false");
        Profile? current = reloaded.Current();
        Check(current != null && string.Equals(current.Name, "Default", StringComparison.Ordinal), "重新加载 Manager 后 Current() 应为 Default");
    }

    private static void ConfigLinkLayer(Fixture fx)
    {
        File.WriteAllText(Path.Combine(fx.GameConfig, "legacy.cfg"), "legacy-v2", Utf8NoBom);
        File.WriteAllText(Path.Combine(fx.GameConfig, "shared.cfg"), "shared=1", Utf8NoBom);
        Equal("legacy-v2", File.ReadAllText(Path.Combine(fx.ProfileConfig("Default"), "legacy.cfg")), "junction 写入应直接落入活动配置 config");
        Check(File.Exists(Path.Combine(fx.ProfileConfig("Default"), "shared.cfg")), "新增配置文件应通过 junction 落入活动配置 config");
        Check(Links.Matches(fx.GameConfig, fx.ProfileConfig("Default")), "修改配置后 game config 仍应精确指向活动 profile/config");
        fx.ConfigV1 = Fs.Tree(fx.ProfileConfig("Default"));
        Check(fx.ConfigV1.Length == 64, "配置目录树摘要应为 64 位：实际 " + fx.ConfigV1);
        AssertSettingsPersisted(fx, "配置写入后");
        AssertInspectNoErrors(fx, "配置写入后");

        // Q04 回归：link 模式配置 junction 被替换为空普通目录时，Doctor.Inspect 必须报 error。
        Check(Links.Matches(fx.GameConfig, fx.ProfileConfig("Default")), "Q04 link 前置：game config 应精确指向活动 profile/config");
        Links.Remove(fx.GameConfig);
        Check(!Fs.Exists(fx.GameConfig), "Q04 link：移除 game config junction 后路径应不存在");
        Directory.CreateDirectory(fx.GameConfig);
        Check(Links.Target(fx.GameConfig) is null, "Q04 link：替换后的 game config 应为普通目录");
        Check(Directory.GetFileSystemEntries(fx.GameConfig).Length == 0, "Q04 link：替换后的 game config 应为空普通目录");
        List<Finding> linkShapeFindings = Doctor.Inspect(fx.L, fx.M.S, fx.M.Current());
        Check(
            HasFinding(linkShapeFindings, "managed.config.link", "error"),
            "Q04 link：空普通目录替换配置 junction 后 Doctor.Inspect 应报 error managed.config.link：" + DescribeFindings(linkShapeFindings));
        Directory.Delete(fx.GameConfig, false);
        Links.Create(fx.GameConfig, fx.ProfileConfig("Default"));
        Check(Links.Matches(fx.GameConfig, fx.ProfileConfig("Default")), "Q04 link：测试后应恢复 game config junction");
        Equal(fx.ConfigV1, Fs.Tree(fx.ProfileConfig("Default")), "Q04 link：恢复 junction 后 profile config 目录树应保持");
        Equal("legacy-v2", File.ReadAllText(Path.Combine(fx.GameConfig, "legacy.cfg")), "Q04 link：恢复 junction 后应仍可读取 game config legacy.cfg");
        AssertInspectNoErrors(fx, "Q04 link：配置 junction 恢复后");
    }

    private static void InstallSwitchRollbackLayer(Fixture fx)
    {
        string legacyPluginsTree = Fs.Tree(fx.ProfilePlugins("Default"));
        string configV1 = fx.ConfigV1;
        HashSet<string> historyBeforeAlpha = new(
            Profiles.History(fx.L).Select(h => h.Id), StringComparer.Ordinal);
        int snapshotBeforeAlpha = Vault.List(fx.L).Count;

        string alphaSrc = CreateModSource(fx.Sources, "alpha", "fixture.alpha", "Alpha Fixture", "1.0.0", "Alpha.dll", fx.FakeBase);
        string download = Path.Combine(fx.Sources, "alpha.ZIP");
        System.IO.Compression.ZipFile.CreateFromDirectory(alphaSrc, download);
        for (int i = 0; i < 2; i++)
            Check(fx.M.AddDownloadToLibrary(download)?.Id == "fixture.alpha", "ZIP 应直接入库");
        Check(fx.M.LibraryItems().Count(m => m.Id == "fixture.alpha") == 1, "重复下载不应重复入库");
        Check(FindMod(Profiles.Load(fx.L, "Default"), "fixture.alpha") == null, "下载不应修改整合包");
        Equal(legacyPluginsTree, Fs.Tree(fx.ProfilePlugins("Default")), "入库不部署插件");
        Preview alphaPreview = fx.M.Preview(alphaSrc);
        Check(!alphaPreview.NeedsMapping, "带完整 mod.json 的预览不应需要手动映射");
        Equal("fixture.alpha", alphaPreview.Mod.Id, "Alpha 预览 Id");
        Equal("Alpha Fixture", alphaPreview.Mod.Name, "Alpha 预览 Name");
        Equal("1.0.0", alphaPreview.Mod.Version, "Alpha 预览 Version");
        Check(
            alphaPreview.Files.Length == 1 && string.Equals(alphaPreview.Files[0], "Alpha.dll", StringComparison.Ordinal),
            "Alpha 预览文件列表应为 [Alpha.dll]，实际 " + string.Join(",", alphaPreview.Files));
        CheckSamePath(fx.L.Temp, Path.GetDirectoryName(alphaPreview.Folder), "预览目录应为 temp 的直接子目录");

        fx.M.Install(alphaPreview, true);
        Profile afterAlpha = Profiles.Load(fx.L, "Default");
        Check(afterAlpha.Mods.Count == 2, "安装 Alpha 后 Default 应有 2 个模组，实际 " + afterAlpha.Mods.Count);
        Mod? alphaEntry = FindMod(afterAlpha, "fixture.alpha");
        Mod? legacyEntry = FindMod(afterAlpha, "legacy.local");
        Check(alphaEntry != null && alphaEntry.Enabled, "安装后 Default 应包含启用的 fixture.alpha");
        Check(legacyEntry != null && legacyEntry.Enabled, "安装 Alpha 后 legacy.local 应仍启用");
        AssertActivated(fx, "Default", "link", "安装 Alpha 后");
        Check(File.Exists(Path.Combine(fx.ProfilePlugins("Default"), "Alpha.dll")), "安装后 profile/plugins 应包含 Alpha.dll");
        Check(File.Exists(Path.Combine(fx.GamePlugins, "Alpha.dll")), "安装后 game plugins 应包含 Alpha.dll");
        Check(File.Exists(Path.Combine(fx.GamePlugins, "Legacy.dll")), "安装后 game plugins 应仍包含 Legacy.dll");
        Check(Directory.Exists(fx.L.Payload(alphaEntry!)), "store 应保存 Alpha 包 payload：" + fx.L.Payload(alphaEntry!));
        Check(File.Exists(Path.Combine(fx.L.Payload(alphaEntry!), "Alpha.dll")), "store 中 Alpha 包 payload 应含 Alpha.dll");
        Check(Vault.List(fx.L).Count > snapshotBeforeAlpha, "安装切换前应创建存档快照");
        Equal("legacy-v2", File.ReadAllText(Path.Combine(fx.GameConfig, "legacy.cfg")), "安装 Alpha 后配置应保持");
        AssertLockMatchesProfile(fx, "安装 Alpha 后");
        AssertSettingsPersisted(fx, "安装 Alpha 后");
        AssertInspectNoErrors(fx, "安装 Alpha 后");

        ProfileBackup? legacyBackup = null;
        foreach (ProfileBackup item in Profiles.History(fx.L))
        {
            if (historyBeforeAlpha.Contains(item.Id)) continue;
            if (!string.Equals(item.Name, "Default", StringComparison.Ordinal)) continue;
            if (!BackupHasOnlyLegacy(fx.L, item.Id)) continue;
            legacyBackup = item;
        }
        Check(legacyBackup != null, "安装 Alpha 前应自动备份 Default（仅含 legacy 包）");
        string legacyBackupId = legacyBackup!.Id;

        fx.M.Create("Alternate", null);
        Profile alternate0 = Profiles.Load(fx.L, "Alternate");
        Equal("Alternate", alternate0.Name, "新建配置名称");
        Check(alternate0.Mods != null && alternate0.Mods.Count == 0, "新建 Alternate 应为空配置");
        int snapshotBeforeSwitch = Vault.List(fx.L).Count;

        fx.M.Switch("Alternate");
        Equal("Alternate", fx.M.S.Active ?? "", "切换到 Alternate 后 Active");
        Equal("Default", fx.M.S.Previous ?? "", "切换到 Alternate 后 Previous");
        AssertActivated(fx, "Alternate", "link", "切换到 Alternate 后");
        Check(Fs.Files(fx.ProfilePlugins("Alternate")).Length == 0, "Alternate 初始 plugins 应为空目录");
        Check(Fs.Files(fx.ProfileConfig("Alternate")).Length == 0, "空白整合包不得继承 Default 配置");
        File.WriteAllText(Path.Combine(fx.GameConfig, "alternate-only.cfg"), "alternate");
        string alternateConfig = Fs.Tree(fx.ProfileConfig("Alternate"));
        Equal(configV1, Fs.Tree(fx.ProfileConfig("Default")), "切换配置后 Default 的 config 应保持");
        Check(!File.Exists(Path.Combine(fx.GamePlugins, "Alpha.dll")), "切换到 Alternate 后游戏 plugins 不应残留 Alpha.dll");
        Check(!File.Exists(Path.Combine(fx.GamePlugins, "Legacy.dll")), "切换到 Alternate 后游戏 plugins 不应残留 Legacy.dll");
        Check(Vault.List(fx.L).Count > snapshotBeforeSwitch, "切换配置前应创建存档快照");
        AssertLockMatchesProfile(fx, "切换到 Alternate 后");
        AssertInspectNoErrors(fx, "切换到 Alternate 后");

        int snapshotBeforeBeta = Vault.List(fx.L).Count;
        string betaSrc = CreateModSource(fx.Sources, "beta", "fixture.beta", "Beta Fixture", "1.0.0", "Beta.dll", fx.FakeBase);
        Preview betaPreview = fx.M.Preview(betaSrc);
        Equal("fixture.beta", betaPreview.Mod.Id, "Beta 预览 Id");
        fx.M.Install(betaPreview, true);
        Profile alternate1 = Profiles.Load(fx.L, "Alternate");
        Check(alternate1.Mods.Count == 1 && FindMod(alternate1, "fixture.beta") != null, "安装 Beta 后 Alternate 应只包含 fixture.beta");
        AssertActivated(fx, "Alternate", "link", "在 Alternate 安装 Beta 后");
        Check(File.Exists(Path.Combine(fx.GamePlugins, "Beta.dll")), "Alternate 安装后 game plugins 应包含 Beta.dll");
        Check(!File.Exists(Path.Combine(fx.GamePlugins, "Alpha.dll")), "Alternate 安装后 game plugins 不应包含 Alpha.dll");
        Equal(alternateConfig, Fs.Tree(fx.ProfileConfig("Alternate")), "在 Alternate 安装 Beta 后 config 应保持");
        Check(Vault.List(fx.L).Count > snapshotBeforeBeta, "安装 Beta 前应创建存档快照");
        AssertLockMatchesProfile(fx, "在 Alternate 安装 Beta 后");
        AssertInspectNoErrors(fx, "在 Alternate 安装 Beta 后");

        fx.M.Switch("Default");
        Equal("Default", fx.M.S.Active ?? "", "切回 Default 后 Active");
        Equal("Alternate", fx.M.S.Previous ?? "", "切回 Default 后 Previous");
        AssertActivated(fx, "Default", "link", "切回 Default 后");
        Check(File.Exists(Path.Combine(fx.GamePlugins, "Legacy.dll")), "切回 Default 后 game plugins 应包含 Legacy.dll");
        Check(File.Exists(Path.Combine(fx.GamePlugins, "Alpha.dll")), "切回 Default 后 game plugins 应包含 Alpha.dll");
        Check(!File.Exists(Path.Combine(fx.GamePlugins, "Beta.dll")), "切回 Default 后 game plugins 不应包含 Beta.dll");
        Equal(configV1, Fs.Tree(fx.ProfileConfig("Default")), "切回 Default 后 config 应保持");
        Equal(alternateConfig, Fs.Tree(fx.ProfileConfig("Alternate")), "切回 Default 后应保留 Alternate 自己的配置");
        AssertInspectNoErrors(fx, "切回 Default 后");

        fx.M.Rollback(legacyBackupId);
        Profile rolled = Profiles.Load(fx.L, "Default");
        Check(rolled.Mods.Count == 1, "回滚后 Default 应恢复为 1 个模组，实际 " + rolled.Mods.Count);
        Mod? rolledLegacy = FindMod(rolled, "legacy.local");
        Check(rolledLegacy != null && rolledLegacy.Enabled, "回滚后 Default 应恢复启用的 legacy.local");
        Check(FindMod(rolled, "fixture.alpha") == null, "回滚后 Default 不应包含 fixture.alpha");
        Equal(legacyPluginsTree, Fs.Tree(fx.ProfilePlugins("Default")), "回滚后 profile/plugins 应恢复为 legacy 树");
        Check(File.Exists(Path.Combine(fx.GamePlugins, "Legacy.dll")), "回滚后 game plugins 应包含 Legacy.dll");
        Check(!File.Exists(Path.Combine(fx.GamePlugins, "Alpha.dll")), "回滚后 game plugins 不应包含 Alpha.dll");
        Check(File.Exists(Path.Combine(fx.Home, "store", "fixture.alpha", "1.0.0", "payload", "Alpha.dll")), "回滚不得删除 store 中的孤立 Alpha 包");
        Equal("Default", fx.M.S.Active ?? "", "回滚后 Active");
        Equal("Alternate", fx.M.S.Previous ?? "", "回滚后 Previous");
        Equal("link", fx.M.S.Mode ?? "", "回滚后 Mode");
        Equal(configV1, Fs.Tree(fx.ProfileConfig("Default")), "回滚后 config 应保持");
        AssertActivated(fx, "Default", "link", "回滚后");
        AssertLockMatchesProfile(fx, "回滚后");
        AssertSettingsPersisted(fx, "回滚后");
        AssertInspectNoErrors(fx, "回滚后");
    }

    private static void FaultInjectionLinkLayer(Fixture fx)
    {
        Profile beforeProfile = Profiles.Load(fx.L, "Default");
        Check(FindMod(beforeProfile, "legacy.local") != null, "注入前 Default 应含 legacy.local");
        string profileTreeBefore = Fs.Tree(fx.ProfileDir("Default"));
        string settingsHashBefore = Fs.Hash(fx.SettingsPath);
        string lockPath = Path.Combine(fx.ProfileDir("Default"), "lock.json");
        string lockBefore = File.ReadAllText(lockPath);
        string observedPhase = "";

        fx.M.Fault = phase =>
        {
            if (!string.Equals(phase, "after-plugins", StringComparison.Ordinal)) return;
            observedPhase = phase;
            throw new InvalidOperationException("Injected failure after-plugins (link)");
        };

        InvalidOperationException failure = null!;
        try
        {
            failure = Throws<InvalidOperationException>(
                () => fx.M.Toggle("legacy.local", false),
                "after-plugins 注入应使禁用操作失败并回滚",
                "after-plugins");
        }
        finally
        {
            fx.M.Fault = null;
        }

        Check(string.Equals(observedPhase, "after-plugins", StringComparison.Ordinal), "Fault 钩子应收到 after-plugins，实际“" + observedPhase + "”");
        CheckContains(failure.Message, "回滚", "注入失败后的异常应说明已回滚");

        Profile afterProfile = Profiles.Load(fx.L, "Default");
        Mod? legacy = FindMod(afterProfile, "legacy.local");
        Check(legacy != null && legacy.Enabled, "失败回滚后 Default 中 legacy.local 应保持启用");
        Equal("Default", fx.M.S.Active ?? "", "失败回滚后 Active");
        Equal("Alternate", fx.M.S.Previous ?? "", "失败回滚后 Previous");
        Equal("link", fx.M.S.Mode ?? "", "失败回滚后 Mode");
        Check(fx.M.S.Managed, "失败回滚后 Managed 应为 true");
        Equal(profileTreeBefore, Fs.Tree(fx.ProfileDir("Default")), "失败回滚后活动 profile 目录树应完全恢复");
        Equal(settingsHashBefore, Fs.Hash(fx.SettingsPath), "失败回滚后 settings.json 不应被改动");
        Equal(lockBefore, File.ReadAllText(lockPath), "失败回滚后 lock.json 不应被改动");
        Check(File.Exists(Path.Combine(fx.GamePlugins, "Legacy.dll")), "失败回滚后 game plugins 应保留 Legacy.dll");
        Check(!File.Exists(Path.Combine(fx.GamePlugins, "Alpha.dll")), "失败回滚后 game plugins 不应出现 Alpha.dll");
        AssertActivated(fx, "Default", "link", "失败回滚后");
        Equal("legacy-v2", File.ReadAllText(Path.Combine(fx.GameConfig, "legacy.cfg")), "失败回滚后 config 应保持");
        string logPath = Path.Combine(fx.Home, "backups", "activation.txn.json");
        Check(!File.Exists(logPath) && !Fs.Exists(logPath), "成功回滚后不应残留 activation.txn.json");
        AssertLockMatchesProfile(fx, "失败回滚后");
        AssertSettingsPersisted(fx, "失败回滚后");
        AssertInspectNoErrors(fx, "失败回滚后");
    }

    private static void VaultLayer(Fixture fx)
    {
        string originalSavesTree = Fs.Tree(fx.Saves);
        int beforeSnapshot = Vault.List(fx.L).Count;

        Snapshot manual = fx.M.SnapshotNow();
        Equal("手动快照", manual.Reason, "SnapshotNow 原因");
        Check(manual.Count == 2, "手动快照文件数应为 2，实际 " + manual.Count);
        Check(manual.Bytes == SavesBytes(fx), "手动快照字节数不符：期望 " + SavesBytes(fx) + "，实际 " + manual.Bytes);
        List<Snapshot> listed = Vault.List(fx.L);
        Check(listed.Count == beforeSnapshot + 1, "SnapshotNow 应增加 1 个快照，实际增加 " + (listed.Count - beforeSnapshot));
        Check(listed.Any(s => string.Equals(s.Id, manual.Id, StringComparison.Ordinal)), "Vault.List 应包含刚创建的手动快照");
        Equal(originalSavesTree, Fs.Tree(Path.Combine(fx.L.SavesDir, manual.Id, "data")), "手动快照 data 目录树");

        File.WriteAllText(Path.Combine(fx.Saves, "slot1.sav"), "slot1-mutated", Utf8NoBom);
        File.Delete(Path.Combine(fx.Saves, "nested", "slot2.sav"));
        File.WriteAllText(Path.Combine(fx.Saves, "extra.tmp"), "extra", Utf8NoBom);
        string mutatedTree = Fs.Tree(fx.Saves);
        Check(!string.Equals(originalSavesTree, mutatedTree, StringComparison.Ordinal), "测试夹具应已改动存档树");
        int beforeRestore = Vault.List(fx.L).Count;

        fx.M.RestoreSave(manual.Id);
        Equal(originalSavesTree, Fs.Tree(fx.Saves), "RestoreSave 后存档树应恢复为快照内容");
        Check(!File.Exists(Path.Combine(fx.Saves, "extra.tmp")), "RestoreSave 后不应残留新增文件 extra.tmp");
        Check(File.Exists(Path.Combine(fx.Saves, "nested", "slot2.sav")), "RestoreSave 后应恢复 nested/slot2.sav");
        Equal("slot1-v1\n", File.ReadAllText(Path.Combine(fx.Saves, "slot1.sav")), "RestoreSave 后 slot1.sav 内容");
        Equal("slot2-v1\n", File.ReadAllText(Path.Combine(fx.Saves, "nested", "slot2.sav")), "RestoreSave 后 slot2.sav 内容");

        List<Snapshot> afterRestore = Vault.List(fx.L);
        Check(afterRestore.Count == beforeRestore + 1, "RestoreSave 前应新增 1 个“恢复前备份”快照，实际 " + (afterRestore.Count - beforeRestore));
        Snapshot? preRestore = afterRestore.FirstOrDefault(s => string.Equals(s.Reason, "恢复前备份", StringComparison.Ordinal));
        Check(preRestore != null, "恢复前应生成原因为“恢复前备份”的快照");
        Check(preRestore != null && preRestore.Count == 2, "恢复前备份快照文件数应为 2，实际 " + (preRestore?.Count ?? -1));
        Equal(mutatedTree, Fs.Tree(Path.Combine(fx.L.SavesDir, preRestore!.Id, "data")), "恢复前备份应完整保存被覆盖的存档状态");

        string txnPath = Path.Combine(fx.L.SavesDir, "restore.txn.json");
        if (File.Exists(txnPath))
        {
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(txnPath));
            string? phase = doc.RootElement.TryGetProperty("phase", out JsonElement phaseElement) && phaseElement.ValueKind == JsonValueKind.String
                ? phaseElement.GetString()
                : null;
            Equal("completed", phase ?? "", "恢复事务日志 phase 应为 completed");
        }
        Vault.Recover(fx.L, fx.Saves);
        Equal(originalSavesTree, Fs.Tree(fx.Saves), "Recover 对已完成恢复应为空操作且不改动存档");
        AssertInspectNoErrors(fx, "快照恢复后");

        // 零文件快照铁律：首次允许，已有快照不得再空快照，空快照不得覆盖现有存档。
        Layout emptyLayout = new Layout(Path.Combine(fx.UniqueRoot, "vault-empty-home"));
        string emptySaves = Path.Combine(fx.UniqueRoot, "vault-empty-saves");
        Snapshot zero = Vault.Take(emptyLayout, emptySaves, "首次空快照");
        Check(zero.Count == 0 && zero.Bytes == 0, "首次零文件快照应为 0 文件 0 字节");
        Check(!Directory.Exists(emptySaves), "零文件快照不应创建存档根目录");
        Throws<InvalidOperationException>(
            () => Vault.Take(emptyLayout, emptySaves, "再次空快照"),
            "已有快照时不得再次创建空快照",
            "已有快照");
        Directory.CreateDirectory(emptySaves);
        File.WriteAllText(Path.Combine(emptySaves, "keep.sav"), "keep-me", Utf8NoBom);
        Throws<InvalidOperationException>(
            () => Vault.Restore(emptyLayout, emptySaves, zero.Id),
            "空快照不得覆盖现有存档目录",
            "空快照");
        Equal("keep-me", File.ReadAllText(Path.Combine(emptySaves, "keep.sav")), "拒绝空快照覆盖后现有存档应保持原样");

        // Q04 回归：同一 Layout 下，用来源 A 的快照恢复来源 B 必须在任何覆盖前拒绝，并保留 B 原目录内容。
        string crossBase = Path.Combine(fx.UniqueRoot, "vault-cross-source");
        Directory.CreateDirectory(crossBase);
        Layout crossLayout = new Layout(Path.Combine(crossBase, "manager"));
        string crossSourceA = Path.Combine(crossBase, "saves-a");
        string crossSourceB = Path.Combine(crossBase, "saves-b");
        Directory.CreateDirectory(Path.Combine(crossSourceA, "nested"));
        File.WriteAllText(Path.Combine(crossSourceA, "save-a.sav"), "source-a-data", Utf8NoBom);
        File.WriteAllText(Path.Combine(crossSourceA, "nested", "deep.sav"), "source-a-nested", Utf8NoBom);
        Directory.CreateDirectory(Path.Combine(crossSourceB, "nested"));
        File.WriteAllText(Path.Combine(crossSourceB, "keep-b.sav"), "source-b-keep", Utf8NoBom);
        File.WriteAllText(Path.Combine(crossSourceB, "nested", "keep-b2.sav"), "source-b-nested", Utf8NoBom);
        string sourceBTreeBefore = Fs.Tree(crossSourceB);
        Snapshot sourceASnapshot = Vault.Take(crossLayout, crossSourceA, "Q04 跨来源源 A");
        int crossCountBefore = Vault.List(crossLayout).Count;
        string crossEntriesBefore = string.Join("|", Directory.GetFileSystemEntries(crossBase)
            .Select(p => Path.GetFileName(p) ?? "")
            .OrderBy(n => n, StringComparer.Ordinal));
        InvalidOperationException sourceMismatch = Throws<InvalidOperationException>(
            () => Vault.Restore(crossLayout, crossSourceB, sourceASnapshot.Id),
            "Q04：同一 Layout 不同来源的快照恢复必须拒绝",
            "来源");
        CheckContains(sourceMismatch.Message, "拒绝", "Q04：跨来源恢复异常应明确拒绝");
        Equal(sourceBTreeBefore, Fs.Tree(crossSourceB), "Q04：跨来源恢复被拒后目标存档目录树应保持原内容");
        Equal("source-b-keep", File.ReadAllText(Path.Combine(crossSourceB, "keep-b.sav")), "Q04：跨来源恢复被拒后 keep-b.sav 内容应保持");
        Equal("source-b-nested", File.ReadAllText(Path.Combine(crossSourceB, "nested", "keep-b2.sav")), "Q04：跨来源恢复被拒后 nested/keep-b2.sav 内容应保持");
        Check(Vault.List(crossLayout).Count == crossCountBefore, "Q04：跨来源恢复被拒不得新增快照或恢复前备份");
        Check(Vault.List(crossLayout).Any(s => string.Equals(s.Id, sourceASnapshot.Id, StringComparison.Ordinal)), "Q04：跨来源恢复被拒后源 A 快照应保持");
        string crossTxnPath = Path.Combine(crossLayout.SavesDir, "restore.txn.json");
        Check(!Fs.Exists(crossTxnPath) && !File.Exists(crossTxnPath), "Q04：跨来源恢复被拒不得留下恢复事务日志");
        string crossEntriesAfter = string.Join("|", Directory.GetFileSystemEntries(crossBase)
            .Select(p => Path.GetFileName(p) ?? "")
            .OrderBy(n => n, StringComparer.Ordinal));
        Equal(crossEntriesBefore, crossEntriesAfter, "Q04：跨来源恢复被拒不得在目标父目录留下临时或原件目录");
    }

    private static void CopyModeLayer(Fixture fx)
    {
        string configV1 = fx.ConfigV1;
        int snapshotBeforeMode = Vault.List(fx.L).Count;

        fx.M.Configure(fx.Game, fx.Saves, true);
        Check(fx.M.S.ForceCopy, "切换复制模式后 ForceCopy 应为 true");
        Equal("copy", fx.M.S.Mode ?? "", "切换复制模式后 Mode");
        Equal("Default", fx.M.S.Active ?? "", "切换复制模式后 Active");
        Equal("Alternate", fx.M.S.Previous ?? "", "切换复制模式后 Previous");
        AssertActivated(fx, "Default", "copy", "切换到复制模式后");
        Equal(configV1, Fs.Tree(fx.ProfileConfig("Default")), "切换复制模式后 profile config 应保持");
        Equal(configV1, Fs.Tree(fx.GameConfig), "切换复制模式后 game config 应保持");
        Check(File.Exists(Path.Combine(fx.GamePlugins, "Legacy.dll")), "复制模式 game plugins 应包含 Legacy.dll");
        Check(!File.Exists(Path.Combine(fx.GamePlugins, "Alpha.dll")), "复制模式 game plugins 不应包含 Alpha.dll");
        Check(Vault.List(fx.L).Count > snapshotBeforeMode, "模式切换前应创建存档快照");
        AssertLockMatchesProfile(fx, "切换到复制模式后");
        AssertSettingsPersisted(fx, "切换到复制模式后");
        AssertInspectNoErrors(fx, "切换到复制模式后");

        // Q04 回归：copy 模式配置目录被替换为 junction 时，Doctor.Inspect 必须报 error。
        Check(Links.Target(fx.GameConfig) is null, "Q04 copy 前置：game config 应为不含重解析点的普通目录");
        Directory.Delete(fx.GameConfig, true);
        Check(!Fs.Exists(fx.GameConfig), "Q04 copy：移除普通 game config 后路径应不存在");
        Links.Create(fx.GameConfig, fx.ProfileConfig("Default"));
        Check(Links.Matches(fx.GameConfig, fx.ProfileConfig("Default")), "Q04 copy：测试 junction 应指向活动 profile/config");
        List<Finding> copyShapeFindings = Doctor.Inspect(fx.L, fx.M.S, fx.M.Current());
        Check(
            HasFinding(copyShapeFindings, "managed.config.copy", "error"),
            "Q04 copy：junction 替换配置目录后 Doctor.Inspect 应报 error managed.config.copy：" + DescribeFindings(copyShapeFindings));
        Links.Remove(fx.GameConfig);
        Check(!Fs.Exists(fx.GameConfig), "Q04 copy：Links.Remove 后测试 junction 应不存在");
        Fs.Copy(fx.ProfileConfig("Default"), fx.GameConfig);
        Check(Links.Target(fx.GameConfig) is null, "Q04 copy：恢复后的 game config 应再次为普通目录");
        Equal(configV1, Fs.Tree(fx.GameConfig), "Q04 copy：恢复普通复制目录后 game config 目录树应保持");
        Equal(configV1, Fs.Tree(fx.ProfileConfig("Default")), "Q04 copy：配置形态守卫测试不得改动 profile config");
        AssertInspectNoErrors(fx, "Q04 copy：恢复普通复制目录后");

        // 在复制模式运行期改动游戏 config，验证切回 junction 时 SyncCopy 与 Activate 均保持配置。
        File.WriteAllText(Path.Combine(fx.GameConfig, "legacy.cfg"), "legacy-copy-runtime", Utf8NoBom);
        File.WriteAllText(Path.Combine(fx.GameConfig, "runtime.cfg"), "runtime=1", Utf8NoBom);
        string configV2 = Fs.Tree(fx.GameConfig);
        fx.ConfigV2 = configV2;
        Check(!string.Equals(configV1, configV2, StringComparison.Ordinal), "运行期修改后的配置树应不同于原配置树");
        Equal(configV1, Fs.Tree(fx.ProfileConfig("Default")), "复制模式下 profile config 不应被链接自动改写");

        // 复制模式丢失修复：删除游戏复制目录后 RepairLinks 必须重建普通复制目录而非 junction。
        string profilePluginsTree = Fs.Tree(fx.ProfilePlugins("Default"));
        Directory.Delete(fx.GamePlugins, true);
        Check(!Directory.Exists(fx.GamePlugins), "模拟丢失后复制模式 game plugins 应不存在");
        Check(Links.Target(fx.GamePlugins) is null, "模拟丢失的 game plugins 路径不是 junction");
        int snapshotBeforeRepair = Vault.List(fx.L).Count;
        fx.M.RepairLinks();
        Check(fx.M.S.ForceCopy, "复制模式丢失修复后 ForceCopy 应保持 true");
        Equal("copy", fx.M.S.Mode ?? "", "复制模式丢失修复后 Mode");
        Check(Links.Target(fx.GamePlugins) is null, "复制模式丢失修复后 game plugins 仍应为普通目录");
        Equal(profilePluginsTree, Fs.Tree(fx.GamePlugins), "复制模式丢失修复后 game plugins 应恢复为 profile 组合副本");
        Check(File.Exists(Path.Combine(fx.GamePlugins, "Legacy.dll")), "复制模式丢失修复后 game plugins 应包含 Legacy.dll");
        Check(Vault.List(fx.L).Count > snapshotBeforeRepair, "修复链接前应创建存档快照");
        Equal(configV2, Fs.Tree(fx.GameConfig), "复制模式丢失修复不得改动 config");
        AssertInspectNoErrors(fx, "复制模式丢失修复后");

        int snapshotBeforeBack = Vault.List(fx.L).Count;
        fx.M.Configure(fx.Game, fx.Saves, false);
        Check(!fx.M.S.ForceCopy, "切回 junction 模式后 ForceCopy 应为 false");
        Equal("link", fx.M.S.Mode ?? "", "切回 junction 模式后 Mode");
        Equal("Default", fx.M.S.Active ?? "", "切回 junction 模式后 Active");
        AssertActivated(fx, "Default", "link", "切回 junction 模式后");
        Equal(configV2, Fs.Tree(fx.ProfileConfig("Default")), "复制模式运行期 config 应同步并保持到活动 profile");
        Equal("legacy-copy-runtime", File.ReadAllText(Path.Combine(fx.GameConfig, "legacy.cfg")), "切回 junction 模式后 legacy.cfg 应保持运行期内容");
        Equal("runtime=1", File.ReadAllText(Path.Combine(fx.GameConfig, "runtime.cfg")), "切回 junction 模式后 runtime.cfg 应保持");
        Check(File.Exists(Path.Combine(fx.ProfileConfig("Default"), "runtime.cfg")), "切回 junction 模式后 profile config 应含 runtime.cfg");
        Check(Vault.List(fx.L).Count > snapshotBeforeBack, "切回 junction 模式前应创建存档快照");
        AssertLockMatchesProfile(fx, "切回 junction 模式后");
        AssertSettingsPersisted(fx, "切回 junction 模式后");
        AssertInspectNoErrors(fx, "切回 junction 模式后");
    }

    private static void LinkRepairLayer(Fixture fx)
    {
        string configV2 = fx.ConfigV2;
        Check(configV2.Length == 64, "前置层应已保存 ConfigV2 摘要");
        string profileConfigTree = Fs.Tree(fx.ProfileConfig("Default"));
        Equal(configV2, profileConfigTree, "junction 模式下 profile config 应保持运行期配置");
        string pluginsTree = Fs.Tree(fx.ProfilePlugins("Default"));

        Links.Remove(fx.GamePlugins);
        Check(!Fs.Exists(fx.GamePlugins), "移除 plugins junction 后路径应不存在");
        Links.Remove(fx.GameConfig);
        Fs.Copy(fx.ProfileConfig("Default"), fx.GameConfig);
        Check(Links.Target(fx.GameConfig) is null, "替换后的 game config 应为普通目录");
        Check(!Links.Matches(fx.GameConfig, fx.ProfileConfig("Default")), "普通目录 copy 不应被当作 junction 匹配");

        int snapshotBefore = Vault.List(fx.L).Count;
        List<string> repairDirsBefore = ListDirs(Path.Combine(fx.Home, "backups", "repair"));

        fx.M.RepairLinks();

        Check(Links.Matches(fx.GamePlugins, fx.ProfilePlugins("Default")), "丢失修复后 game plugins 应精确指向活动 profile/plugins");
        Check(Links.Matches(fx.GameConfig, fx.ProfileConfig("Default")), "dir-to-link 修复后 game config 应精确指向活动 profile/config");
        Equal(pluginsTree, Fs.Tree(fx.ProfilePlugins("Default")), "修复后 profile/plugins 应保持不变");
        Equal(configV2, Fs.Tree(fx.ProfileConfig("Default")), "修复后 profile/config 应保持运行期配置");
        Equal(configV2, Fs.Tree(fx.ProfileConfig("Default")), "修复后活动 profile/config 内容应保持");
        Equal("legacy-copy-runtime", File.ReadAllText(Path.Combine(fx.GameConfig, "legacy.cfg")), "修复后 legacy.cfg 内容应保持");
        Check(Vault.List(fx.L).Count > snapshotBefore, "修复链接前应创建存档快照");
        Equal("link", fx.M.S.Mode ?? "", "修复后 Mode 应为 link");
        Check(!fx.M.S.ForceCopy, "修复后 ForceCopy 应为 false");

        List<string> repairDirsAfter = ListDirs(Path.Combine(fx.Home, "backups", "repair"));
        var newRepairDirs = repairDirsAfter
            .Where(d => !repairDirsBefore.Any(b => SamePath(b, d)))
            .ToList();
        Check(newRepairDirs.Count == 1, "dir-to-link 修复应创建唯一修复备份目录，实际 " + newRepairDirs.Count);
        string backedConfig = Path.Combine(newRepairDirs[0], "config");
        Check(Directory.Exists(backedConfig), "dir-to-link 修复应备份原普通 config 目录：" + backedConfig);
        Equal(configV2, Fs.Tree(backedConfig), "修复备份的 config 目录树应与原己方普通目录一致");

        AssertLockMatchesProfile(fx, "junction 丢失修复后");
        AssertInspectNoErrors(fx, "junction 丢失修复后");
    }

    private static void MultiplayerLayer(Fixture fx)
    {
        string activeName = fx.M.S.Active ?? "";
        Profile active = Profiles.Load(fx.L, activeName);
        string ourLock = Checks.Lock(active);
        string peerDir = fx.Peer;
        string good = Path.Combine(peerDir, "good.lock.json");
        string bad = Path.Combine(peerDir, "bad.lock.json");
        File.WriteAllText(good, ourLock, Utf8NoBom);
        File.WriteAllText(bad, "{\"mods\":[]}", Utf8NoBom);
        Check(Checks.SameLock(ourLock, File.ReadAllText(good)), "good.lock.json 应与活动配置 SameLock=true");
        Check(!Checks.SameLock(ourLock, File.ReadAllText(bad)), "bad.lock.json 应与活动配置 SameLock=false");

        string settingsHashBefore = Fs.Hash(fx.SettingsPath);
        Throws<InvalidOperationException>(
            () => fx.M.SetNetwork(true, bad),
            "对端错误锁必须拒绝开启联机模式",
            "不一致");
        Check(!fx.M.S.Multiplayer, "错锁被拒后 Multiplayer 应保持 false");
        Equal("", fx.M.S.PeerLock ?? "", "错锁被拒后 PeerLock 应保持空");
        Equal(settingsHashBefore, Fs.Hash(fx.SettingsPath), "拒绝联机错锁不得改写 settings.json");
        Settings disk0 = Fs.Read<Settings>(fx.SettingsPath);
        Check(!disk0.Multiplayer && string.IsNullOrEmpty(disk0.PeerLock), "错锁被拒后落盘设置应保持未开启联机");
        AssertInspectNoErrors(fx, "联机错锁被拒后");

        Throws<InvalidOperationException>(
            () => fx.M.SetNetwork(true, Path.Combine(peerDir, "missing.lock.json")),
            "对端 lock 文件缺失必须拒绝开启联机模式",
            "不存在");
        Check(!fx.M.S.Multiplayer, "缺失对端锁被拒后 Multiplayer 应保持 false");

        fx.M.SetNetwork(true, good);
        Check(fx.M.S.Multiplayer, "对端锁匹配时 SetNetwork(true) 应成功");
        CheckSamePath(good, fx.M.S.PeerLock, "联机开启后 PeerLock 应为对端锁路径");
        AssertSettingsPersisted(fx, "联机开启后");
        List<Finding> goodFindings = fx.M.Inspect();
        NoErrors(goodFindings, "联机锁匹配时 Manager.Inspect");
        Check(HasFinding(goodFindings, "multiplayer.lock", "ok"), "联机锁匹配时 Inspect 应给出 ok multiplayer.lock：" + DescribeFindings(goodFindings));

        Throws<InvalidOperationException>(
            () => fx.M.SetNetwork(true, bad),
            "已开启联机后切换到错误对端锁必须拒绝",
            "不一致");
        Check(fx.M.S.Multiplayer, "拒绝错误对端锁后 Multiplayer 应保持 true");
        CheckSamePath(good, fx.M.S.PeerLock, "拒绝错误对端锁后 PeerLock 应保持原正确路径");
        Settings disk1 = Fs.Read<Settings>(fx.SettingsPath);
        Check(disk1.Multiplayer && SamePath(good, disk1.PeerLock), "拒绝错误对端锁后落盘设置应保持原正确对端锁");

        string wrongLock = "{\"mods\":[{\"id\":\"wrong.mod\",\"version\":\"9.9.9\",\"sha256\":\"" + new string('0', 64) + "\"}]}";
        File.WriteAllText(good, wrongLock, Utf8NoBom);
        List<Finding> driftFindings = fx.M.Inspect();
        Check(HasFinding(driftFindings, "multiplayer.lock", "error"), "对端锁内容漂移时 Inspect 应报 error multiplayer.lock：" + DescribeFindings(driftFindings));
        File.WriteAllText(good, ourLock, Utf8NoBom);
        AssertInspectNoErrors(fx, "对端锁恢复一致后");

        fx.M.SetNetwork(false, "");
        Check(!fx.M.S.Multiplayer, "关闭联机后 Multiplayer 应为 false");
        Equal("", fx.M.S.PeerLock ?? "", "关闭联机后 PeerLock 应为空");
        AssertSettingsPersisted(fx, "关闭联机后");
        AssertInspectNoErrors(fx, "关闭联机后");
    }

    private static void FaultRecoveryLayer(Fixture fx)
    {
        Equal("Default", fx.M.S.Active ?? "", "故障恢复前 Active 应为 Default");
        Equal("link", fx.M.S.Mode ?? "", "故障恢复前 Mode 应为 link");
        Check(fx.M.S.Managed && !fx.M.S.ForceCopy, "故障恢复前应处于托管 junction 模式");

        // With isolated config the staged tree can now equal the original. Give the
        // original a valid, distinct representation so recovery needs its archive.
        File.AppendAllText(Path.Combine(fx.ProfileDir("Alternate"), "profile.json"), "\n");
        string altTreeBefore = Fs.Tree(fx.ProfileDir("Alternate"));
        string defaultTreeBefore = Fs.Tree(fx.ProfileDir("Default"));
        string settingsHashBefore = Fs.Hash(fx.SettingsPath);
        string activationDir = Path.Combine(fx.Home, "backups", "activation");
        HashSet<string> workBefore = new(
            ListDirs(activationDir).Select(d => Path.GetFileName(d) ?? ""), StringComparer.OrdinalIgnoreCase);
        string holdRoot = Path.Combine(fx.UniqueRoot, "fault-hold");
        Directory.CreateDirectory(holdRoot);
        string holdOldProfile = Path.Combine(holdRoot, "old-profile");
        string heldWorkDir = "";
        string observedPhase = "";

        fx.M.Fault = phase =>
        {
            if (!string.Equals(phase, "after-plugins", StringComparison.Ordinal)) return;
            observedPhase = phase;
            string? newWork = null;
            foreach (string dir in ListDirs(activationDir))
            {
                string name = Path.GetFileName(dir) ?? "";
                if (workBefore.Contains(name)) continue;
                if (newWork != null)
                    throw new InvalidOperationException("Fault handler 发现多个新建激活工作目录：" + newWork + " / " + dir);
                newWork = dir;
            }
            if (newWork == null)
                throw new InvalidOperationException("Fault handler 未找到新建的激活事务工作目录");
            string oldProfilePath = Path.Combine(newWork, "old-profile");
            if (!Directory.Exists(oldProfilePath))
                throw new InvalidOperationException("Fault handler 未找到旧配置归档：" + oldProfilePath);
            if (Directory.Exists(holdOldProfile) || Fs.Exists(holdOldProfile))
                throw new InvalidOperationException("故障暂存路径已存在：" + holdOldProfile);
            Directory.Move(oldProfilePath, holdOldProfile);
            heldWorkDir = newWork;
            throw new InvalidOperationException("Injected failure after-plugins (recovery)");
        };

        InvalidOperationException failure = null!;
        try
        {
            failure = Throws<InvalidOperationException>(
                () => fx.M.Switch("Alternate"),
                "after-plugins 故障导致回滚不完整时应抛出可执行 Recover 的异常",
                "回滚未完成");
        }
        finally
        {
            fx.M.Fault = null;
        }

        Check(string.Equals(observedPhase, "after-plugins", StringComparison.Ordinal), "故障注入钩子应收到 after-plugins，实际“" + observedPhase + "”");
        CheckContains(failure.Message, "旧配置档案归档缺失", "回滚不完整异常应指明旧配置档案归档缺失");
        string logPath = Path.Combine(fx.Home, "backups", "activation.txn.json");
        Check(File.Exists(logPath), "回滚不完整时应保留 activation.txn.json 供 Recover 使用");
        Check(heldWorkDir.Length > 0 && Directory.Exists(heldWorkDir), "应记录到新建的激活事务工作目录");
        Check(Directory.Exists(holdOldProfile), "故障处理器应已暂存旧 Alternate 配置归档");
        Check(!Directory.Exists(Path.Combine(heldWorkDir, "old-profile")), "原 old-profile 路径应已被暂存移走");
        Equal(settingsHashBefore, Fs.Hash(fx.SettingsPath), "回滚不完整且设置未发布时 settings.json 不应变化");
        Settings disk = Fs.Read<Settings>(fx.SettingsPath);
        Check(
            disk.Managed && !disk.ForceCopy && string.Equals(disk.Active ?? "", "Default", StringComparison.Ordinal)
            && string.Equals(disk.Previous ?? "", "Alternate", StringComparison.Ordinal)
            && string.Equals(disk.Mode ?? "", "link", StringComparison.Ordinal),
            "回滚不完整后落盘设置应保持 Default/Alternate/link");
        Equal("Default", fx.M.S.Active ?? "", "失败后内存 Active 应恢复为 Default");

        List<Finding> pendingFindings = fx.M.Inspect();
        Check(HasFinding(pendingFindings, "activation.pending", "error"), "未完成激活日志应被 Inspect 报为 error activation.pending：" + DescribeFindings(pendingFindings));

        Directory.Move(holdOldProfile, Path.Combine(heldWorkDir, "old-profile"));
        fx.M.Recover();

        Check(!File.Exists(logPath) && !Fs.Exists(logPath), "Recover 成功后应清除 activation.txn.json");
        Check(fx.M.S.Managed && !fx.M.S.ForceCopy, "Recover 后仍应处于托管 junction 模式");
        Equal("Default", fx.M.S.Active ?? "", "Recover 后 Active");
        Equal("Alternate", fx.M.S.Previous ?? "", "Recover 后 Previous");
        Equal("link", fx.M.S.Mode ?? "", "Recover 后 Mode");
        Equal(altTreeBefore, Fs.Tree(fx.ProfileDir("Alternate")), "Recover 应把 Alternate 配置目录恢复到故障前状态");
        Equal(defaultTreeBefore, Fs.Tree(fx.ProfileDir("Default")), "Recover 后 Default 配置目录应保持不变");
        AssertActivated(fx, "Default", "link", "Recover 后");
        Equal(settingsHashBefore, Fs.Hash(fx.SettingsPath), "Recover 后设置应保持故障前内容");
        AssertLockMatchesProfile(fx, "Recover 后");
        AssertInspectNoErrors(fx, "Recover 后");

        fx.M.Switch("Alternate");
        Equal("Alternate", fx.M.S.Active ?? "", "恢复后正常切换到 Alternate 的 Active");
        Equal("Default", fx.M.S.Previous ?? "", "恢复后正常切换到 Alternate 的 Previous");
        AssertActivated(fx, "Alternate", "link", "恢复后正常切换到 Alternate");
        Check(File.Exists(Path.Combine(fx.GamePlugins, "Beta.dll")), "恢复后切换到 Alternate 应包含 Beta.dll");
        Check(!File.Exists(Path.Combine(fx.GamePlugins, "Legacy.dll")), "恢复后切换到 Alternate 不应包含 Legacy.dll");
        AssertInspectNoErrors(fx, "恢复后正常切换到 Alternate");

        fx.M.Switch("Default");
        Equal("Default", fx.M.S.Active ?? "", "恢复后切回 Default 的 Active");
        Equal("Alternate", fx.M.S.Previous ?? "", "恢复后切回 Default 的 Previous");
        AssertActivated(fx, "Default", "link", "恢复后切回 Default");
        Check(File.Exists(Path.Combine(fx.GamePlugins, "Legacy.dll")), "恢复后切回 Default 应包含 Legacy.dll");
        AssertLockMatchesProfile(fx, "恢复后切回 Default");
        AssertInspectNoErrors(fx, "恢复后切回 Default");
    }

    private static void BaselineRepairLayer(Fixture fx)
    {
        string activeName = fx.M.S.Active ?? "Default";
        string trustedWinhttp = Path.Combine(fx.Trusted, "winhttp.dll");
        string trustedDoorstop = Path.Combine(fx.Trusted, "doorstop_config.ini");
        string trustedCore = Path.Combine(fx.Trusted, "BepInEx", "core");
        string gameWinhttp = Path.Combine(fx.Game, "winhttp.dll");
        string gameDoorstop = Path.Combine(fx.Game, "doorstop_config.ini");
        string gameCore = fx.GameCore;
        string pluginsProfileTree = Fs.Tree(fx.ProfilePlugins(activeName));
        string configProfileTree = Fs.Tree(fx.ProfileConfig(activeName));

        File.WriteAllText(gameWinhttp, "corrupted-winhttp", Utf8NoBom);
        File.Delete(Path.Combine(gameCore, "0Harmony.dll"));
        List<Finding> brokenBase = Doctor.Baseline(fx.Game);
        Check(brokenBase.Any(f => string.Equals(f.Level ?? "", "error", StringComparison.OrdinalIgnoreCase)), "破坏基线后 Doctor.Baseline 应报告错误：" + DescribeFindings(brokenBase));
        List<Finding> brokenInspect = fx.M.Inspect();
        Check(brokenInspect.Any(f => string.Equals(f.Level ?? "", "error", StringComparison.OrdinalIgnoreCase)), "破坏基线后 Manager.Inspect 应报告错误：" + DescribeFindings(brokenInspect));

        int snapshotsBefore = Vault.List(fx.L).Count;
        List<string> doctorBackupsBefore = ListDirs(Path.Combine(fx.Home, "backups", "doctor"));

        fx.M.RepairBase(fx.Trusted);

        List<Finding> repairedBase = Doctor.Baseline(fx.Game);
        NoErrors(repairedBase, "RepairBase 后游戏基线");
        Equal(Fs.Hash(trustedWinhttp), Fs.Hash(gameWinhttp), "RepairBase 后 winhttp.dll 应恢复为可信基线内容");
        Equal(Fs.Hash(trustedDoorstop), Fs.Hash(gameDoorstop), "RepairBase 后 doorstop_config.ini 应恢复为可信基线内容");
        Equal(Fs.Tree(trustedCore), Fs.Tree(gameCore), "RepairBase 后 BepInEx/core 应等于可信基线 core");
        Check(File.Exists(Path.Combine(gameCore, "0Harmony.dll")), "RepairBase 后应恢复 BepInEx/core/0Harmony.dll");
        Check(File.Exists(Path.Combine(gameCore, "BepInEx.dll")), "RepairBase 后应恢复 BepInEx/core/BepInEx.dll");

        List<Snapshot> snapshotsAfter = Vault.List(fx.L);
        Check(snapshotsAfter.Count == snapshotsBefore + 1, "RepairBase 前应新增 1 个“基线修复前”快照，实际新增 " + (snapshotsAfter.Count - snapshotsBefore));
        Check(snapshotsAfter.Any(s => string.Equals(s.Reason, "基线修复前", StringComparison.Ordinal)), "RepairBase 前应创建原因为“基线修复前”的快照");

        List<string> doctorBackupsAfter = ListDirs(Path.Combine(fx.Home, "backups", "doctor"));
        var newDoctorBackups = doctorBackupsAfter
            .Where(d => !doctorBackupsBefore.Any(b => SamePath(b, d)))
            .ToList();
        Check(newDoctorBackups.Count == 1, "RepairBase 应创建唯一 doctor 备份目录，实际 " + newDoctorBackups.Count);
        string backupDir = newDoctorBackups[0];
        Check(File.Exists(Path.Combine(backupDir, "winhttp.dll")), "doctor 备份应保留原 winhttp.dll：" + backupDir);
        Equal("corrupted-winhttp", File.ReadAllText(Path.Combine(backupDir, "winhttp.dll")), "doctor 备份的 winhttp.dll 应为修复前内容");
        Check(Directory.Exists(Path.Combine(backupDir, "core")), "doctor 备份应保留原 BepInEx/core 目录");
        Check(File.Exists(Path.Combine(backupDir, "doorstop_config.ini")), "doctor 备份应保留原 doorstop_config.ini 文件");
        Equal(DoorstopText(), File.ReadAllText(Path.Combine(backupDir, "doorstop_config.ini")), "doctor 备份的 doorstop_config.ini 应为修复前内容");

        Equal(pluginsProfileTree, Fs.Tree(fx.ProfilePlugins(activeName)), "RepairBase 不得改动活动 profile plugins");
        Equal(configProfileTree, Fs.Tree(fx.ProfileConfig(activeName)), "RepairBase 不得改动活动 profile config");
        AssertActivated(fx, activeName, "link", "RepairBase 后");
        Equal("legacy-copy-runtime", File.ReadAllText(Path.Combine(fx.GameConfig, "legacy.cfg")), "RepairBase 后运行期配置应保持");
        AssertLockMatchesProfile(fx, "RepairBase 后");
        AssertInspectNoErrors(fx, "RepairBase 后");
    }

    private static void FinalPersistenceLayer(Fixture fx)
    {
        AssertSettingsPersisted(fx, "最终状态");
        Manager reloaded = new Manager(fx.Home);
        Check(reloaded.S.Managed, "重新加载 Manager 后 Managed 应保持 true");
        Equal("Default", reloaded.S.Active ?? "", "重新加载 Manager 后 Active");
        Equal("Alternate", reloaded.S.Previous ?? "", "重新加载 Manager 后 Previous");
        Equal("link", reloaded.S.Mode ?? "", "重新加载 Manager 后 Mode");
        Check(!reloaded.S.ForceCopy, "重新加载 Manager 后 ForceCopy 应为 false");
        Check(!reloaded.S.Multiplayer, "重新加载 Manager 后 Multiplayer 应为 false");
        CheckSamePath(fx.Game, reloaded.S.Game, "重新加载 Manager 后 Game");
        CheckSamePath(fx.Saves, reloaded.S.Saves, "重新加载 Manager 后 Saves");
        Profile? current = reloaded.Current();
        Check(current != null && string.Equals(current.Name, "Default", StringComparison.Ordinal), "重新加载 Manager 后 Current() 应为 Default");
        Check(current != null && current.Mods.Count == 1 && FindMod(current, "legacy.local") != null, "重新加载 Manager 后 Default 应保持 legacy 单模组组合");
        Check(Links.Matches(fx.GamePlugins, fx.ProfilePlugins("Default")), "最终 game plugins junction 应指向 Default");
        Check(Links.Matches(fx.GameConfig, fx.ProfileConfig("Default")), "最终 game config junction 应指向 Default");

        string logPath = Path.Combine(fx.Home, "logs", "dmm.log");
        Check(File.Exists(logPath), "管理器应写入 logs/dmm.log：" + logPath);
        string logText = File.ReadAllText(logPath);
        Check(logText.Length > 0, "logs/dmm.log 不应为空");
        CheckContains(logText, "activation", "日志应记录激活事务");
        CheckContains(logText, "基线修复完成", "日志应记录基线修复完成");
    }
}
