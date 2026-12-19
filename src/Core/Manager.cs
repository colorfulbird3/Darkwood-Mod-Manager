using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace Dmm;

// Manager 主体、配置校验、排它锁、设置原子写、启动/操作前检查、复制模式同步。
//
// 跨进程操作约定：
//  - Locked<T>/Locked(Action)：跨进程排它锁（L.Root/manager.lock，FileShare.None），
//    进入时刷新 S、拒绝游戏运行中、禁止嵌套/重入；所有写操作必须且只能包一层 Locked。
//  - Save()：原子写 settings.json；写前重读磁盘，若在本次操作期间被外部修改则拒绝覆盖。
//  - Ready()：必须在 Locked 内调用；检查配置路径、运行状态、基线，并在持锁状态下调用
//    RecoverActivation() 与 Vault.Recover()，对未完成事务执行恢复或明确阻断。
//  - SyncCopy()：在复制模式且已托管时同步游戏 BepInEx/config 到 active 配置，新增插件数据
//    与新增 DLL 只进入 active 的备份隔离区，绝不自动并入可信 plugins；不跟随任何链接。
//  - Log(string)：追加 logs/dmm.log，日志失败不影响事务。
//  - 若需阻止切换/其他进程操作，应在整个启动会话期间持有 Locked 或同一
//    L.Root/manager.lock 锁。
public sealed partial class Manager
{
    private const string LockFileName = "manager.lock";
    private const string RestoreTxnFileName = "restore.txn.json";

    private int _managerLockHeld;
    private bool _managerDiskExists;
    private Settings? _managerDiskSnapshot;

    public Layout L { get; }

    public Settings S { get; private set; } = new Settings();

    public Manager(string home)
    {
        if (string.IsNullOrWhiteSpace(home))
            throw new InvalidOperationException("管理器目录不能为空。");
        if (home.IndexOf('\0') >= 0)
            throw new InvalidOperationException("管理器目录包含非法空字符。");
        if (!Path.IsPathFullyQualified(home))
            throw new InvalidOperationException("管理器目录必须是绝对路径：" + home);

        string full;
        try
        {
            full = TrimPath(Path.GetFullPath(home));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new InvalidOperationException("管理器目录无效：" + home, ex);
        }

        if (IsDriveRoot(full))
            throw new InvalidOperationException("管理器目录不能是卷根目录：" + full);
        Fs.Guard(full);

        string userProfile = UserProfileDir();
        if (userProfile.Length > 0 && SameOrUnder(userProfile, full))
            throw new InvalidOperationException("管理器目录不能是用户家目录或其上级目录：" + full);

        L = new Layout(full);
        RefreshSettingsFromDisk();
    }

