using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Dmm;

public static class Doctor
{
    public static string DetectGame()
    {
        var candidates = new List<string>();
        var seenCandidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddCandidate(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            string full;
            try { full = Path.GetFullPath(Unquote(path.Trim())); }
            catch { return; }
            if (seenCandidates.Add(full)) candidates.Add(full);
        }

        var steamRoots = new List<string>();
        var seenRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddSteamRoot(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return;
            string cleaned = Unquote(raw.Trim()).Replace('/', '\\');
            if (string.IsNullOrWhiteSpace(cleaned)) return;
            string full;
            try { full = Path.GetFullPath(cleaned); }
            catch { return; }
            if (!Path.IsPathFullyQualified(full)) return;
            if (seenRoots.Add(full) && Directory.Exists(full)) steamRoots.Add(full);
        }

        AddSteamRoot(ReadRegistryValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath"));
        AddSteamRoot(ReadRegistryValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath"));
        AddSteamRoot(ReadRegistryValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Valve\Steam", "InstallPath"));

        string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (!string.IsNullOrWhiteSpace(pf86)) AddSteamRoot(Path.Combine(pf86, "Steam"));
        if (!string.IsNullOrWhiteSpace(pf)) AddSteamRoot(Path.Combine(pf, "Steam"));

        foreach (string root in steamRoots)
            AddCandidate(Path.Combine(root, "steamapps", "common", "Darkwood"));

        foreach (string root in steamRoots)
        {
            foreach (string library in ReadSteamLibraries(root))
                AddCandidate(Path.Combine(library, "steamapps", "common", "Darkwood"));
        }

        if (!string.IsNullOrWhiteSpace(pf86))
            AddCandidate(Path.Combine(pf86, "Steam", "steamapps", "common", "Darkwood"));
        if (!string.IsNullOrWhiteSpace(pf))
            AddCandidate(Path.Combine(pf, "Steam", "steamapps", "common", "Darkwood"));

        try
        {
            foreach (DriveInfo drive in DriveInfo.GetDrives())
            {
                try
                {
                    if (drive.DriveType != DriveType.Fixed) continue;
                    string root = drive.RootDirectory.FullName;
                    AddCandidate(Path.Combine(root, "SteamLibrary", "steamapps", "common", "Darkwood"));
                    AddCandidate(Path.Combine(root, "Steam", "steamapps", "common", "Darkwood"));
                    AddCandidate(Path.Combine(root, "Games", "SteamLibrary", "steamapps", "common", "Darkwood"));
                }
                catch { }
            }
        }
        catch { }

        foreach (string candidate in candidates)
        {
            try
            {
                if (Directory.Exists(candidate) && File.Exists(Path.Combine(candidate, "Darkwood.exe")))
                    return candidate;
            }
            catch { }
        }

        throw new InvalidOperationException("未检测到 Darkwood 游戏目录；请确认 Steam 游戏已安装，或手动指定游戏路径。");
    }

    public static string DetectSaves()
    {
        string home = Environment.GetEnvironmentVariable("USERPROFILE") ?? "";
        if (string.IsNullOrWhiteSpace(home))
            home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(home))
            throw new InvalidOperationException("无法确定当前用户目录，不能推测存档路径。");
        return Path.GetFullPath(Path.Combine(home, "AppData", "LocalLow", "Acid Wizard Studio", "DARKWOOD"));
    }

    public static bool Running(string game)
    {
        _ = game;
        Process[] processes;
        try
        {
            processes = Process.GetProcessesByName("Darkwood");
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("无法检测 Darkwood 进程状态：" + ex.Message, ex);
        }

        try
        {
            return processes.Length > 0;
        }
        finally
        {
            foreach (Process process in processes)
            {
                try { process.Dispose(); }
                catch { }
            }
        }
    }

    public static List<Finding> Baseline(string game)
    {
        string root = RequireAbsolutePath(game, "游戏目录");
        Fs.Guard(root);
        if (!Directory.Exists(root))
        {
            return new List<Finding>
            {
                new Finding("error", "base.game", "游戏目录不存在：" + root)
            };
        }
        return EvaluateBaseline(root, requireExe: true, requireRelativeTarget: false);
    }

    public static List<Finding> Inspect(Layout l, Settings s, Profile? p)
    {
        if (l == null) throw new InvalidOperationException("Layout 不能为空。");
        if (s == null) throw new InvalidOperationException("Settings 不能为空。");

        var findings = new List<Finding>();
        string gameRaw = s.Game ?? "";
        string game = "";
        bool gameOk = false;

        if (string.IsNullOrWhiteSpace(gameRaw))
        {
            findings.Add(new Finding("error", "game.path", "未设置游戏目录。"));
        }
        else if (!Path.IsPathFullyQualified(gameRaw))
        {
            findings.Add(new Finding("error", "game.path", "游戏目录必须是绝对路径。"));
        }
        else
        {
            try
            {
                game = Path.GetFullPath(gameRaw);
                Fs.Guard(game);
                if (Directory.Exists(game)) gameOk = true;
                else findings.Add(new Finding("error", "game.missing", "游戏目录不存在：" + game));
            }
            catch (Exception ex)
            {
                findings.Add(new Finding("error", "game.path", "游戏目录无效：" + ex.Message));
            }
        }

        try
        {
            if (Running(gameRaw))
                findings.Add(new Finding("error", "game.running", "Darkwood 进程正在运行（保守锁），请先关闭游戏。"));
            else
                findings.Add(new Finding("ok", "game.running", "Darkwood 进程未运行。"));
        }
        catch (Exception ex)
        {
            findings.Add(new Finding("error", "game.running", "无法检测游戏进程状态：" + ex.Message));
        }

        string mode = s.Mode ?? "";
        bool linkMode = string.Equals(mode, "link", StringComparison.OrdinalIgnoreCase);
        bool copyMode = string.Equals(mode, "copy", StringComparison.OrdinalIgnoreCase);
        bool modeValid = linkMode || copyMode;

        bool activeProfileOk = false;
        if (!s.Managed)
        {
            findings.Add(new Finding("error", "managed.unmanaged", "游戏尚未接管（Managed=false），已阻断写操作。"));
        }
        else
        {
            string active = s.Active ?? "";
            if (string.IsNullOrWhiteSpace(active))
            {
                findings.Add(new Finding("error", "managed.active", "已接管但未设置活动配置（Active 为空）。"));
            }
            else
            {
                try
                {
                    string profileDir = l.ProfileDir(active);
                    if (Directory.Exists(profileDir))
                    {
                        activeProfileOk = true;
                        findings.Add(new Finding("ok", "managed.active", "活动配置目录存在：" + active + "。"));
                    }
                    else
                    {
                        findings.Add(new Finding("error", "managed.active", "活动配置目录不存在：" + active + "。"));
                    }
                }
                catch (Exception ex)
                {
                    findings.Add(new Finding("error", "managed.active", "活动配置名称无效：" + ex.Message));
                }
            }

            if (p == null)
            {
                findings.Add(new Finding("error", "managed.profile", "无法加载活动配置，已阻断检查。"));
            }
            else if (activeProfileOk && !string.Equals(p.Name, active, StringComparison.OrdinalIgnoreCase))
            {
                findings.Add(new Finding("error", "managed.profile", "传入的配置名称与 Active 不一致（Active=" + active + "，Profile=" + p.Name + "）。"));
            }

            if (modeValid)
            {
                findings.Add(new Finding("ok", "managed.mode", "已接管模式为 " + (linkMode ? "link" : "copy") + "。"));
            }
            else if (string.IsNullOrWhiteSpace(mode))
            {
                findings.Add(new Finding("error", "managed.mode",
                    "已接管但模式为空（Mode 为空或空白）；仅支持 link（活动配置的 NTFS junction）或 copy（无重解析点的普通复制目录）。请使用安全修复或重新配置恢复模式，保留无法确认归属的内容，不要手动改动用户文件。"));
            }
            else
            {
                findings.Add(new Finding("error", "managed.mode",
                    "已接管但模式未知（Mode=" + mode + "）；仅支持 link（活动配置的 NTFS junction）或 copy（无重解析点的普通复制目录）。请使用安全修复或重新配置恢复模式，保留无法确认归属的内容，不要手动改动用户文件。"));
            }
        }

        string driftPluginsDir = "";
        if (gameOk)
        {
            try
            {
                if (GameOverhaul.Detect(game) == "RN-1.1g")
                    findings.Add(new Finding("ok", "game.rn", "重现的噩梦 1.1g 已识别。联机双方须安装相同版本。 Reoccurring Nightmare 1.1g must match on both sides."));
            }
            catch (Exception ex)
            {
                findings.Add(new Finding("error", "game.content", ex.Message));
            }

            string bepInExDir = Path.Combine(game, "BepInEx");
            try { Fs.Guard(bepInExDir); }
            catch (Exception ex)
            {
                findings.Add(new Finding("error", "managed.bepinex", "BepInEx 目录包含重解析点或无效：" + ex.Message));
            }

            if (s.Managed && activeProfileOk)
            {
                string profileDir = "";
                try { profileDir = l.ProfileDir(s.Active ?? ""); }
                catch { profileDir = ""; }

                if (profileDir.Length > 0)
                {
                    const string safeRepair = "请使用安全修复（RepairLinks）处理：保留无法确认归属的内容，不删除或覆盖用户文件；修复前不要手动改动该目录。";
                    foreach (string kind in new[] { "plugins", "config" })
                    {
                        string expectedProfileSub = Path.Combine(profileDir, kind);
                        string targetSub = Path.Combine(game, "BepInEx", kind);
                        string modeNote = linkMode
                            ? "模式 link 必须是指向活动配置 " + s.Active + " 的 " + kind + " 目录的本地 NTFS junction"
                            : copyMode
                                ? "模式 copy 仅接受不含重解析点的普通目录"
                                : "模式为空或未知，无法确认允许的目录形态";

                        if (Directory.Exists(expectedProfileSub))
                            findings.Add(new Finding("ok", "managed.profile." + kind, "活动配置的 " + kind + " 目录存在。"));
                        else
                            findings.Add(new Finding("error", "managed.profile." + kind,
                                "活动配置缺少 " + kind + " 目录：" + expectedProfileSub + "。" + safeRepair));

                        if (!Fs.Exists(targetSub))
                        {
                            findings.Add(new Finding("error", "managed." + kind,
                                "BepInEx/" + kind + " 不存在或链接已损坏（" + modeNote + "）。" + safeRepair));
                            continue;
                        }

                        string? linkTarget = null;
                        bool targetCheckFailed = false;
                        try { linkTarget = Links.Target(targetSub); }
                        catch (Exception ex)
                        {
                            targetCheckFailed = true;
                            findings.Add(new Finding("error", "managed." + kind + ".link",
                                "BepInEx/" + kind + " 是未知或不可接受的重解析点（" + modeNote + "）：" + ex.Message + "。" + safeRepair));
                        }

                        if (targetCheckFailed)
                        {
                            if (kind == "plugins" && Directory.Exists(targetSub)) driftPluginsDir = targetSub;
                            continue;
                        }

                        if (linkTarget != null)
                        {
                            if (linkMode)
                            {
                                bool matches = false;
                                string matchError = "";
                                try { matches = Links.Matches(targetSub, expectedProfileSub); }
                                catch (Exception ex) { matchError = ex.Message; }

                                bool linkUsable = false;
                                string linkCheckError = "";
                                try
                                {
                                    linkUsable = Directory.Exists(targetSub);
                                    if (!linkUsable) linkCheckError = "链接目标不存在（悬挂链接）";
                                }
                                catch (Exception ex)
                                {
                                    linkCheckError = ex.Message;
                                }

                                if (matches && linkUsable)
                                {
                                    findings.Add(new Finding("ok", "managed." + kind + ".link", "BepInEx/" + kind + " 精确指向活动配置 " + s.Active + " 的 " + kind + " 目录。"));
                                    if (kind == "plugins") driftPluginsDir = expectedProfileSub;
                                }
                                else if (matches)
                                {
                                    string detail = linkCheckError.Length > 0 ? linkCheckError : "链接目标不可用";
                                    findings.Add(new Finding("error", "managed." + kind + ".link",
                                        "BepInEx/" + kind + " 是悬挂链接（" + detail + "），未能指向可用的活动配置 " + s.Active + " 的 " + kind + " 目录。" + safeRepair + "（指向：" + linkTarget + "）"));
                                }
                                else
                                {
                                    string detail = matchError.Length > 0 ? matchError : "目标不匹配";
                                    if (!linkUsable)
                                        detail += "；" + (linkCheckError.Length > 0 ? linkCheckError : "链接目标不存在（悬挂链接）");
                                    findings.Add(new Finding("error", "managed." + kind + ".link",
                                        "BepInEx/" + kind + " 未精确指向活动配置 " + s.Active + " 的 " + kind + " 目录（" + detail + "）。" + safeRepair + "（当前指向：" + linkTarget + "）"));
                                }
                            }
                            else if (copyMode)
                            {
                                string matchText;
                                try
                                {
                                    matchText = Links.Matches(targetSub, expectedProfileSub)
                                        ? "精确指向活动配置 " + s.Active + " 的 " + kind + " 目录"
                                        : "未指向活动配置 " + s.Active + " 的 " + kind + " 目录";
                                }
                                catch (Exception ex)
                                {
                                    matchText = "链接校验失败：" + ex.Message;
                                }
                                findings.Add(new Finding("error", "managed." + kind + ".copy",
                                    "BepInEx/" + kind + " 是 junction/重解析点（" + matchText + "），但" + modeNote + "。" + safeRepair));
                            }
                            else
                            {
                                findings.Add(new Finding("error", "managed." + kind + ".mode",
                                    "BepInEx/" + kind + " 是 junction/重解析点（当前指向：" + linkTarget + "），但" + modeNote + "。" + safeRepair));
                            }
                        }
                        else if (Directory.Exists(targetSub))
                        {
                            bool guardOk = true;
                            string guardError = "";
                            try { Fs.Guard(targetSub); }
                            catch (Exception ex)
                            {
                                guardOk = false;
                                guardError = ex.Message;
                            }

                            if (!guardOk)
                            {
                                findings.Add(new Finding("error", "managed." + kind + ".shape",
                                    "BepInEx/" + kind + " 路径包含重解析点或无效（" + modeNote + "）：" + guardError + "。" + safeRepair));
                            }
                            else if (linkMode)
                            {
                                findings.Add(new Finding("error", "managed." + kind + ".link",
                                    "BepInEx/" + kind + " 是普通目录而不是 junction，但" + modeNote + "。" + safeRepair));
                            }
                            else if (copyMode)
                            {
                                findings.Add(new Finding("ok", "managed." + kind + ".copy", "BepInEx/" + kind + " 为普通复制目录（无重解析点）。"));
                                if (kind == "plugins") driftPluginsDir = targetSub;
                            }
                            else
                            {
                                findings.Add(new Finding("error", "managed." + kind + ".mode",
                                    "BepInEx/" + kind + " 是普通目录，但" + modeNote + "。" + safeRepair));
                            }
                        }
                        else if (File.Exists(targetSub))
                        {
                            findings.Add(new Finding("error", "managed." + kind + ".shape",
                                "BepInEx/" + kind + " 是文件而不是目录（" + modeNote + "）。" + safeRepair));
                        }
                        else
                        {
                            findings.Add(new Finding("error", "managed." + kind,
                                "BepInEx/" + kind + " 不存在或链接已损坏（" + modeNote + "）。" + safeRepair));
                        }
                    }
                }
            }

            if (driftPluginsDir.Length == 0)
            {
                string fallbackPlugins = Path.Combine(game, "BepInEx", "plugins");
                if (Directory.Exists(fallbackPlugins)) driftPluginsDir = fallbackPlugins;
            }
        }

        if (p != null)
        {
            try
            {
                List<Finding> validate = Checks.Validate(l, p);
                if (validate != null) findings.AddRange(validate);
            }
            catch (Exception ex)
            {
                findings.Add(new Finding("error", "profile.validate", "配置校验失败：" + ex.Message));
            }
        }

        if (p != null)
        {
            if (!gameOk)
            {
                findings.Add(new Finding("error", "plugins.missing", "游戏目录无效，无法执行 Drift 对比。"));
            }
            else if (driftPluginsDir.Length == 0)
            {
                findings.Add(new Finding("error", "plugins.missing", "插件目录不存在，无法执行 Drift 对比。"));
            }
            else
            {
                try
                {
                    List<Finding> drift = Checks.Drift(l, p, driftPluginsDir, s.Managed);
                    if (drift != null) findings.AddRange(drift);
                }
                catch (Exception ex)
                {
                    findings.Add(new Finding("error", "plugins.drift", "插件目录 Drift 对比失败：" + ex.Message));
                }
            }
        }

        if (s.Multiplayer)
        {
            string peer = s.PeerLock ?? "";
            if (string.IsNullOrWhiteSpace(peer))
            {
                findings.Add(new Finding("error", "multiplayer.peerlock", "多人模式未设置 PeerLock 文件路径。"));
            }
            else if (!Path.IsPathFullyQualified(peer))
            {
                findings.Add(new Finding("error", "multiplayer.peerlock", "PeerLock 必须是绝对路径。"));
            }
            else
            {
                bool readOk = false;
                string peerText = "";
                try
                {
                    string peerFull = Path.GetFullPath(peer);
                    Fs.Guard(peerFull);
                    if (!File.Exists(peerFull))
                    {
                        findings.Add(new Finding("error", "multiplayer.peerlock", "PeerLock 文件缺失：" + peerFull));
                    }
                    else
                    {
                        peerText = File.ReadAllText(peerFull);
                        readOk = true;
                    }
                }
                catch (Exception ex)
                {
                    findings.Add(new Finding("error", "multiplayer.peerlock", "无法读取 PeerLock 文件：" + ex.Message));
                }

                if (readOk)
                {
                    if (p == null)
                    {
                        findings.Add(new Finding("error", "multiplayer.lock", "缺少活动配置，无法比对多人锁（SameLock=false）。"));
                    }
                    else
                    {
                        try
                        {
                            string ours = Checks.Lock(p);
                            if (Checks.SameLock(ours, peerText))
                                findings.Add(new Finding("ok", "multiplayer.lock", "多人锁一致。"));
                            else
                                findings.Add(new Finding("error", "multiplayer.lock", "多人锁不一致（SameLock=false），已阻断。"));
                        }
                        catch (Exception ex)
                        {
                            findings.Add(new Finding("error", "multiplayer.lock", "多人锁校验失败：" + ex.Message));
                        }
                    }
                }
            }
        }

        return findings;
    }

    public static void RepairBase(Layout l, string game, string trustedRoot)
    {
        if (l == null) throw new InvalidOperationException("Layout 不能为空。");

        string gameRoot = RequireAbsoluteExistingDirectory(game, "游戏目录");
        string trusted = RequireAbsoluteExistingDirectory(trustedRoot, "可信基线目录");

        if (string.Equals(Path.TrimEndingDirectorySeparator(gameRoot), Path.TrimEndingDirectorySeparator(trusted), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("可信基线目录不能与游戏目录相同。");
        Fs.Separate(gameRoot, trusted);
        Fs.Guard(gameRoot);
        Fs.Guard(trusted);

        if (Running(gameRoot))
            throw new InvalidOperationException("Darkwood 进程正在运行（保守锁），无法修复基线。");

        string trustedWinhttp = Path.Combine(trusted, "winhttp.dll");
        string trustedDoorstop = Path.Combine(trusted, "doorstop_config.ini");
        string trustedCoreDir = Path.Combine(trusted, "BepInEx", "core");
        Fs.Guard(trustedWinhttp);
        Fs.Guard(trustedDoorstop);
        Fs.Guard(trustedCoreDir);
        Fs.Guard(Path.Combine(trustedCoreDir, "BepInEx.dll"));
        Fs.Guard(Path.Combine(trustedCoreDir, "BepInEx.Preloader.dll"));
        Fs.Guard(Path.Combine(trustedCoreDir, "0Harmony.dll"));

        List<Finding> trustedFindings = EvaluateBaseline(trusted, requireExe: false, requireRelativeTarget: true);
        List<Finding> trustedErrors = trustedFindings.Where(f => f.Level == "error").ToList();
        if (trustedErrors.Count > 0)
            throw new InvalidOperationException("可信基线目录校验失败：" + string.Join("；", trustedErrors.Select(f => f.Message)));

        if (!File.Exists(trustedWinhttp) || !File.Exists(trustedDoorstop) || !Directory.Exists(trustedCoreDir))
            throw new InvalidOperationException("可信基线目录不完整，必须包含 winhttp.dll、doorstop_config.ini 与 BepInEx/core。");

        string targetWinhttp = Path.Combine(gameRoot, "winhttp.dll");
        string targetDoorstop = Path.Combine(gameRoot, "doorstop_config.ini");
        string bepInExDir = Path.Combine(gameRoot, "BepInEx");
        string targetCore = Path.Combine(bepInExDir, "core");

        Fs.Guard(targetWinhttp);
        Fs.Guard(targetDoorstop);
        Fs.Guard(bepInExDir);
        Fs.Guard(targetCore);

        if (Directory.Exists(targetWinhttp))
            throw new InvalidOperationException("winhttp.dll 路径是目录，无法修复。");
        if (Directory.Exists(targetDoorstop))
            throw new InvalidOperationException("doorstop_config.ini 路径是目录，无法修复。");
        if (File.Exists(bepInExDir))
            throw new InvalidOperationException("BepInEx 路径是文件，无法修复。");
        if (File.Exists(targetCore))
            throw new InvalidOperationException("BepInEx/core 路径是文件，无法修复。");

        Fs.Guard(l.Root);
        Fs.Guard(l.Backups);

        string id = l.NewId();
        string backupDir = Path.Combine(l.Backups, "doctor", id);
        string stageDir = Path.Combine(gameRoot, ".dmm-repair-" + id);

        if (Fs.Exists(backupDir))
            throw new InvalidOperationException("备份目录已存在：" + backupDir);
        if (Fs.Exists(stageDir))
            throw new InvalidOperationException("暂存目录已存在：" + stageDir);

        if (!SameVolume(stageDir, targetWinhttp) || !SameVolume(stageDir, targetDoorstop) || !SameVolume(stageDir, targetCore))
            throw new InvalidOperationException("暂存目录必须与游戏目标位于同一卷。");

        bool hadWinhttp = File.Exists(targetWinhttp);
        bool hadDoorstop = File.Exists(targetDoorstop);
        bool hadCore = Directory.Exists(targetCore);

        string backupWinhttp = Path.Combine(backupDir, "winhttp.dll");
        string backupDoorstop = Path.Combine(backupDir, "doorstop_config.ini");
        string backupCore = Path.Combine(backupDir, "core");

        bool createdBepInEx = false;
        bool stagingCreated = false;

        SafeLog(l, "开始修复基线：" + gameRoot + "；可信基线：" + trusted + "；备份目录：" + backupDir);

        try
        {
            try
            {
                Directory.CreateDirectory(backupDir);
                if (hadWinhttp) File.Copy(targetWinhttp, backupWinhttp, true);
                if (hadDoorstop) File.Copy(targetDoorstop, backupDoorstop, true);
                if (hadCore) Fs.Copy(targetCore, backupCore);

                if (hadWinhttp && !string.Equals(Fs.Hash(targetWinhttp), Fs.Hash(backupWinhttp), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("winhttp.dll 备份校验失败。");
                if (hadDoorstop && !string.Equals(Fs.Hash(targetDoorstop), Fs.Hash(backupDoorstop), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("doorstop_config.ini 备份校验失败。");
                if (hadCore && !string.Equals(Fs.Tree(targetCore), Fs.Tree(backupCore), StringComparison.Ordinal))
                    throw new InvalidOperationException("BepInEx/core 备份校验失败。");
            }
            catch (Exception ex) when (ex is not InvalidOperationException)
            {
                throw new InvalidOperationException("备份基线失败，游戏目录未被修改：" + ex.Message, ex);
            }

            try
            {
                Directory.CreateDirectory(stageDir);
                stagingCreated = true;

                string stageWinhttp = Path.Combine(stageDir, "winhttp.dll");
                string stageDoorstop = Path.Combine(stageDir, "doorstop_config.ini");
                string stageCore = Path.Combine(stageDir, "core");

                File.Copy(trustedWinhttp, stageWinhttp, true);
                File.Copy(trustedDoorstop, stageDoorstop, true);
                Fs.Copy(trustedCoreDir, stageCore);

                if (!string.Equals(Fs.Hash(trustedWinhttp), Fs.Hash(stageWinhttp), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("winhttp.dll 暂存校验失败。");
                if (!string.Equals(Fs.Hash(trustedDoorstop), Fs.Hash(stageDoorstop), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("doorstop_config.ini 暂存校验失败。");
                if (!string.Equals(Fs.Tree(trustedCoreDir), Fs.Tree(stageCore), StringComparison.Ordinal))
                    throw new InvalidOperationException("BepInEx/core 暂存校验失败。");
            }
            catch (Exception ex) when (ex is not InvalidOperationException)
            {
                throw new InvalidOperationException("同卷暂存基线失败，游戏目录未被修改：" + ex.Message, ex);
            }

            try
            {
                if (!Directory.Exists(bepInExDir))
                {
                    Directory.CreateDirectory(bepInExDir);
                    createdBepInEx = true;
                }

                if (Directory.Exists(targetCore)) DeleteDirectoryForce(targetCore);
                Directory.Move(Path.Combine(stageDir, "core"), targetCore);
                ReplaceFile(Path.Combine(stageDir, "winhttp.dll"), targetWinhttp);
                ReplaceFile(Path.Combine(stageDir, "doorstop_config.ini"), targetDoorstop);
            }
            catch (Exception ex)
            {
                string rollbackError = RollbackBase(
                    targetWinhttp, targetDoorstop, targetCore,
                    backupWinhttp, backupDoorstop, backupCore,
                    hadWinhttp, hadDoorstop, hadCore,
                    bepInExDir, createdBepInEx);

                if (rollbackError.Length > 0)
                {
                    SafeLog(l, "基线修复失败且回滚不完整：" + ex.Message + "；" + rollbackError + "；备份目录：" + backupDir);
                    throw new InvalidOperationException(
                        "基线修复失败且回滚不完整：" + ex.Message + "；回滚错误：" + rollbackError + "；备份位于 " + backupDir, ex);
                }

                SafeLog(l, "基线修复失败，已从备份回滚：" + ex.Message + "；备份目录：" + backupDir);
                throw new InvalidOperationException("基线修复失败，已从备份回滚：" + ex.Message, ex);
            }

            SafeLog(l, "基线修复完成：" + gameRoot + "；可信基线：" + trusted + "；备份目录：" + backupDir);
        }
        finally
        {
            if (stagingCreated) TryDeleteDirectory(stageDir);
        }
    }

    private static List<Finding> EvaluateBaseline(string root, bool requireExe, bool requireRelativeTarget)
    {
        var findings = new List<Finding>();

        bool GuardPath(string path, string code, string label)
        {
            try
            {
                Fs.Guard(path);
                return true;
            }
            catch (Exception ex)
            {
                findings.Add(new Finding("error", code, label + " 路径包含重解析点（符号链接或 junction），已拒绝访问：" + ex.Message));
                return false;
            }
        }

        if (!GuardPath(root, "base.reparse", "游戏目录"))
            return findings;

        if (requireExe)
        {
            string exe = Path.Combine(root, "Darkwood.exe");
            if (GuardPath(exe, "base.exe.reparse", "Darkwood.exe"))
            {
                bool exeExists = File.Exists(exe);
                findings.Add(exeExists
                    ? new Finding("ok", "base.exe", "Darkwood.exe 存在。")
                    : new Finding("error", "base.exe", "缺少 Darkwood.exe。"));
            }
        }

        string winhttp = Path.Combine(root, "winhttp.dll");
        if (GuardPath(winhttp, "base.winhttp.reparse", "winhttp.dll"))
        {
            findings.Add(File.Exists(winhttp)
                ? new Finding("ok", "base.winhttp", "winhttp.dll 存在。")
                : new Finding("error", "base.winhttp", "缺少 winhttp.dll。"));
        }

        string doorstop = Path.Combine(root, "doorstop_config.ini");
        if (GuardPath(doorstop, "base.doorstop.reparse", "doorstop_config.ini"))
        {
            if (!File.Exists(doorstop))
            {
                findings.Add(new Finding("error", "base.doorstop", "缺少 doorstop_config.ini。"));
            }
            else
            {
                string? enabled = null;
                string? targetAssembly = null;
                string? readError = null;
                try { ParseDoorstop(doorstop, out enabled, out targetAssembly); }
                catch (Exception ex) { readError = ex.Message; }

                if (readError != null)
                {
                    findings.Add(new Finding("error", "base.doorstop", "无法读取 doorstop_config.ini：" + readError));
                }
                else
                {
                    if (string.IsNullOrWhiteSpace(enabled))
                        findings.Add(new Finding("error", "base.doorstop.enabled", "doorstop_config.ini 未设置 enabled。"));
                    else if (!string.Equals(enabled.Trim(), "true", StringComparison.OrdinalIgnoreCase))
                        findings.Add(new Finding("error", "base.doorstop.enabled", "doorstop_config.ini 的 enabled 未启用（当前值：" + enabled + "）。"));
                    else
                        findings.Add(new Finding("ok", "base.doorstop.enabled", "doorstop_config.ini 的 enabled 为 true。"));

                    if (string.IsNullOrWhiteSpace(targetAssembly))
                    {
                        findings.Add(new Finding("error", "base.doorstop.target", "doorstop_config.ini 未设置 target_assembly。"));
                    }
                    else
                    {
                        string normalizedTarget = targetAssembly.Trim().Replace('/', '\\');
                        bool rooted = Path.IsPathFullyQualified(normalizedTarget);
                        string expected = Path.GetFullPath(Path.Combine(root, "BepInEx", "core", "BepInEx.Preloader.dll"));
                        string? resolved = null;
                        try
                        {
                            resolved = rooted
                                ? Path.GetFullPath(normalizedTarget)
                                : Path.GetFullPath(Path.Combine(root, normalizedTarget));
                        }
                        catch { }

                        if (requireRelativeTarget && rooted)
                        {
                            findings.Add(new Finding("error", "base.doorstop.target",
                                "可信基线 doorstop_config.ini 的 target_assembly 必须使用相对路径 BepInEx\\core\\BepInEx.Preloader.dll（当前值：" + targetAssembly + "）。"));
                        }
                        else if (resolved != null && string.Equals(resolved, expected, StringComparison.OrdinalIgnoreCase))
                        {
                            findings.Add(new Finding("ok", "base.doorstop.target", "doorstop_config.ini 的 target_assembly 指向 BepInEx\\core\\BepInEx.Preloader.dll。"));
                        }
                        else
                        {
                            findings.Add(new Finding("error", "base.doorstop.target",
                                "doorstop_config.ini 的 target_assembly 必须指向 BepInEx\\core\\BepInEx.Preloader.dll（当前值：" + targetAssembly + "）。"));
                        }
                    }
                }
            }
        }

        string core = Path.Combine(root, "BepInEx", "core");
        GuardPath(core, "base.core.reparse", "BepInEx/core");

        string bepInExDll = Path.Combine(core, "BepInEx.dll");
        if (GuardPath(bepInExDll, "base.bepinex.reparse", "BepInEx/core/BepInEx.dll"))
        {
            if (!File.Exists(bepInExDll))
            {
                findings.Add(new Finding("error", "base.bepinex", "缺少 BepInEx/core/BepInEx.dll。"));
            }
            else
            {
                try
                {
                    AssemblyName assemblyName = AssemblyName.GetAssemblyName(bepInExDll);
                    Version? version = assemblyName.Version;
                    if (version != null && version.Major == 5)
                        findings.Add(new Finding("ok", "base.bepinex", "BepInEx/core/BepInEx.dll 存在且主版本为 5（" + version + "）。"));
                    else
                        findings.Add(new Finding("error", "base.bepinex.version",
                            "BepInEx/core/BepInEx.dll 主版本必须为 5（实际：" + (version?.ToString() ?? "未知") + "）。"));
                }
                catch (Exception ex)
                {
                    findings.Add(new Finding("error", "base.bepinex", "无法读取 BepInEx/core/BepInEx.dll 程序集版本：" + ex.Message));
                }
            }
        }

        string preloader = Path.Combine(core, "BepInEx.Preloader.dll");
        if (GuardPath(preloader, "base.preloader.reparse", "BepInEx/core/BepInEx.Preloader.dll"))
        {
            findings.Add(File.Exists(preloader)
                ? new Finding("ok", "base.preloader", "BepInEx/core/BepInEx.Preloader.dll 存在。")
                : new Finding("error", "base.preloader", "缺少 BepInEx/core/BepInEx.Preloader.dll。"));
        }

        string harmony = Path.Combine(core, "0Harmony.dll");
        if (GuardPath(harmony, "base.harmony.reparse", "BepInEx/core/0Harmony.dll"))
        {
            findings.Add(File.Exists(harmony)
                ? new Finding("ok", "base.harmony", "BepInEx/core/0Harmony.dll 存在。")
                : new Finding("error", "base.harmony", "缺少 BepInEx/core/0Harmony.dll。"));
        }

        return findings;
    }

    private static List<string> ReadSteamLibraries(string steamRoot)
    {
        var libraries = new List<string>();
        string vdf = Path.Combine(steamRoot, "steamapps", "libraryfolders.vdf");
        if (!File.Exists(vdf)) return libraries;

        string text;
        try { text = File.ReadAllText(vdf); }
        catch { return libraries; }

        void AddLibrary(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return;
            string value = raw.Replace("\\\\", "\\").Trim();
            if (value.Length > 0) libraries.Add(value);
        }

        try
        {
            foreach (Match match in Regex.Matches(text, "\"path\"\\s+\"((?:\\\\.|[^\"])*)\"", RegexOptions.IgnoreCase))
                AddLibrary(match.Groups[1].Value);

            foreach (Match match in Regex.Matches(text, "\"(\\d+)\"\\s+\"((?:\\\\.|[^\"])*)\""))
            {
                string value = match.Groups[2].Value;
                if (value.Contains(':') || value.Contains('/') || value.Contains("\\\\"))
                    AddLibrary(value);
            }
        }
        catch { }

        return libraries;
    }

    private static string? ReadRegistryValue(string keyPath, string valueName)
    {
        try
        {
            object? value = Registry.GetValue(keyPath, valueName, null);
            return value as string;
        }
        catch
        {
            return null;
        }
    }

    private static void ParseDoorstop(string path, out string? enabled, out string? targetAssembly)
    {
        enabled = null;
        targetAssembly = null;

        foreach (string raw in File.ReadAllLines(path))
        {
            string line = raw.Trim();
            if (line.Length == 0) continue;
            if (line.StartsWith(";", StringComparison.Ordinal) || line.StartsWith("#", StringComparison.Ordinal)) continue;
            if (line.StartsWith("[", StringComparison.Ordinal) && line.EndsWith("]", StringComparison.Ordinal)) continue;

            int equals = line.IndexOf('=');
            if (equals <= 0) continue;

            string key = line[..equals].Trim();
            string value = Unquote(StripIniComment(line[(equals + 1)..]).Trim());
            if (key.Equals("enabled", StringComparison.OrdinalIgnoreCase))
                enabled = value;
            else if (key.Equals("target_assembly", StringComparison.OrdinalIgnoreCase))
                targetAssembly = value;
        }
    }

    private static string StripIniComment(string value)
    {
        bool inQuotes = false;
        char quote = '"';
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (c == '"' || c == '\'')
            {
                if (!inQuotes)
                {
                    inQuotes = true;
                    quote = c;
                }
                else if (c == quote)
                {
                    inQuotes = false;
                }
            }
            else if (!inQuotes && (c == ';' || c == '#'))
            {
                if (i == 0 || char.IsWhiteSpace(value[i - 1]))
                    return value[..i];
            }
        }
        return value;
    }

    private static string Unquote(string value)
    {
        string trimmed = value.Trim();
        if (trimmed.Length >= 2)
        {
            char first = trimmed[0];
            char last = trimmed[^1];
            if ((first == '"' && last == '"') || (first == '\'' && last == '\''))
                return trimmed[1..^1];
        }
        return trimmed;
    }

    private static string RequireAbsolutePath(string? path, string label)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new InvalidOperationException(label + "不能为空。");
        if (!Path.IsPathFullyQualified(path))
            throw new InvalidOperationException(label + "必须是绝对路径。");
        return Path.GetFullPath(path);
    }

    private static string RequireAbsoluteExistingDirectory(string? path, string label)
    {
        string full = RequireAbsolutePath(path, label);
        if (!Directory.Exists(full))
            throw new InvalidOperationException(label + "不存在：" + full);
        return full;
    }

    private static bool SameVolume(string a, string b)
    {
        string? rootA = Path.GetPathRoot(Path.GetFullPath(a));
        string? rootB = Path.GetPathRoot(Path.GetFullPath(b));
        return !string.IsNullOrEmpty(rootA) && string.Equals(rootA, rootB, StringComparison.OrdinalIgnoreCase);
    }

    private static void ReplaceFile(string source, string target)
    {
        File.Move(source, target, true);
    }

    private static string RollbackBase(
        string targetWinhttp, string targetDoorstop, string targetCore,
        string backupWinhttp, string backupDoorstop, string backupCore,
        bool hadWinhttp, bool hadDoorstop, bool hadCore,
        string bepInExDir, bool createdBepInEx)
    {
        var errors = new List<string>();

        try
        {
            if (Directory.Exists(targetCore))
            {
                DeleteDirectoryForce(targetCore);
            }
            else if (File.Exists(targetCore))
            {
                ClearReadOnly(targetCore);
                File.Delete(targetCore);
            }

            if (hadCore) Fs.Copy(backupCore, targetCore);

            if (!hadCore && createdBepInEx && Directory.Exists(bepInExDir) &&
                !Directory.EnumerateFileSystemEntries(bepInExDir).Any())
            {
                Directory.Delete(bepInExDir);
            }
        }
        catch (Exception ex)
        {
            errors.Add("回滚 BepInEx/core 失败：" + ex.Message);
        }

        RestoreFile(targetWinhttp, backupWinhttp, hadWinhttp, "winhttp.dll", errors);
        RestoreFile(targetDoorstop, backupDoorstop, hadDoorstop, "doorstop_config.ini", errors);

        return string.Join("；", errors);
    }

    private static void RestoreFile(string target, string backup, bool hadOriginal, string label, List<string> errors)
    {
        try
        {
            if (File.Exists(target))
            {
                ClearReadOnly(target);
                File.Delete(target);
            }
            else if (Directory.Exists(target))
            {
                errors.Add("回滚 " + label + " 失败：目标路径是目录。");
                return;
            }

            if (hadOriginal) File.Copy(backup, target, true);
        }
        catch (Exception ex)
        {
            errors.Add("回滚 " + label + " 失败：" + ex.Message);
        }
    }

    private static void ClearReadOnly(string file)
    {
        try
        {
            FileAttributes attributes = File.GetAttributes(file);
            if ((attributes & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(file, attributes & ~FileAttributes.ReadOnly);
        }
        catch { }
    }

    private static void DeleteDirectoryForce(string dir)
    {
        if (!Directory.Exists(dir)) return;
        foreach (string file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
        {
            try
            {
                FileAttributes attributes = File.GetAttributes(file);
                if ((attributes & FileAttributes.ReadOnly) != 0)
                    File.SetAttributes(file, attributes & ~FileAttributes.ReadOnly);
            }
            catch { }
        }
        Directory.Delete(dir, true);
    }

    private static void TryDeleteDirectory(string dir)
    {
        try
        {
            if (Directory.Exists(dir)) DeleteDirectoryForce(dir);
        }
        catch { }
    }

    private static void SafeLog(Layout l, string text)
    {
        try { Fs.Log(l, "[doctor] " + text); }
        catch { }
    }
}