    public static string DefaultHome()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(local))
            local = Environment.GetEnvironmentVariable("LOCALAPPDATA") ?? "";
        if (string.IsNullOrWhiteSpace(local))
            throw new InvalidOperationException("无法确定 LocalApplicationData 目录，不能生成默认管理器目录。");
        try
        {
            string full = TrimPath(Path.GetFullPath(Path.Combine(local, "DarkwoodModManager")));
            Fs.Guard(full);
            return full;
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("无法生成默认管理器目录：" + ex.Message, ex);
        }
    }

    public void Configure(string game, string saves, bool forceCopy)
    {
        Locked(() =>
        {
            if (S.Managed)
            {
                string currentGameRaw = S.Game ?? "";
                string currentSavesRaw = S.Saves ?? "";
                if (string.IsNullOrWhiteSpace(currentGameRaw) || string.IsNullOrWhiteSpace(currentSavesRaw))
                    throw new InvalidOperationException("管理器已接管但现有设置缺少游戏目录或存档目录，已拒绝重新配置。");

                string normalizedGame;
                string normalizedSaves;
                ValidatePaths(game, saves, out normalizedGame, out normalizedSaves);
                string currentGame = RequireExistingPathText(currentGameRaw, "当前游戏目录");
                string currentSaves = RequireExistingPathText(currentSavesRaw, "当前存档目录");

                if (!PathEquals(normalizedGame, currentGame))
                    throw new InvalidOperationException(
                        "已接管后不得更改游戏目录（防止偷换目录）：当前=" + currentGame + "，请求=" + normalizedGame);
                if (!PathEquals(normalizedSaves, currentSaves))
                    throw new InvalidOperationException(
                        "已接管后不得更改存档目录（防止偷换目录）：当前=" + currentSaves + "，请求=" + normalizedSaves);

                if (S.ForceCopy == forceCopy)
                {
                    S.Game = normalizedGame;
                    S.Saves = normalizedSaves;
                    Save();
                    return;
                }

                if (CopyModeActive() && !forceCopy)
                    SyncCopy();

                bool oldForceCopy = S.ForceCopy;
                S.Game = normalizedGame;
                S.Saves = normalizedSaves;
                S.ForceCopy = forceCopy;
                try
                {
                    Profile? current = Current();
                    if (current is null)
                        throw new InvalidOperationException("没有可重建的活动配置（Active 为空或不存在），无法切换复制模式。");
                    Activate(current, "mode");
                    Save();
                    Log("已切换模式 ForceCopy=" + (forceCopy ? "true" : "false") + "，并通过 Activate 重建活动配置。");
                }
                catch (Exception ex)
                {
                    Settings now;
                    bool nowExists;
                    try
                    {
                        now = ReadSettingsFile(L.Config, out nowExists);
                    }
                    catch
                    {
                        now = new Settings();
                        nowExists = false;
                    }
                    bool published = nowExists &&
                        now.ForceCopy == forceCopy &&
                        now.Managed &&
                        PathEquals(now.Game ?? "", normalizedGame) &&
                        PathEquals(now.Saves ?? "", normalizedSaves);
                    if (published)
                    {
                        // 已切换目录并发布设置，后续仅是收尾失败：不得把模式设置回滚成与真实目录不一致。
                        S = now;
                        _managerDiskExists = true;
                        _managerDiskSnapshot = CloneSettings(now);
                        Log("切换复制模式已发布设置但收尾失败：" + ex.Message);
                        throw new InvalidOperationException("复制模式设置已发布，但激活收尾失败：" + ex.Message, ex);
                    }
                    S.ForceCopy = oldForceCopy;
                    try
                    {
                        Save();
                    }
                    catch (Exception revertEx)
                    {
                        throw new InvalidOperationException(
                            "切换复制模式失败且恢复原模式设置失败：" + ex.Message + " / " + revertEx.Message, ex);
                    }
                    throw new InvalidOperationException("切换复制模式失败，已恢复原模式设置：" + ex.Message, ex);
                }
                return;
            }

            string g;
            string sv;
            ValidatePaths(game, saves, out g, out sv);
            S.Game = g;
            S.Saves = sv;
            S.ForceCopy = forceCopy;
            Save();
            Log("配置完成：游戏=" + g + "；存档=" + sv + "；复制模式=" + (forceCopy ? "true" : "false"));
        });
    }

    public void SetNetwork(bool multiplayer, string peerLock)
    {
        Locked(() =>
        {
            string peer = peerLock ?? "";
            if (multiplayer)
            {
                if (string.IsNullOrWhiteSpace(peer))
                    throw new InvalidOperationException("开启联机模式必须提供对端 lock 文件路径。");
                string full = NormalizeAbsolute(peer, "对端 lock 文件");
                Fs.Guard(full);
                if (Fs.Exists(full) && Directory.Exists(full))
                    throw new InvalidOperationException("对端 lock 路径是目录，不是文件：" + full);
                if (!Fs.Exists(full))
                    throw new InvalidOperationException("对端 lock 文件不存在：" + full);
                if (!File.Exists(full))
                    throw new InvalidOperationException("对端 lock 路径不是普通文件：" + full);

                Profile? current = Current();
                if (current is null)
                    throw new InvalidOperationException("尚无已接管的活动配置，无法校验对端 lock 文件，已拒绝开启联机模式。");
                string peerText = ReadTextFile(full, "对端 lock 文件");
                string ours = Checks.Lock(current);
                if (!Checks.SameLock(ours, peerText))
                    throw new InvalidOperationException("对端 lock 文件与当前活动配置不一致（SameLock=false），已拒绝开启联机模式：" + full);

                S.PeerLock = full;
                S.Multiplayer = true;
            }
            else
            {
                string stored = "";
                if (!string.IsNullOrWhiteSpace(peer))
                {
                    stored = NormalizeAbsolute(peer, "对端 lock 文件");
                    Fs.Guard(stored);
                    if (Fs.Exists(stored) && !File.Exists(stored))
                        throw new InvalidOperationException("对端 lock 路径不是普通文件：" + stored);
                }
                S.PeerLock = stored;
                S.Multiplayer = false;
            }

            Save();
            Log("联机设置更新：Multiplayer=" + (S.Multiplayer ? "true" : "false") + "；PeerLock=" + (S.PeerLock ?? ""));
        });
    }

    public List<Finding> Inspect()
    {
        var findings = new List<Finding>();
        Settings settings;
        bool exists;
        try
        {
            settings = ReadSettingsFile(L.Config, out exists);
        }
        catch (Exception ex)
        {
            findings.Add(new Finding("error", "settings.invalid", "读取设置失败：" + ex.Message));
            return findings;
        }
        if (!exists)
            findings.Add(new Finding("warning", "settings.missing", "尚未配置管理器（settings.json 不存在）。"));

        Profile? profile = null;
        if (settings.Managed && !string.IsNullOrWhiteSpace(settings.Active))
        {
            try
            {
                profile = Profiles.Load(L, settings.Active);
            }
            catch (Exception ex)
            {
                findings.Add(new Finding("error", "profile.load", "读取活动配置失败：" + ex.Message));
            }
        }

        bool gameOk = false;
        string gameFull = "";
        if (string.IsNullOrWhiteSpace(settings.Game))
        {
            findings.Add(new Finding("error", "game.path", "未设置游戏目录。"));
        }
        else
        {
            try
            {
                ValidateGameDir(settings.Game, out gameFull);
                gameOk = true;
            }
            catch (Exception ex)
            {
                findings.Add(new Finding("error", "game.invalid", ex.Message));
            }
        }

        string savesFull = "";
        if (string.IsNullOrWhiteSpace(settings.Saves))
        {
            findings.Add(new Finding("error", "saves.path", "未设置存档目录。"));
        }
        else
        {
            try
            {
                ValidateSavesDir(settings.Saves, out savesFull);
            }
            catch (Exception ex)
            {
                findings.Add(new Finding("error", "saves.invalid", ex.Message));
            }
        }

        if (gameOk && savesFull.Length > 0)
        {
            try
            {
                Fs.Guard(L.Root);
                Fs.Separate(L.Root, gameFull, savesFull);
            }
            catch (Exception ex)
            {
                findings.Add(new Finding("error", "paths.overlap", "管理器目录、游戏目录与存档目录不能重叠：" + ex.Message));
            }
        }

        if (gameOk)
        {
            try
            {
                List<Finding> baseline = Doctor.Baseline(gameFull);
                if (baseline is not null)
                {
                    foreach (Finding item in baseline)
                    {
                        if (item is not null) findings.Add(item);
                    }
                }
            }
            catch (Exception ex)
            {
                findings.Add(new Finding("error", "baseline.check", "游戏基线检查失败：" + ex.Message));
            }
        }

        try
        {
            List<Finding> doctorFindings = Doctor.Inspect(L, settings, profile);
            if (doctorFindings is not null)
            {
                foreach (Finding item in doctorFindings)
                {
                    if (item is not null) findings.Add(item);
                }
            }
        }
        catch (Exception ex)
        {
            findings.Add(new Finding("error", "inspect.failed", "只读诊断失败：" + ex.Message));
        }

        try
        {
            if (HasPendingRestoreTxn())
                findings.Add(new Finding("error", "vault.pending", "检测到未完成的存档恢复事务，请先执行 Recover() 恢复或确认阻断原因。"));
        }
        catch (Exception ex)
        {
            findings.Add(new Finding("warning", "vault.pending.check", "无法检查未完成的存档恢复事务：" + ex.Message));
        }

        try
        {
            if (HasPendingActivationTxn(out string activationLog))
                findings.Add(new Finding("error", "activation.pending", "检测到未完成的激活事务日志，请先执行 Recover() 恢复或确认阻断原因：" + activationLog));
        }
        catch (Exception ex)
        {
            findings.Add(new Finding("warning", "activation.pending.check", "无法检查未完成的激活事务日志：" + ex.Message));
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<Finding>(findings.Count);
        foreach (Finding item in findings)
        {
            if (item is null) continue;
            string key = (item.Level ?? "") + "\u0000" + (item.Code ?? "") + "\u0000" + (item.Message ?? "");
            if (seen.Add(key)) result.Add(item);
        }
        return result;
    }

    public Profile? Current()
    {
        if (!S.Managed) return null;
        string active = S.Active ?? "";
        if (string.IsNullOrWhiteSpace(active)) return null;
        return Profiles.Load(L, active);
    }

    public void RepairBase(string trustedRoot) => RepairBaseChecked(trustedRoot, null);

    private void RepairBaseChecked(string trustedRoot, Action<string>? check)
    {
        Locked(() =>
        {
            string game;
            string saves;
            EnsureConfiguredAndValid(out game, out saves);
            EnsureGameNotRunning();

            if (string.IsNullOrWhiteSpace(trustedRoot))
                throw new InvalidOperationException("可信基线目录不能为空。");
            string trusted = NormalizeAbsolute(trustedRoot, "可信基线目录");
            Fs.Guard(trusted);
            if (Fs.Exists(trusted) && !Directory.Exists(trusted))
                throw new InvalidOperationException("可信基线目录不是目录：" + trusted);
            if (!Directory.Exists(trusted))
                throw new InvalidOperationException("可信基线目录不存在：" + trusted);

            try
            {
                Fs.Separate(L.Root, game, saves, trusted);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException("可信基线目录不能与管理器目录、游戏目录或存档目录重叠：" + ex.Message, ex);
            }

            string trustedWinhttp = Path.Combine(trusted, "winhttp.dll");
            string trustedDoorstop = Path.Combine(trusted, "doorstop_config.ini");
            string trustedCore = Path.Combine(trusted, "BepInEx", "core");
            Fs.Guard(trustedWinhttp);
            Fs.Guard(trustedDoorstop);
            Fs.Guard(trustedCore);
            if (!Fs.Exists(trustedWinhttp) || !File.Exists(trustedWinhttp))
                throw new InvalidOperationException("可信基线目录缺少 winhttp.dll：" + trustedWinhttp);
            if (!Fs.Exists(trustedDoorstop) || !File.Exists(trustedDoorstop))
                throw new InvalidOperationException("可信基线目录缺少 doorstop_config.ini：" + trustedDoorstop);
            if (!Directory.Exists(trustedCore))
                throw new InvalidOperationException("可信基线目录缺少 BepInEx/core：" + trustedCore);

            // 先在锁内恢复未完成事务，避免在未决状态下改动基线。
            RecoverActivation();
            Vault.Recover(L, saves);

            // 基线修复前必须先做存档快照；快照失败则绝不修改游戏基线。
            Snapshot snapshot;
            try
            {
                snapshot = Vault.Take(L, saves, "基线修复前");
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException("基线修复前存档快照失败，已取消基线修复：" + ex.Message, ex);
            }

            Log("开始修复基线：游戏=" + game + "；可信基线=" + trusted + "；修复前快照=" + snapshot.Id);
            try
            {
                check?.Invoke(game);
                Doctor.RepairBase(L, game, trusted);
            }
            catch (Exception ex)
            {
                Log("基线修复失败（修复前快照 " + snapshot.Id + "）：" + ex.Message);
                throw new InvalidOperationException("基线修复失败（修复前快照 " + snapshot.Id + "）：" + ex.Message, ex);
            }
            Log("基线修复完成：游戏=" + game + "；可信基线=" + trusted + "；修复前快照=" + snapshot.Id);
        });
    }

    // 每次写操作唯一一次排它加锁：跨进程锁文件 + 实例内不可重入；刷新 S；运行中拒绝。
    private T Locked<T>(Func<T> run)
    {
        if (run is null) throw new ArgumentNullException(nameof(run));
        if (Interlocked.CompareExchange(ref _managerLockHeld, 1, 0) != 0)
            throw new InvalidOperationException("管理器不支持嵌套或并发加锁：另一个写操作正在进行。");

        FileStream? stream = null;
        try
        {
            EnsureManagerRoot();
            string lockPath = Path.Combine(L.Root, LockFileName);
            Fs.Guard(lockPath);
            if (Fs.Exists(lockPath) && !File.Exists(lockPath))
                throw new InvalidOperationException("管理器锁路径不是普通文件：" + lockPath);

            try
            {
                stream = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None);
            }
            catch (IOException ex)
            {
                throw new InvalidOperationException("管理器正被另一个进程或并发操作占用，已拒绝本次写操作：" + L.Root, ex);
            }
            catch (UnauthorizedAccessException ex)
            {
                throw new InvalidOperationException("无法获取管理器排它锁（文件被占用或权限不足）：" + lockPath, ex);
            }

            Fs.Guard(lockPath);
            if (Fs.Exists(lockPath) && !File.Exists(lockPath))
                throw new InvalidOperationException("管理器锁路径不是普通文件：" + lockPath);

            try
            {
                RefreshSettingsFromDisk();
                EnsureGameNotRunning();
            }
            catch (Exception ex)
            {
                Log("加锁后准备失败：" + ex.Message);
                if (ex is InvalidOperationException) throw;
                throw new InvalidOperationException("管理器加锁准备失败：" + ex.Message, ex);
            }

            try
            {
                return run();
            }
            catch (Exception ex)
            {
                try { RefreshSettingsFromDisk(); } catch { }
                Log("操作失败：" + ex.Message);
                if (ex is InvalidOperationException) throw;
                throw new InvalidOperationException("管理器写操作失败：" + ex.Message, ex);
            }
        }
        finally
        {
            if (stream is not null)
            {
                try { stream.Dispose(); } catch { }
            }
            Interlocked.Exchange(ref _managerLockHeld, 0);
        }
    }

    private void Locked(Action run)
    {
        if (run is null) throw new ArgumentNullException(nameof(run));
        Locked<object?>(() => { run(); return null; });
    }

    // 原子写设置；写前重读磁盘，若设置文件被外部修改则拒绝覆盖，写后回读核验。
    private void Save()
    {
        if (S is null) throw new InvalidOperationException("设置对象为空，无法保存。");
        NormalizeSettings(S);

        Settings disk = ReadSettingsFile(L.Config, out bool exists);
        if (exists != _managerDiskExists ||
            (exists && (_managerDiskSnapshot is null || !SettingsEqual(disk, _managerDiskSnapshot))))
            throw new InvalidOperationException("settings.json 在本次操作期间被其他程序修改，已拒绝覆盖；请重新加载后再试：" + L.Config);

        Fs.Guard(L.Config);
        Fs.Write(L.Config, S);

        Settings back = ReadSettingsFile(L.Config, out bool backExists);
        if (!backExists || !SettingsEqual(back, S))
            throw new InvalidOperationException("settings.json 写入后回读校验失败：" + L.Config);

        _managerDiskExists = true;
        _managerDiskSnapshot = CloneSettings(S);
    }

    // 必须在 Locked 内调用：校验路径与运行状态，恢复/阻断未完成事务，再检查基线。
    private void Ready()
    {
        if (S is null) throw new InvalidOperationException("设置尚未加载。");
        string game;
        string saves;
        EnsureConfiguredAndValid(out game, out saves);
        EnsureGameNotRunning();

        // RecoverActivation 供持锁调用：无未完成日志时应为空操作；无法安全恢复时抛出明确异常阻断。
        RecoverActivation();
        Vault.Recover(L, saves);

        List<Finding> baseline = Doctor.Baseline(game);
        var errors = new List<string>();
        if (baseline is not null)
        {
            foreach (Finding item in baseline)
            {
                if (item is null) continue;
                if (!string.Equals(item.Level, "error", StringComparison.OrdinalIgnoreCase)) continue;
                errors.Add(string.IsNullOrEmpty(item.Code) ? (item.Message ?? "") : item.Code + "：" + item.Message);
            }
        }
        if (errors.Count > 0)
            throw new InvalidOperationException(
                "游戏基线校验未通过，已阻止操作：" + string.Join("；", errors) + "。请配置可信基线后执行 RepairBase 修复。");
    }

    // 复制模式且在托管时：同步游戏 config 到 active 配置，保存新增插件数据，隔离新增 DLL，不跟随链接。
    private void SyncCopy()
    {
        if (!S.Managed) return;
        if (!CopyModeActive()) return;
        if (string.IsNullOrWhiteSpace(S.Game) || string.IsNullOrWhiteSpace(S.Saves))
            throw new InvalidOperationException("复制模式同步失败：管理器尚未配置游戏目录或存档目录。");

        string activeName = S.Active ?? "";
        if (string.IsNullOrWhiteSpace(activeName))
            throw new InvalidOperationException("复制模式同步失败：已接管但没有活动配置（Active 为空）。");

        Profile active = Profiles.Load(L, activeName);
        string activeProfile = active.Name ?? activeName;
        string profileDir = L.ProfileDir(activeProfile);
        Fs.Guard(profileDir);
        string profileConfig = Path.Combine(profileDir, "config");
        string profilePlugins = Path.Combine(profileDir, "plugins");
        string game = TrimPath(Path.GetFullPath(S.Game));
        string bepInEx = Path.Combine(game, "BepInEx");
        string gameConfig = Path.Combine(bepInEx, "config");
        string gamePlugins = Path.Combine(bepInEx, "plugins");

        GuardDirectory(profileConfig, "活动配置 config 目录");
        GuardDirectory(profilePlugins, "活动配置 plugins 目录");
        GuardDirectory(gameConfig, "游戏 BepInEx/config 目录");
        GuardDirectory(gamePlugins, "游戏 BepInEx/plugins 目录");
        Fs.Guard(L.Root);
        Fs.Guard(L.Backups);
        if (Fs.Exists(L.Backups) && !Directory.Exists(L.Backups))
            throw new InvalidOperationException("复制模式同步失败：备份根路径不是目录：" + L.Backups);

        string syncId = L.NewId();
        string syncBase = Path.Combine(L.Backups, "copy-sync", Fs.Name(activeProfile), syncId);
        bool syncBaseCreated = false;
        var changes = new List<string>();
        var notes = new List<string>();

        // 1) 游戏 config/ -> active 配置；旧配置先备份到本次同步备份区。
        string[] configFiles = Fs.Files(gameConfig);
        foreach (string file in configFiles)
        {
            string rel = RelativeSlash(gameConfig, file);
            GuardRelative(rel, file);
            string sourceHash = Fs.Hash(file);
            string dest = CombineUnder(profileConfig, rel);
            Fs.Guard(dest);
            bool destExists = Fs.Exists(dest);
            if (destExists)
            {
                if (Directory.Exists(dest))
                    throw new InvalidOperationException("复制模式同步失败：配置目标路径是目录：" + dest);
                if (!File.Exists(dest))
                    throw new InvalidOperationException("复制模式同步失败：配置目标路径不是普通文件：" + dest);
                string destHash = Fs.Hash(dest);
                if (string.Equals(destHash, sourceHash, StringComparison.OrdinalIgnoreCase))
                    continue;

                EnsureSyncBase(syncBase, ref syncBaseCreated);
                string before = CombineUnder(Path.Combine(syncBase, "config-before"), rel);
                CopyNewFile(dest, before);
                OverwriteFileAtomic(file, dest);
                changes.Add("config 更新 " + rel + "（旧配置备份 " + before + "）");
            }
            else
            {
                OverwriteFileAtomic(file, dest);
                changes.Add("config 新增 " + rel);
            }
        }

        // 2) 游戏 plugins 差异：受管路径绝不回写；新增非 DLL 只保存到备份；
        //    新增 DLL 隔离到备份并从游戏副本目录移出，绝不并入 active/plugins。
        string[] profilePluginFiles = Fs.Files(profilePlugins);
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string file in profilePluginFiles)
        {
            string rel = RelativeSlash(profilePlugins, file);
            if (rel.Length > 0) known.Add(rel);
        }

        string[] livePluginFiles = Fs.Files(gamePlugins);
        foreach (string file in livePluginFiles)
        {
            string rel = RelativeSlash(gamePlugins, file);
            GuardRelative(rel, file);
            if (known.Contains(rel))
            {
                string trustedFile = CombineUnder(profilePlugins, rel);
                Fs.Guard(trustedFile);
                if (File.Exists(trustedFile))
                {
                    string liveHash = Fs.Hash(file);
                    string trustedHash = Fs.Hash(trustedFile);
                    if (!string.Equals(liveHash, trustedHash, StringComparison.OrdinalIgnoreCase))
                        notes.Add("游戏中受管插件文件与活动配置不一致，未同步回可信插件目录：" + rel);
                }
                continue;
            }

            bool isDll = string.Equals(Path.GetExtension(file), ".dll", StringComparison.OrdinalIgnoreCase);
            if (isDll)
            {
                EnsureSyncBase(syncBase, ref syncBaseCreated);
                string quarantine = CombineUnder(Path.Combine(syncBase, "quarantine"), rel);
                CopyNewFile(file, quarantine);
                string sourceHash = Fs.Hash(file);
                string copiedHash = Fs.Hash(quarantine);
                if (!string.Equals(sourceHash, copiedHash, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("复制模式同步失败：隔离的新增 DLL 哈希校验不一致：" + rel);
                Fs.Guard(file);
                try
                {
                    File.Delete(file);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    throw new InvalidOperationException("复制模式同步失败：无法移出未受信任的新增 DLL：" + file, ex);
                }
                changes.Add("新增 DLL 已隔离且未加入活动配置：" + rel + " -> " + quarantine);
            }
            else
            {
                EnsureSyncBase(syncBase, ref syncBaseCreated);
                string saved = CombineUnder(Path.Combine(syncBase, "plugins-new"), rel);
                CopyNewFile(file, saved);
                changes.Add("新增插件数据已备份（未写入可信插件目录）：" + rel + " -> " + saved);
            }
        }

        if (changes.Count > 0 || notes.Count > 0)
        {
            EnsureSyncBase(syncBase, ref syncBaseCreated);
            Fs.Guard(syncBase);
            Fs.Write(Path.Combine(syncBase, "report.json"), new
            {
                id = syncId,
                profile = activeProfile,
                createdUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                changes = changes.ToArray(),
                notes = notes.ToArray()
            });
            foreach (string line in changes) Log("SyncCopy " + line);
            foreach (string line in notes) Log("SyncCopy 注意：" + line);
            Log("复制模式同步完成：变更 " + changes.Count + " 项，提示 " + notes.Count + " 项；备份=" + syncBase);
        }
        else
        {
            Log("复制模式同步完成：配置无差异，未发现新增插件文件。");
        }
    }

    private void Log(string message)
    {
        try
        {
            string text = (message ?? "").Replace('\r', ' ').Replace('\n', ' ');
            Fs.Log(L, "manager " + DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture) + " " + text);
        }
        catch
        {
            // 日志为旁路记录，任何失败都不得影响事务。
        }
    }

    // ---------------------------------------------------------------------
    // ---------------------------------------------------------------------

    private void RefreshSettingsFromDisk()
    {
        Settings disk = ReadSettingsFile(L.Config, out bool exists);
        S = disk;
        _managerDiskExists = exists;
        _managerDiskSnapshot = exists ? CloneSettings(disk) : null;
    }

    private static Settings ReadSettingsFile(string path, out bool exists)
    {
        Fs.Guard(path);
        bool any = Fs.Exists(path) || File.Exists(path) || Directory.Exists(path);
        if (!any)
        {
            exists = false;
            return new Settings();
        }
        if (Directory.Exists(path) || !File.Exists(path))
            throw new InvalidOperationException("设置路径不是普通文件，可能被目录或异常链接占用：" + path);

        Settings settings;
        try
        {
            settings = Fs.Read<Settings>(path);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("读取设置失败（" + path + "）：" + ex.Message, ex);
        }
        if (settings is null)
            throw new InvalidOperationException("设置文件内容为空：" + path);
        NormalizeSettings(settings);
        exists = true;
        return settings;
    }

    private static void NormalizeSettings(Settings settings)
    {
        settings.Game = settings.Game ?? "";
        settings.Saves = settings.Saves ?? "";
        settings.Active = settings.Active ?? "";
        settings.Previous = settings.Previous ?? "";
        settings.PeerLock = settings.PeerLock ?? "";
        settings.Mode = settings.Mode ?? "";
        settings.Session = settings.Session ?? "";
        settings.LastError = settings.LastError ?? "";
    }

    private static Settings CloneSettings(Settings source)
    {
        return new Settings
        {
            Game = source.Game ?? "",
            Saves = source.Saves ?? "",
            Active = source.Active ?? "",
            Previous = source.Previous ?? "",
            ForceCopy = source.ForceCopy,
            Multiplayer = source.Multiplayer,
            PeerLock = source.PeerLock ?? "",
            Managed = source.Managed,
            Mode = source.Mode ?? "",
            Session = source.Session ?? "",
            LastError = source.LastError ?? ""
        };
    }

    private static bool SettingsEqual(Settings left, Settings right)
    {
        if (left is null || right is null) return false;
        return string.Equals(left.Game ?? "", right.Game ?? "", StringComparison.Ordinal) &&
               string.Equals(left.Saves ?? "", right.Saves ?? "", StringComparison.Ordinal) &&
               string.Equals(left.Active ?? "", right.Active ?? "", StringComparison.Ordinal) &&
               string.Equals(left.Previous ?? "", right.Previous ?? "", StringComparison.Ordinal) &&
               left.ForceCopy == right.ForceCopy &&
               left.Multiplayer == right.Multiplayer &&
               string.Equals(left.PeerLock ?? "", right.PeerLock ?? "", StringComparison.Ordinal) &&
               left.Managed == right.Managed &&
               string.Equals(left.Mode ?? "", right.Mode ?? "", StringComparison.Ordinal) &&
               string.Equals(left.Session ?? "", right.Session ?? "", StringComparison.Ordinal) &&
               string.Equals(left.LastError ?? "", right.LastError ?? "", StringComparison.Ordinal);
    }

    private void EnsureManagerRoot()
    {
        Fs.Guard(L.Root);
        if (Fs.Exists(L.Root) && !Directory.Exists(L.Root))
            throw new InvalidOperationException("管理器目录不是目录：" + L.Root);
        if (!Directory.Exists(L.Root))
        {
            try
            {
                Directory.CreateDirectory(L.Root);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                throw new InvalidOperationException("创建管理器目录失败：" + L.Root + "：" + ex.Message, ex);
            }
        }
        Fs.Guard(L.Root);
        if (!Directory.Exists(L.Root))
            throw new InvalidOperationException("管理器目录创建后不可用：" + L.Root);
    }

    private void EnsureGameNotRunning()
    {
        bool running;
        try
        {
            running = Doctor.Running(S?.Game ?? "");
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("无法检测 Darkwood 进程状态，已保守拒绝写操作：" + ex.Message, ex);
        }
        if (running)
            throw new InvalidOperationException("Darkwood 正在运行（或存在运行会话），已拒绝写操作；请先完全退出游戏。");
    }

    private void EnsureConfiguredAndValid(out string game, out string saves)
    {
        if (S is null) throw new InvalidOperationException("设置尚未加载。");
        string g = S.Game ?? "";
        string s = S.Saves ?? "";
        if (string.IsNullOrWhiteSpace(g) || string.IsNullOrWhiteSpace(s))
            throw new InvalidOperationException("管理器尚未配置游戏目录和存档目录，请先调用 Configure 完成配置。");
        ValidatePaths(g, s, out game, out saves);
    }

    private void ValidatePaths(string? gameRaw, string? savesRaw, out string game, out string saves)
    {
        Fs.Guard(L.Root);
        ValidateGameDir(gameRaw, out game);
        ValidateSavesDir(savesRaw, out saves);
        try
        {
            Fs.Separate(L.Root, game, saves);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("管理器目录、游戏目录与存档目录不能相同或互相嵌套：" + ex.Message, ex);
        }
    }

    private static void ValidateGameDir(string? raw, out string game)
    {
        game = "";
        if (string.IsNullOrWhiteSpace(raw))
            throw new InvalidOperationException("游戏目录不能为空。");
        string full = NormalizeAbsolute(raw!, "游戏目录");
        if (IsDriveRoot(full))
            throw new InvalidOperationException("游戏目录不能是卷根目录：" + full);
        Fs.Guard(full);

        string userProfile = UserProfileDir();
        if (userProfile.Length > 0 && SameOrUnder(userProfile, full))
            throw new InvalidOperationException("游戏目录不能是用户家目录或其上级目录：" + full);
        if (Fs.Exists(full) && !Directory.Exists(full))
            throw new InvalidOperationException("游戏目录不是目录：" + full);
        if (!Directory.Exists(full))
            throw new InvalidOperationException("游戏目录不存在：" + full);

        string exe = Path.Combine(full, "Darkwood.exe");
        Fs.Guard(exe);
        if (Fs.Exists(exe) && Directory.Exists(exe))
            throw new InvalidOperationException("游戏目录中的 Darkwood.exe 是目录：" + exe);
        if (!Fs.Exists(exe) || !File.Exists(exe))
            throw new InvalidOperationException("游戏目录缺少 Darkwood.exe，拒绝将其设为游戏目录：" + full);
        game = full;
    }

    private static void ValidateSavesDir(string? raw, out string saves)
    {
        saves = "";
        if (string.IsNullOrWhiteSpace(raw))
            throw new InvalidOperationException("存档目录不能为空。");
        string full = NormalizeAbsolute(raw!, "存档目录");
        if (IsDriveRoot(full))
            throw new InvalidOperationException("存档目录不能是卷根目录：" + full);
        Fs.Guard(full);
        if (Fs.Exists(full) && !Directory.Exists(full))
            throw new InvalidOperationException("存档路径不是目录：" + full);

        string userProfile = UserProfileDir();
        if (userProfile.Length > 0)
        {
            if (SameOrUnder(userProfile, full))
                throw new InvalidOperationException("存档目录不能是用户家目录或其上级目录：" + full);

            string localLow = JoinUnderUserProfile(userProfile, "AppData", "LocalLow");
            if (SameOrUnder(full, localLow))
            {
                string expected = "";
                try { expected = TrimPath(Path.GetFullPath(Doctor.DetectSaves())); } catch { expected = ""; }
                if (expected.Length == 0 || !SameOrUnder(full, expected))
                    throw new InvalidOperationException(
                        "LocalLow 下只允许使用 Darkwood 专属存档目录" + (expected.Length > 0 ? "（" + expected + "）" : "") + "：" + full);
            }
        }

        foreach (string protectedDir in ProtectedDirectories())
        {
            if (SameOrUnder(protectedDir, full))
                throw new InvalidOperationException("存档目录不能是用户家目录、常用个人目录或系统目录：" + full);
        }
        foreach (string systemDir in SystemDirectories())
        {
            if (SameOrUnder(full, systemDir))
                throw new InvalidOperationException("存档目录不能位于系统目录或程序目录内：" + full);
        }

        if (Directory.Exists(full))
        {
            if (Fs.Exists(Path.Combine(full, "Darkwood.exe")) ||
                Fs.Exists(Path.Combine(full, "winhttp.dll")) ||
                Fs.Exists(Path.Combine(full, "BepInEx")) ||
                Fs.Exists(Path.Combine(full, "doorstop_config.ini")))
                throw new InvalidOperationException("存档目录疑似游戏目录，拒绝将其设为存档目录：" + full);
        }

        saves = full;
    }

    private static List<string> ProtectedDirectories()
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return;
            try
            {
                string normalized = TrimPath(Path.GetFullPath(raw!));
                if (IsDriveRoot(normalized)) return;
                if (seen.Add(normalized)) result.Add(normalized);
            }
            catch
            {
                // 忽略无效的环境路径
            }
        }

        Add(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        Add(Environment.GetEnvironmentVariable("USERPROFILE"));
        Add(Environment.GetFolderPath(Environment.SpecialFolder.Desktop));
        Add(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
        Add(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
        Add(Environment.GetFolderPath(Environment.SpecialFolder.MyMusic));
        Add(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures));
        Add(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos));
        Add(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));
        Add(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
        Add(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData));
        Add(Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory));
        Add(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
        Add(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86));
        Add(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
        Add(Environment.GetFolderPath(Environment.SpecialFolder.System));
        Add(Environment.GetEnvironmentVariable("PUBLIC"));

        string userProfile = UserProfileDir();
        if (userProfile.Length > 0)
        {
            Add(JoinUnderUserProfile(userProfile, "Downloads"));
            Add(JoinUnderUserProfile(userProfile, "AppData"));
            Add(JoinUnderUserProfile(userProfile, "AppData", "LocalLow"));
        }
        return result;
    }

    private static List<string> SystemDirectories()
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Environment.SpecialFolder[] folders =
        {
            Environment.SpecialFolder.Windows,
            Environment.SpecialFolder.System,
            Environment.SpecialFolder.SystemX86,
            Environment.SpecialFolder.ProgramFiles,
            Environment.SpecialFolder.ProgramFilesX86,
            Environment.SpecialFolder.CommonApplicationData
        };
        foreach (Environment.SpecialFolder folder in folders)
        {
            string raw;
            try { raw = Environment.GetFolderPath(folder); } catch { raw = ""; }
            if (string.IsNullOrWhiteSpace(raw)) continue;
            try
            {
                string normalized = TrimPath(Path.GetFullPath(raw));
                if (IsDriveRoot(normalized)) continue;
                if (seen.Add(normalized)) result.Add(normalized);
            }
            catch
            {
                // 忽略无效的环境路径
            }
        }
        return result;
    }

    private static string UserProfileDir()
    {
        string raw = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(raw))
            raw = Environment.GetEnvironmentVariable("USERPROFILE") ?? "";
        if (string.IsNullOrWhiteSpace(raw)) return "";
        try
        {
            return TrimPath(Path.GetFullPath(raw));
        }
        catch
        {
            return "";
        }
    }

    private static string JoinUnderUserProfile(string userProfile, params string[] parts)
    {
        string current = userProfile;
        foreach (string part in parts) current = Path.Combine(current, part);
        return TrimPath(Path.GetFullPath(current));
    }

    private static string RequireExistingPathText(string raw, string label)
    {
        if (string.IsNullOrWhiteSpace(raw) || !Path.IsPathFullyQualified(raw))
            throw new InvalidOperationException(label + "不是有效的绝对路径：" + raw);
        try
        {
            return TrimPath(Path.GetFullPath(raw));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new InvalidOperationException(label + "无效：" + raw, ex);
        }
    }

    private static string NormalizeAbsolute(string? path, string label)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new InvalidOperationException(label + "不能为空。");
        if (path!.IndexOf('\0') >= 0)
            throw new InvalidOperationException(label + "包含非法空字符。");
        if (!Path.IsPathFullyQualified(path))
            throw new InvalidOperationException(label + "必须是绝对路径：" + path);

        string full;
        try
        {
            full = TrimPath(Path.GetFullPath(path));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new InvalidOperationException(label + "无效：" + path, ex);
        }
        Fs.Guard(full);
        return full;
    }

    private static string TrimPath(string path)
    {
        string full = Path.GetFullPath(path);
        string root = Path.GetPathRoot(full) ?? "";
        if (root.Length > 0 && full.Length > root.Length)
            full = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return full;
    }

    private static bool IsDriveRoot(string path)
    {
        try
        {
            string full = TrimPath(path);
            string root = Path.GetPathRoot(full) ?? "";
            if (root.Length == 0) return false;
            return string.Equals(full, TrimPath(root), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static bool SameOrUnder(string candidate, string ancestor)
    {
        if (string.IsNullOrEmpty(candidate) || string.IsNullOrEmpty(ancestor)) return false;
        string c;
        string a;
        try
        {
            c = TrimPath(candidate);
            a = TrimPath(ancestor);
        }
        catch
        {
            return false;
        }
        if (string.Equals(c, a, StringComparison.OrdinalIgnoreCase)) return true;
        string prefix = a.EndsWith("\\", StringComparison.Ordinal) ? a : a + "\\";
        return c.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private static bool PathEquals(string left, string right)
    {
        try
        {
            return string.Equals(TrimPath(left), TrimPath(right), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static string RelativeSlash(string root, string full)
    {
        string rel;
        try
        {
            rel = Path.GetRelativePath(root, full);
        }
        catch
        {
            return "";
        }
        if (string.IsNullOrEmpty(rel) || rel == "." || rel == ".." ||
            rel.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
            rel.StartsWith("../", StringComparison.Ordinal) ||
            Path.IsPathRooted(rel))
            return "";
        return rel.Replace('\\', '/');
    }

    private static void GuardRelative(string rel, string full)
    {
        if (string.IsNullOrEmpty(rel))
            throw new InvalidOperationException("文件相对路径无效：" + full);
        foreach (string part in rel.Split('/'))
        {
            if (part.Length == 0 || part == "." || part == "..")
                throw new InvalidOperationException("文件相对路径越界或包含空段：" + full);
        }
    }

    private static string CombineUnder(string root, string relSlash)
    {
        string rootFull = TrimPath(Path.GetFullPath(root));
        string current = rootFull;
        foreach (string part in relSlash.Split('/'))
        {
            if (part.Length == 0) continue;
            if (part == "." || part == "..")
                throw new InvalidOperationException("相对路径包含非法段：" + relSlash);
            current = Path.Combine(current, part);
        }
        string full = TrimPath(Path.GetFullPath(current));
        if (!SameOrUnder(full, rootFull) || string.Equals(full, rootFull, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("相对路径越界：" + relSlash);
        return full;
    }

    private bool CopyModeActive()
    {
        if (S.ForceCopy) return true;
        string mode = S.Mode ?? "";
        if (string.Equals(mode, "copy", StringComparison.OrdinalIgnoreCase)) return true;
        if (string.Equals(mode, "link", StringComparison.OrdinalIgnoreCase)) return false;
        string game = S.Game ?? "";
        if (string.IsNullOrWhiteSpace(game) || !Path.IsPathFullyQualified(game))
            return false;
        try
        {
            // 与 Activate 的 linkMode 判定保持一致：游戏卷或管理器根卷任一不支持 junction 即为复制模式。
            return !Links.Supports(game) || !Links.Supports(L.Root);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("无法判断游戏或管理器所在卷是否支持 junction：" + ex.Message, ex);
        }
    }

    private static void GuardDirectory(string dir, string label)
    {
        Fs.Guard(dir);
        if (Fs.Exists(dir) && !Directory.Exists(dir))
            throw new InvalidOperationException(label + "不是目录：" + dir);
        if (!Directory.Exists(dir))
            throw new InvalidOperationException(label + "不存在：" + dir);
        Fs.Guard(dir);
    }

    private static void EnsureDirectoryGuarded(string dir)
    {
        Fs.Guard(dir);
        if (Directory.Exists(dir)) return;
        if (Fs.Exists(dir))
            throw new InvalidOperationException("路径被文件或异常链接占用，无法创建目录：" + dir);
        string? parent = Path.GetDirectoryName(dir);
        if (!string.IsNullOrEmpty(parent) && !IsDriveRoot(parent))
            EnsureDirectoryGuarded(parent);
        try
        {
            Directory.CreateDirectory(dir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            throw new InvalidOperationException("创建目录失败：" + dir + "：" + ex.Message, ex);
        }
        Fs.Guard(dir);
        if (!Directory.Exists(dir))
            throw new InvalidOperationException("目录创建后不可用：" + dir);
    }

    private void EnsureSyncBase(string syncBase, ref bool created)
    {
        if (created) return;
        EnsureDirectoryGuarded(syncBase);
        created = true;
    }

    private static void CopyNewFile(string sourceFile, string destFile)
    {
        Fs.Guard(sourceFile);
        Fs.Guard(destFile);
        if (!Fs.Exists(sourceFile) || !File.Exists(sourceFile))
            throw new InvalidOperationException("复制源文件不存在或不是普通文件：" + sourceFile);
        if (Fs.Exists(destFile))
            throw new InvalidOperationException("复制目标已存在，拒绝覆盖：" + destFile);
        string sourceHash = Fs.Hash(sourceFile);
        try
        {
            Fs.Copy(sourceFile, destFile);
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("复制文件失败：" + sourceFile + " -> " + destFile + "：" + ex.Message, ex);
        }
        Fs.Guard(destFile);
        string destHash = Fs.Hash(destFile);
        if (!string.Equals(sourceHash, destHash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("复制文件后哈希校验不一致：" + sourceFile + " -> " + destFile);
    }

    private static void OverwriteFileAtomic(string sourceFile, string destFile)
    {
        Fs.Guard(sourceFile);
        Fs.Guard(destFile);
        if (!Fs.Exists(sourceFile) || !File.Exists(sourceFile))
            throw new InvalidOperationException("复制源文件不存在或不是普通文件：" + sourceFile);
        string? dir = Path.GetDirectoryName(destFile);
        if (string.IsNullOrEmpty(dir))
            throw new InvalidOperationException("复制目标路径无效：" + destFile);
        EnsureDirectoryGuarded(dir);
        Fs.Guard(destFile);
        if (Fs.Exists(destFile) && !File.Exists(destFile))
            throw new InvalidOperationException("复制目标不是普通文件，拒绝覆盖：" + destFile);

        string sourceHash = Fs.Hash(sourceFile);
        string temp = Path.Combine(dir, ".dmm-sync-" + Guid.NewGuid().ToString("N") + ".tmp");
        Fs.Guard(temp);
        if (Fs.Exists(temp))
            throw new InvalidOperationException("临时文件路径已存在：" + temp);
        try
        {
            using (var input = new FileStream(sourceFile, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.SequentialScan))
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.SequentialScan))
            {
                input.CopyTo(output, 81920);
                output.Flush(flushToDisk: true);
            }
            Fs.Guard(temp);
            string tempHash = Fs.Hash(temp);
            if (!string.Equals(tempHash, sourceHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("复制校验失败（哈希不一致）：" + sourceFile + " -> " + destFile);
            Fs.Guard(destFile);
            File.Move(temp, destFile, true);
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            throw new InvalidOperationException("原子覆盖文件失败：" + destFile + "：" + ex.Message, ex);
        }
        finally
        {
            try
            {
                if (Fs.Exists(temp) && File.Exists(temp)) File.Delete(temp);
            }
            catch
            {
                // 清理自身临时文件失败不得覆盖原始结果。
            }
        }
    }

    private static string ReadTextFile(string path, string label)
    {
        Fs.Guard(path);
        if (!Fs.Exists(path) || !File.Exists(path))
            throw new InvalidOperationException(label + "不存在或不是普通文件：" + path);
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.SequentialScan);
            if (stream.Length > 1024 * 1024)
                throw new InvalidOperationException(label + "过大（超过 1MB）：" + path);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            return reader.ReadToEnd();
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            throw new InvalidOperationException("读取" + label + "失败：" + path + "：" + ex.Message, ex);
        }
    }

    private bool HasPendingActivationTxn(out string logPath)
    {
        logPath = Path.Combine(L.Backups, "activation.txn.json");
        Fs.Guard(L.Backups);
        Fs.Guard(logPath);
        if (Directory.Exists(logPath))
            throw new InvalidOperationException("激活事务日志路径是目录：" + logPath);
        return Fs.Exists(logPath);
    }

    private bool HasPendingRestoreTxn()
    {
        string savesDir = L.SavesDir;
        Fs.Guard(savesDir);
        if (Fs.Exists(savesDir) && !Directory.Exists(savesDir))
            throw new InvalidOperationException("快照存储路径被文件或异常链接占用：" + savesDir);
        if (!Directory.Exists(savesDir)) return false;
        string txnPath = Path.Combine(savesDir, RestoreTxnFileName);
        Fs.Guard(txnPath);
        if (Fs.Exists(txnPath) && Directory.Exists(txnPath))
            throw new InvalidOperationException("事务日志路径异常：" + txnPath);
        if (!Fs.Exists(txnPath)) return false;
        if (!File.Exists(txnPath)) return true;

        string text = ReadTextFile(txnPath, "存档恢复事务日志");
        using JsonDocument doc = JsonDocument.Parse(text);
        if (doc.RootElement.ValueKind != JsonValueKind.Object) return true;
        if (doc.RootElement.TryGetProperty("phase", out JsonElement phase) && phase.ValueKind == JsonValueKind.String)
        {
            string value = phase.GetString() ?? "";
            return !(string.Equals(value, "completed", StringComparison.Ordinal) ||
                     string.Equals(value, "aborted", StringComparison.Ordinal));
        }
        return true;
    }
}
