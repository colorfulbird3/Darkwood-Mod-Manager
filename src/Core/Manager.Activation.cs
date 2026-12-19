#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Dmm;

public sealed partial class Manager
{
    private const int ActivationTxnVersionValue = 1;
    private const string ActivationLogFileName = "activation.txn.json";
    private const string ActivationWorkFolderName = "activation";
    private const string ActivationPhasePrepared = "prepared";
    private const string ActivationPhaseSwitching = "switching";
    private const string ActivationPhaseProfile = "profile";
    private const string ActivationPhasePlugins = "plugins";
    private const string ActivationPhaseConfig = "config";
    private const string ActivationPhaseCommitted = "committed";

    private static readonly HashSet<string> ActivationTxnKeySet = new(StringComparer.Ordinal)
    {
        "version", "txnId", "reason", "phase", "profileName", "profileDir", "stageDir", "workDir",
        "oldProfileDir", "oldPluginsBackup", "oldConfigBackup", "game", "pluginsDir", "configDir",
        "profileExistedBefore", "oldProfileHash",
        "pluginsKindBefore", "pluginsLinkTargetBefore", "pluginsHashBefore",
        "configKindBefore", "configLinkTargetBefore", "configHashBefore",
        "linkMode", "snapshotId", "currentBackupId", "targetBackupId",
        "newProfileHash", "newPluginsHash", "newConfigHash",
        "oldManaged", "oldActive", "oldPrevious", "oldMode", "createdUtc", "digest"
    };

    public Action<string>? Fault { get; set; }

    private void Activate(Profile p, string reason, string? sourceDir = null, bool repair = false)
    {
        if (p is null) throw new InvalidOperationException("配置不能为空。");
        if (L is null || S is null) throw new InvalidOperationException("管理器尚未初始化。");
        string safeReason = (reason ?? "").Trim();
        if (safeReason.Length == 0) throw new InvalidOperationException("激活原因不能为空。");

        Fs.Guard(L.Root);
        RecoverActivation();

        bool oldManaged = S.Managed;
        string oldActive = S.Active ?? "";
        string oldPrevious = S.Previous ?? "";
        string oldMode = S.Mode ?? "";

        if (!oldManaged && !string.Equals(safeReason, "adopt", StringComparison.Ordinal))
            throw new InvalidOperationException("游戏尚未接管，仅允许以 adopt 首次接管。");
        if (oldManaged && string.Equals(safeReason, "adopt", StringComparison.Ordinal))
            throw new InvalidOperationException("游戏已接管，不能重复执行 adopt。");

        string rawName = p.Name ?? "";
        string profileName = Fs.Name(rawName);
        if (!string.Equals(profileName, rawName, StringComparison.Ordinal))
            throw new InvalidOperationException("配置名称无效：" + rawName);
        if (repair && (!oldManaged || string.IsNullOrWhiteSpace(oldActive) ||
            !string.Equals(oldActive, profileName, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("修复模式仅允许重建当前活动配置。");

        string game = ActivationRequireGame();
        string saves = ActivationRequireSaves(game);
        string profileDir = L.ProfileDir(profileName);

        List<Finding> validation = Checks.Validate(L, p) ?? new List<Finding>();
        List<Finding> validationErrors = validation
            .Where(f => f is not null && string.Equals(f.Level, "error", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (validationErrors.Count > 0)
            throw new InvalidOperationException("配置校验失败：" + string.Join("；", validationErrors.Select(f => f.Message)));

        string? extraConfigSource = ActivationResolveSourceConfig(sourceDir);

        string bepInExDir = Path.Combine(game, "BepInEx");
        string pluginsDir = Path.Combine(bepInExDir, "plugins");
        string configDir = Path.Combine(bepInExDir, "config");
        ActivationTargetInfo pluginsState = ActivationInspect(pluginsDir);
        ActivationTargetInfo configState = ActivationInspect(configDir);

        string expectedOldPluginsLink = "";
        string expectedOldConfigLink = "";
        string oldActiveName = "";
        if (oldManaged && !string.IsNullOrWhiteSpace(oldActive))
        {
            oldActiveName = Fs.Name(oldActive);
            expectedOldPluginsLink = Path.Combine(L.ProfileDir(oldActiveName), "plugins");
            expectedOldConfigLink = Path.Combine(L.ProfileDir(oldActiveName), "config");
        }
        if (pluginsState.Kind == "link")
        {
            if (expectedOldPluginsLink.Length == 0 || !ActivationPathEq(pluginsState.LinkTarget, expectedOldPluginsLink))
                throw new InvalidOperationException("游戏 BepInEx/plugins 是指向未知目标的链接，拒绝激活：" + pluginsState.LinkTarget);
            if (!Directory.Exists(pluginsState.LinkTarget))
                throw new InvalidOperationException("游戏 BepInEx/plugins 链接目标缺失：" + pluginsState.LinkTarget);
        }
        if (configState.Kind == "link")
        {
            if (expectedOldConfigLink.Length == 0 || !ActivationPathEq(configState.LinkTarget, expectedOldConfigLink))
                throw new InvalidOperationException("游戏 BepInEx/config 是指向未知目标的链接，拒绝激活：" + configState.LinkTarget);
            Fs.Guard(configState.LinkTarget);
            if (!Directory.Exists(configState.LinkTarget))
                throw new InvalidOperationException("游戏 BepInEx/config 链接目标缺失：" + configState.LinkTarget);
        }

        bool switching = oldManaged && !string.Equals(oldActiveName, profileName, StringComparison.OrdinalIgnoreCase);
        // A link already points into the outgoing profile. In copy mode persist
        // edits there before taking its backup, never overlay them on the target.
        if (switching && configState.Kind == "dir" && CopyModeActive())
            SyncCopy();
        ActivationTargetInfo profileState = ActivationInspect(profileDir);
        if (profileState.Kind == "link")
            throw new InvalidOperationException("配置档案目录是链接或重解析点，拒绝激活：" + profileDir);
        if (profileState.Kind != "dir" && profileState.Kind != "missing")
            throw new InvalidOperationException("配置档案路径状态异常：" + profileDir);

        string oldProfilePluginsHash = "";
        string oldProfileConfigHash = "";
        if (repair && profileState.Kind == "dir")
        {
            ActivationTargetInfo oldPluginsTree = ActivationInspect(Path.Combine(profileDir, "plugins"));
            if (oldPluginsTree.Kind != "dir")
                throw new InvalidOperationException("当前活动配置 plugins 目录无效，无法修复：" + profileDir);
            oldProfilePluginsHash = oldPluginsTree.Hash;
            ActivationTargetInfo oldConfigTree = ActivationInspect(Path.Combine(profileDir, "config"));
            if (oldConfigTree.Kind != "dir")
                throw new InvalidOperationException("当前活动配置 config 目录无效，无法修复：" + profileDir);
            oldProfileConfigHash = oldConfigTree.Hash;
        }

        bool linkMode = !S.ForceCopy && Links.Supports(game) && Links.Supports(L.Root);

        string currentBackupId = "";
        string targetBackupId = "";
        if (oldManaged && oldActiveName.Length > 0)
        {
            string oldDir = L.ProfileDir(oldActiveName);
            if (!Directory.Exists(oldDir))
                throw new InvalidOperationException("当前活动配置目录不存在，无法继续激活：" + oldDir);
            ProfileBackup currentBackup = Profiles.Backup(L, oldActiveName);
            currentBackupId = currentBackup.Id;
            Log("activation backup current profile=" + oldActiveName + " backup=" + currentBackupId);
        }
        if (profileState.Kind == "dir" &&
            !(oldManaged && string.Equals(profileName, oldActiveName, StringComparison.OrdinalIgnoreCase)))
        {
            ProfileBackup targetBackup = Profiles.Backup(L, profileName);
            targetBackupId = targetBackup.Id;
            Log("activation backup target profile=" + profileName + " backup=" + targetBackupId);
        }

        Snapshot snapshot = Vault.Take(L, saves, "激活前快照：" + safeReason);
        Log("activation snapshot=" + snapshot.Id + " reason=" + safeReason + " profile=" + profileName);

        string txnId = ActivationNewTxnId();
        string logPath = ActivationLogPath();
        if (Fs.Exists(logPath))
            throw new InvalidOperationException("存在未完成或异常的激活事务日志，请先执行 Recover：" + logPath);
        string workDir = Path.Combine(L.Backups, ActivationWorkFolderName, txnId);
        string oldProfileDir = Path.Combine(workDir, "old-profile");
        string oldPluginsBackup = Path.Combine(workDir, "original-plugins");
        string oldConfigBackup = Path.Combine(workDir, "original-config");
        string stageDir = Path.Combine(L.Temp, "activation-" + txnId + "-profile");
        if (Fs.Exists(workDir)) throw new InvalidOperationException("事务工作目录已存在，拒绝覆盖：" + workDir);
        if (Fs.Exists(stageDir)) throw new InvalidOperationException("事务临时目录已存在，拒绝覆盖：" + stageDir);

        bool stageCreated = false;
        bool stageMoved = false;
        string oldProfileHash = profileState.Kind == "dir" ? profileState.Hash : "";
        string newProfileHash = "";
        string newPluginsHash = "";
        string newConfigHash = "";
        JsonObject txnObj = new JsonObject();

        try
        {
            ActivationEnsureDirectory(L.Profiles);
            ActivationEnsureDirectory(L.Backups);
            ActivationEnsureDirectory(Path.Combine(L.Backups, ActivationWorkFolderName));
            ActivationEnsureDirectory(workDir);
            ActivationEnsureDirectory(L.Temp);
            ActivationEnsureDirectory(stageDir);
            stageCreated = true;

            string stageProfileJson = Path.Combine(stageDir, "profile.json");
            string stageLockJson = Path.Combine(stageDir, "lock.json");
            string stagePlugins = Path.Combine(stageDir, "plugins");
            string stageConfig = Path.Combine(stageDir, "config");

            Fs.Write(stageProfileJson, p);
            Profile stagedProfile = Fs.Read<Profile>(stageProfileJson);
            if (stagedProfile is null || !string.Equals(stagedProfile.Name, profileName, StringComparison.Ordinal))
                throw new InvalidOperationException("重建配置档案 profile.json 回读核验失败。");

            string lockJson = Checks.Lock(p);
            if (string.IsNullOrWhiteSpace(lockJson))
                throw new InvalidOperationException("生成的 lock.json 为空。");
            if (!Checks.SameLock(lockJson, Checks.Lock(stagedProfile)))
                throw new InvalidOperationException("重建配置档案 profile.json 与内存配置不一致。");
            ActivationWriteTextFile(stageLockJson, lockJson);
            string lockBack = File.ReadAllText(stageLockJson, Encoding.UTF8);
            if (!Checks.SameLock(lockJson, lockBack))
                throw new InvalidOperationException("重建配置档案 lock.json 回读核验失败。");

            Checks.Assemble(L, p, stagePlugins);
            if (!Directory.Exists(stagePlugins))
                throw new InvalidOperationException("重建配置档案 plugins 目录失败。");
            List<Finding> drift = Checks.Drift(L, p, stagePlugins) ?? new List<Finding>();
            List<Finding> driftErrors = drift
                .Where(f => f is not null && string.Equals(f.Level, "error", StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (driftErrors.Count > 0)
                throw new InvalidOperationException("重建插件目录哈希校验失败：" + string.Join("；", driftErrors.Select(f => f.Message)));

            ActivationEnsureDirectory(stageConfig);
            if (profileState.Kind == "dir")
            {
                string oldProfileConfig = Path.Combine(profileDir, "config");
                if (Fs.Exists(oldProfileConfig))
                {
                    ActivationTargetInfo baseConfigState = ActivationInspect(oldProfileConfig);
                    if (baseConfigState.Kind != "dir")
                        throw new InvalidOperationException("配置档案 config 不是普通目录，拒绝读取：" + oldProfileConfig);
                    ActivationCopyOverlay(oldProfileConfig, stageConfig);
                }
            }
            if (!switching && configState.Kind == "dir")
            {
                ActivationCopyOverlay(configDir, stageConfig);
            }
            else if (!switching && configState.Kind == "link")
            {
                ActivationCopyOverlay(configState.LinkTarget, stageConfig);
            }
            if (extraConfigSource is not null)
                ActivationCopyOverlay(extraConfigSource, stageConfig);

            Fs.Files(stageDir);
            newProfileHash = Fs.Tree(stageDir);
            newPluginsHash = Fs.Tree(stagePlugins);
            newConfigHash = Fs.Tree(stageConfig);
            if (!ActivationIsSha256(newProfileHash) || !ActivationIsSha256(newPluginsHash) || !ActivationIsSha256(newConfigHash))
                throw new InvalidOperationException("重建配置档案哈希格式无效。");

            if (repair && linkMode)
            {
                if (pluginsState.Kind == "dir" &&
                    !string.Equals(pluginsState.Hash, oldProfilePluginsHash, StringComparison.Ordinal) &&
                    !string.Equals(pluginsState.Hash, newPluginsHash, StringComparison.Ordinal))
                    throw new InvalidOperationException("修复模式拒绝替换非己方或外来插件目录：" + pluginsDir);
                if (configState.Kind == "dir" &&
                    !string.Equals(configState.Hash, oldProfileConfigHash, StringComparison.Ordinal) &&
                    !string.Equals(configState.Hash, newConfigHash, StringComparison.Ordinal))
                    throw new InvalidOperationException("修复模式拒绝替换非己方或外来配置目录：" + configDir);
            }

            txnObj = ActivationBuildTxn(
                txnId, safeReason, profileName, profileDir, stageDir, workDir,
                oldProfileDir, oldPluginsBackup, oldConfigBackup,
                game, pluginsDir, configDir,
                profileState.Kind == "dir", oldProfileHash,
                pluginsState, configState, linkMode,
                snapshot.Id, currentBackupId, targetBackupId,
                newProfileHash, newPluginsHash, newConfigHash,
                oldManaged, oldActive, oldPrevious, oldMode);

            ActivationWriteTxn(txnObj);
            Log("activation prepared txn=" + txnId + " profile=" + profileName + " reason=" + safeReason +
                " linkMode=" + (linkMode ? "1" : "0") +
                " profiles=" + (profileState.Kind == "dir" ? "dir" : "missing") +
                " plugins=" + pluginsState.Kind + " config=" + configState.Kind);
        }
        catch (Exception ex)
        {
            if (stageCreated && !stageMoved)
            {
                try { ActivationDeleteOwnedDir(stageDir, null); } catch { }
            }
            try
            {
                if (!Fs.Exists(logPath) && Directory.Exists(workDir) &&
                    !Directory.EnumerateFileSystemEntries(workDir).Any())
                    Directory.Delete(workDir, false);
            }
            catch { }
            Log("activation prepare failed profile=" + profileName + " reason=" + safeReason + " error=" + ex.Message);
            if (ex is InvalidOperationException) throw;
            throw new InvalidOperationException("激活准备失败：" + ex.Message, ex);
        }

        bool settingsPublished = false;
        try
        {
            ActivationUpdateTxnPhase(txnObj, ActivationPhaseSwitching);

            if (profileState.Kind == "dir")
            {
                if (Fs.Exists(oldProfileDir))
                    throw new InvalidOperationException("旧配置归档目录已存在，拒绝覆盖：" + oldProfileDir);
                if (!Directory.Exists(profileDir))
                    throw new InvalidOperationException("配置档案目录在提交前消失：" + profileDir);
                try { Fs.MoveDir(profileDir, oldProfileDir); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                { throw new InvalidOperationException("归档旧配置档案失败：" + ex.Message, ex); }
                Fs.Guard(oldProfileDir);
                if (!Directory.Exists(oldProfileDir) ||
                    !string.Equals(Fs.Tree(oldProfileDir), oldProfileHash, StringComparison.Ordinal))
                    throw new InvalidOperationException("旧配置档案归档后哈希校验失败：" + oldProfileDir);
            }
            else if (Fs.Exists(profileDir))
            {
                throw new InvalidOperationException("配置档案路径在提交前出现，拒绝覆盖：" + profileDir);
            }
            if (Fs.Exists(profileDir))
                throw new InvalidOperationException("配置档案目标路径被占用，拒绝提交：" + profileDir);
            try { Fs.MoveDir(stageDir, profileDir); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            { throw new InvalidOperationException("提交新配置档案失败：" + ex.Message, ex); }
            stageMoved = true;
            Fs.Guard(profileDir);
            if (!Directory.Exists(profileDir) ||
                !string.Equals(Fs.Tree(profileDir), newProfileHash, StringComparison.Ordinal))
                throw new InvalidOperationException("新配置档案提交后哈希校验失败：" + profileDir);
            ActivationUpdateTxnPhase(txnObj, ActivationPhaseProfile);
            Log("activation profile committed txn=" + txnId + " profile=" + profileName);

            ActivationRemoveOrMoveOld(pluginsDir, pluginsState, oldPluginsBackup, "plugins");
            string newPluginsLink = Path.Combine(profileDir, "plugins");
            if (linkMode)
            {
                Links.Create(pluginsDir, newPluginsLink);
                if (!Links.Matches(pluginsDir, newPluginsLink))
                    throw new InvalidOperationException("新 plugins junction 校验失败：" + pluginsDir);
            }
            else
            {
                Fs.Copy(newPluginsLink, pluginsDir);
                if (!string.Equals(Fs.Tree(pluginsDir), newPluginsHash, StringComparison.Ordinal))
                    throw new InvalidOperationException("复制模式 plugins 提交后哈希校验失败：" + pluginsDir);
            }
            ActivationUpdateTxnPhase(txnObj, ActivationPhasePlugins);
            Log("activation plugins switched txn=" + txnId + " mode=" + (linkMode ? "link" : "copy"));

            Action<string>? fault = Fault;
            if (fault is not null) fault("after-plugins");

            ActivationRemoveOrMoveOld(configDir, configState, oldConfigBackup, "config");
            string newConfigLink = Path.Combine(profileDir, "config");
            if (linkMode)
            {
                Links.Create(configDir, newConfigLink);
                if (!Links.Matches(configDir, newConfigLink))
                    throw new InvalidOperationException("新 config junction 校验失败：" + configDir);
            }
            else
            {
                Fs.Copy(newConfigLink, configDir);
                if (!string.Equals(Fs.Tree(configDir), newConfigHash, StringComparison.Ordinal))
                    throw new InvalidOperationException("复制模式 config 提交后哈希校验失败：" + configDir);
            }
            ActivationUpdateTxnPhase(txnObj, ActivationPhaseConfig);
            Log("activation config switched txn=" + txnId + " mode=" + (linkMode ? "link" : "copy"));

            string newPrevious = oldManaged && oldActiveName.Length > 0 &&
                !string.Equals(oldActiveName, profileName, StringComparison.OrdinalIgnoreCase)
                ? oldActiveName
                : oldPrevious;
            string newMode = linkMode ? "link" : "copy";
            S.Managed = true;
            S.Active = profileName;
            S.Mode = newMode;
            S.Previous = newPrevious;
            Save();
            settingsPublished = true;

            try
            {
                ActivationUpdateTxnPhase(txnObj, ActivationPhaseCommitted);
                ActivationDeleteLogFile();
            }
            catch (Exception postEx)
            {
                Log("activation post-commit cleanup pending txn=" + txnId + " error=" + postEx.Message);
            }
            ActivationCleanupStageIfOwned(txnObj);
            Log("activation committed txn=" + txnId + " profile=" + profileName + " previous=" + newPrevious +
                " mode=" + newMode + " snapshot=" + snapshot.Id);
        }
        catch (Exception ex)
        {
            if (settingsPublished)
            {
                Log("activation committed but post step failed txn=" + txnId + " error=" + ex.Message);
                throw new InvalidOperationException("激活已发布设置但收尾失败：" + ex.Message, ex);
            }

            S.Managed = oldManaged;
            S.Active = oldActive;
            S.Previous = oldPrevious;
            S.Mode = oldMode;

            string rollbackError = "";
            try
            {
                if (Fs.Exists(logPath))
                {
                    JsonObject diskTxn = ActivationReadValidatedTxn();
                    ActivationRollback(diskTxn);
                    ActivationDeleteLogFile();
                    ActivationCleanupStageIfOwned(diskTxn);
                }
                else if (stageCreated && !stageMoved)
                {
                    ActivationDeleteOwnedDir(stageDir, null);
                }
            }
            catch (Exception rbEx)
            {
                rollbackError = rbEx.Message;
            }

            if (rollbackError.Length > 0)
            {
                Log("activation failed and rollback incomplete txn=" + txnId + " error=" + ex.Message +
                    " rollback=" + rollbackError);
                throw new InvalidOperationException(
                    "激活失败且回滚未完成，请执行 Recover 重试：" + ex.Message + "；回滚错误：" + rollbackError, ex);
            }
            Log("activation failed and rolled back txn=" + txnId + " profile=" + profileName + " error=" + ex.Message);
            throw new InvalidOperationException("激活失败，已回滚到原状态：" + ex.Message, ex);
        }
    }

    public void Recover()
    {
        Locked<int>(() =>
        {
            RecoverActivation();
            if (S is not null && !string.IsNullOrWhiteSpace(S.Saves))
                Vault.Recover(L, S.Saves);
            return 0;
        });
    }

    public void RepairLinks()
    {
        Locked<int>(() =>
        {
            Ready();
            ActivationRepairLinksCore();
            return 0;
        });
    }

    private void RecoverActivation()
    {
        string logPath = ActivationLogPath();
        Fs.Guard(logPath);
        if (!Fs.Exists(logPath)) return;
        if (Directory.Exists(logPath) || !File.Exists(logPath))
            throw new InvalidOperationException("激活事务日志路径异常，拒绝继续：" + logPath);

        JsonObject txn = ActivationReadValidatedTxn();
        ActivationGuardTxnDiskPaths(txn);

        string txnId = ActivationTxnString(txn, "txnId");
        string phase = ActivationTxnString(txn, "phase");
        string profileName = ActivationTxnString(txn, "profileName");
        bool oldManaged = ActivationTxnBool(txn, "oldManaged");
        string oldActive = ActivationTxnString(txn, "oldActive", true);
        string oldPrevious = ActivationTxnString(txn, "oldPrevious", true);
        string oldMode = ActivationTxnString(txn, "oldMode", true);
        bool linkMode = ActivationTxnBool(txn, "linkMode");
        string newMode = linkMode ? "link" : "copy";
        string newPrevious = oldManaged && oldActive.Length > 0 &&
            !string.Equals(oldActive, profileName, StringComparison.OrdinalIgnoreCase)
            ? oldActive
            : oldPrevious;

        bool matchesOld = ActivationSettingsMatch(oldManaged, oldActive, oldPrevious, oldMode);
        bool matchesNew = ActivationSettingsMatch(true, profileName, newPrevious, newMode);

        if (string.Equals(phase, ActivationPhaseCommitted, StringComparison.Ordinal))
        {
            if (!matchesNew)
                throw new InvalidOperationException("激活事务日志已提交但设置状态不一致，拒绝自动恢复（txn=" + txnId + "）。");
            if (!ActivationLiveMatchesNew(txn))
                throw new InvalidOperationException("激活事务日志已提交但落盘状态不一致，拒绝清理日志（txn=" + txnId + "）。");
            ActivationFinalizeRecoveredTxn(txn);
            return;
        }

        if (matchesNew && !matchesOld)
        {
            if (!ActivationLiveMatchesNew(txn))
                throw new InvalidOperationException("设置已发布但落盘状态与事务记录不一致，拒绝自动处理（txn=" + txnId + "）。");
            ActivationFinalizeRecoveredTxn(txn);
            return;
        }

        if (matchesOld)
        {
            if (matchesNew && ActivationLiveMatchesNew(txn))
            {
                ActivationFinalizeRecoveredTxn(txn);
                return;
            }
            ActivationRollback(txn);
            ActivationDeleteLogFile();
            ActivationCleanupStageIfOwned(txn);
            Log("recover rolled back unfinished activation txn=" + txnId + " profile=" + profileName);
            return;
        }

        throw new InvalidOperationException("激活事务未完成且设置状态与日志记录不一致，拒绝自动恢复（txn=" + txnId + "）。");
    }

    private void ActivationRepairLinksCore()
    {
        RecoverActivation();
        if (!S.Managed)
            throw new InvalidOperationException("游戏尚未接管，不能修复链接。");
        string game = ActivationRequireGame();
        string saves = ActivationRequireSaves(game);
        string activeRaw = S.Active ?? "";
        if (string.IsNullOrWhiteSpace(activeRaw))
            throw new InvalidOperationException("已接管但未设置活动配置，无法修复链接。");
        string activeName = Fs.Name(activeRaw);
        if (!string.Equals(activeName, activeRaw, StringComparison.Ordinal))
            throw new InvalidOperationException("活动配置名称无效：" + activeRaw);
        Profile p = Profiles.Load(L, activeName);
        List<Finding> validation = Checks.Validate(L, p) ?? new List<Finding>();
        List<Finding> validationErrors = validation
            .Where(f => f is not null && string.Equals(f.Level, "error", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (validationErrors.Count > 0)
            throw new InvalidOperationException("活动配置校验失败：" + string.Join("；", validationErrors.Select(f => f.Message)));

        string profileDir = L.ProfileDir(activeName);
        Fs.Guard(profileDir);
        if (!Directory.Exists(profileDir))
            throw new InvalidOperationException("活动配置目录不存在：" + profileDir);
        if (!File.Exists(Path.Combine(profileDir, "profile.json")))
            throw new InvalidOperationException("活动配置缺少 profile.json：" + profileDir);

        bool linkMode = !S.ForceCopy && Links.Supports(game) && Links.Supports(L.Root);
        string desiredMode = linkMode ? "link" : "copy";

        var actions = new List<ActivationRepairAction>();
        string[] subs = { "plugins", "config" };
        foreach (string sub in subs)
        {
            string profileSub = Path.Combine(profileDir, sub);
            Fs.Guard(profileSub);
            if (!Directory.Exists(profileSub))
                throw new InvalidOperationException("活动配置缺少 " + sub + " 目录：" + profileSub);
            string profileHash = Fs.Tree(profileSub);
            if (!ActivationIsSha256(profileHash))
                throw new InvalidOperationException("活动配置 " + sub + " 目录哈希无效。");
            string targetPath = Path.Combine(game, "BepInEx", sub);
            ActivationTargetInfo current = ActivationInspect(targetPath);
            if (current.Kind == "link")
            {
                if (!ActivationPathEq(current.LinkTarget, profileSub))
                    throw new InvalidOperationException("游戏 BepInEx/" + sub + " 是指向非活动配置的链接，拒绝自动修复：" + current.LinkTarget);
                if (linkMode)
                    continue;
                actions.Add(new ActivationRepairAction(sub, profileSub, targetPath, "link-to-copy", profileHash, ""));
            }
            else if (current.Kind == "dir")
            {
                if (!linkMode)
                    continue;
                if (!string.Equals(current.Hash, profileHash, StringComparison.Ordinal))
                    throw new InvalidOperationException("游戏 BepInEx/" + sub + " 是外来或已修改目录，拒绝自动修复（仅修复己方丢失或内容可证目录）。");
                actions.Add(new ActivationRepairAction(sub, profileSub, targetPath, "dir-to-link", profileHash, current.Hash));
            }
            else
            {
                actions.Add(new ActivationRepairAction(sub, profileSub, targetPath, linkMode ? "create-link" : "create-copy", profileHash, ""));
            }
        }

        if (actions.Count == 0)
        {
            if (!string.Equals(S.Mode ?? "", desiredMode, StringComparison.Ordinal))
            {
                string previousMode = S.Mode ?? "";
                S.Mode = desiredMode;
                try { Save(); }
                catch
                {
                    S.Mode = previousMode;
                    throw;
                }
            }
            Log("repair links noop profile=" + activeName + " mode=" + desiredMode);
            return;
        }

        Vault.Take(L, saves, "修复链接前快照：" + activeName);
        string repairId = ActivationNewTxnId();
        string backupRoot = Path.Combine(L.Backups, "repair", repairId);
        bool needBackupRoot = actions.Any(a => string.Equals(a.Action, "dir-to-link", StringComparison.Ordinal));
        if (needBackupRoot) ActivationEnsureDirectory(backupRoot);

        var executed = new List<KeyValuePair<ActivationRepairAction, string>>();
        string oldMode = S.Mode ?? "";
        bool modePublished = false;
        try
        {
            foreach (ActivationRepairAction action in actions)
            {
                if (string.Equals(action.Action, "create-link", StringComparison.Ordinal))
                {
                    Links.Create(action.Path, action.ProfileSub);
                    if (!Links.Matches(action.Path, action.ProfileSub))
                        throw new InvalidOperationException("创建 junction 后校验失败：" + action.Path);
                    executed.Add(new KeyValuePair<ActivationRepairAction, string>(action, ""));
                }
                else if (string.Equals(action.Action, "create-copy", StringComparison.Ordinal))
                {
                    Fs.Copy(action.ProfileSub, action.Path);
                    if (!string.Equals(Fs.Tree(action.Path), action.ProfileHash, StringComparison.Ordinal))
                        throw new InvalidOperationException("修复复制目录后哈希校验失败：" + action.Path);
                    executed.Add(new KeyValuePair<ActivationRepairAction, string>(action, ""));
                }
                else if (string.Equals(action.Action, "link-to-copy", StringComparison.Ordinal))
                {
                    Links.Remove(action.Path);
                    if (Fs.Exists(action.Path))
                        throw new InvalidOperationException("移除旧 junction 后路径仍存在：" + action.Path);
                    Fs.Copy(action.ProfileSub, action.Path);
                    if (!string.Equals(Fs.Tree(action.Path), action.ProfileHash, StringComparison.Ordinal))
                        throw new InvalidOperationException("链接转复制后哈希校验失败：" + action.Path);
                    executed.Add(new KeyValuePair<ActivationRepairAction, string>(action, ""));
                }
                else if (string.Equals(action.Action, "dir-to-link", StringComparison.Ordinal))
                {
                    string backupPath = Path.Combine(backupRoot, action.Sub);
                    if (Fs.Exists(backupPath))
                        throw new InvalidOperationException("修复备份目标已存在，拒绝覆盖：" + backupPath);
                    ActivationMoveDirectory(action.Path, backupPath, action.CurrentHash, "修复备份");
                    executed.Add(new KeyValuePair<ActivationRepairAction, string>(action, backupPath));
                    Links.Create(action.Path, action.ProfileSub);
                    if (!Links.Matches(action.Path, action.ProfileSub))
                        throw new InvalidOperationException("创建修复 junction 后校验失败：" + action.Path);
                }
                else
                {
                    throw new InvalidOperationException("未知的修复动作：" + action.Action);
                }
            }

            if (!string.Equals(S.Mode ?? "", desiredMode, StringComparison.Ordinal))
            {
                S.Mode = desiredMode;
                Save();
            }
            modePublished = true;
            Log("repair links completed profile=" + activeName + " mode=" + desiredMode + " actions=" + actions.Count);
        }
        catch (Exception ex)
        {
            if (!modePublished) S.Mode = oldMode;
            var rollbackErrors = new List<string>();
            for (int i = executed.Count - 1; i >= 0; i--)
            {
                ActivationRepairAction action = executed[i].Key;
                string backupPath = executed[i].Value;
                try
                {
                    if (string.Equals(action.Action, "dir-to-link", StringComparison.Ordinal))
                    {
                        ActivationTargetInfo current = ActivationInspect(action.Path);
                        if (current.Kind == "link")
                        {
                            if (!ActivationPathEq(current.LinkTarget, action.ProfileSub))
                                throw new InvalidOperationException("修复回滚发现未知链接：" + action.Path);
                            Links.Remove(action.Path);
                        }
                        else if (current.Kind == "dir" &&
                            string.Equals(current.Hash, action.CurrentHash, StringComparison.Ordinal))
                        {
                            continue;
                        }
                        else if (current.Kind != "missing")
                        {
                            throw new InvalidOperationException("修复回滚目标被未知内容占用：" + action.Path);
                        }
                        ActivationTargetInfo after = ActivationInspect(action.Path);
                        if (after.Kind == "missing")
                        {
                            if (!Directory.Exists(backupPath))
                                throw new InvalidOperationException("修复回滚缺少原目录备份：" + backupPath);
                            ActivationMoveDirectory(backupPath, action.Path, action.CurrentHash, "修复回滚");
                        }
                        else if (!(after.Kind == "dir" &&
                            string.Equals(after.Hash, action.CurrentHash, StringComparison.Ordinal)))
                        {
                            throw new InvalidOperationException("修复回滚目标状态异常：" + action.Path);
                        }
                    }
                    else if (string.Equals(action.Action, "link-to-copy", StringComparison.Ordinal))
                    {
                        ActivationTargetInfo current = ActivationInspect(action.Path);
                        if (current.Kind == "dir")
                        {
                            // 旧 junction 已由本次操作移除，此目录是本次复制产生的己方副本或半成品。
                            ActivationDeleteOwnedDir(action.Path, null);
                        }
                        else if (current.Kind != "missing")
                        {
                            throw new InvalidOperationException("修复回滚发现未知内容：" + action.Path);
                        }
                        if (ActivationInspect(action.Path).Kind == "missing")
                        {
                            Links.Create(action.Path, action.ProfileSub);
                            if (!Links.Matches(action.Path, action.ProfileSub))
                                throw new InvalidOperationException("修复回滚重建 junction 校验失败：" + action.Path);
                        }
                    }
                    else if (string.Equals(action.Action, "create-link", StringComparison.Ordinal))
                    {
                        ActivationTargetInfo current = ActivationInspect(action.Path);
                        if (current.Kind == "link")
                        {
                            if (!ActivationPathEq(current.LinkTarget, action.ProfileSub))
                                throw new InvalidOperationException("修复回滚发现未知链接：" + action.Path);
                            Links.Remove(action.Path);
                        }
                        else if (current.Kind != "missing")
                        {
                            throw new InvalidOperationException("修复回滚发现未知内容：" + action.Path);
                        }
                    }
                    else if (string.Equals(action.Action, "create-copy", StringComparison.Ordinal))
                    {
                        ActivationTargetInfo current = ActivationInspect(action.Path);
                        if (current.Kind == "dir")
                        {
                            // 创建前目标缺失，此目录是本次复制产生的己方副本或半成品。
                            ActivationDeleteOwnedDir(action.Path, null);
                        }
                        else if (current.Kind != "missing")
                        {
                            throw new InvalidOperationException("修复回滚发现未知内容：" + action.Path);
                        }
                    }
                }
                catch (Exception rollbackEx)
                {
                    rollbackErrors.Add(action.Sub + "：" + rollbackEx.Message);
                }
            }
            if (rollbackErrors.Count > 0)
            {
                Log("repair links failed and rollback incomplete: " + ex.Message + " / " + string.Join("；", rollbackErrors));
                throw new InvalidOperationException(
                    "修复链接失败且回滚不完整：" + ex.Message + "；回滚错误：" + string.Join("；", rollbackErrors), ex);
            }
            Log("repair links failed and rolled back: " + ex.Message);
            throw new InvalidOperationException("修复链接失败，已回滚：" + ex.Message, ex);
        }
    }

    private void ActivationRollback(JsonObject txn)
    {
        string txnId = ActivationTxnString(txn, "txnId");
        string profileDir = ActivationTxnString(txn, "profileDir");
        string pluginsDir = ActivationTxnString(txn, "pluginsDir");
        string configDir = ActivationTxnString(txn, "configDir");
        string oldPluginsBackup = ActivationTxnString(txn, "oldPluginsBackup");
        string oldConfigBackup = ActivationTxnString(txn, "oldConfigBackup");
        bool linkMode = ActivationTxnBool(txn, "linkMode");
        string newPluginsLink = Path.Combine(profileDir, "plugins");
        string newConfigLink = Path.Combine(profileDir, "config");

        var errors = new List<string>();
        try
        {
            ActivationRollbackProfile(txn);
        }
        catch (Exception ex)
        {
            errors.Add("配置档案：" + ex.Message);
        }
        try
        {
            ActivationRollbackTarget(
                "plugins", pluginsDir, newPluginsLink,
                ActivationTxnString(txn, "pluginsKindBefore"),
                ActivationTxnString(txn, "pluginsLinkTargetBefore", true),
                ActivationTxnString(txn, "pluginsHashBefore", true),
                oldPluginsBackup,
                ActivationTxnString(txn, "newPluginsHash"),
                linkMode);
        }
        catch (Exception ex)
        {
            errors.Add("plugins：" + ex.Message);
        }
        try
        {
            ActivationRollbackTarget(
                "config", configDir, newConfigLink,
                ActivationTxnString(txn, "configKindBefore"),
                ActivationTxnString(txn, "configLinkTargetBefore", true),
                ActivationTxnString(txn, "configHashBefore", true),
                oldConfigBackup,
                ActivationTxnString(txn, "newConfigHash"),
                linkMode);
        }
        catch (Exception ex)
        {
            errors.Add("config：" + ex.Message);
        }

        if (errors.Count > 0)
            throw new InvalidOperationException("回滚激活事务失败 txn=" + txnId + "：" + string.Join("；", errors));
    }

    private void ActivationRollbackProfile(JsonObject txn)
    {
        string profileDir = ActivationTxnString(txn, "profileDir");
        string oldProfileDir = ActivationTxnString(txn, "oldProfileDir");
        string workDir = ActivationTxnString(txn, "workDir");
        string newProfileHash = ActivationTxnString(txn, "newProfileHash");
        bool existed = ActivationTxnBool(txn, "profileExistedBefore");
        string oldProfileHash = ActivationTxnString(txn, "oldProfileHash", true);

        ActivationTargetInfo current = ActivationInspect(profileDir);
        if (current.Kind == "link")
            throw new InvalidOperationException("配置档案目录变成链接，拒绝恢复：" + profileDir);
        if (current.Kind == "dir")
        {
            if (existed && string.Equals(current.Hash, oldProfileHash, StringComparison.Ordinal))
            {
                // 原配置档案仍在原位。
            }
            else if (string.Equals(current.Hash, newProfileHash, StringComparison.Ordinal))
            {
                ActivationEnsureDirectory(workDir);
                string quarantine = ActivationUniqueSibling(workDir, "aborted-new-profile");
                try { Fs.MoveDir(profileDir, quarantine); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                { throw new InvalidOperationException("隔离新配置档案失败：" + ex.Message, ex); }
                Fs.Guard(quarantine);
                if (!Directory.Exists(quarantine) ||
                    !string.Equals(Fs.Tree(quarantine), newProfileHash, StringComparison.Ordinal))
                    throw new InvalidOperationException("隔离的新配置档案哈希校验失败：" + quarantine);
            }
            else
            {
                throw new InvalidOperationException("配置档案目录包含未知内容，拒绝删除或覆盖：" + profileDir);
            }
        }
        else if (current.Kind != "missing")
        {
            throw new InvalidOperationException("配置档案路径状态异常，拒绝恢复：" + profileDir);
        }

        ActivationTargetInfo now = ActivationInspect(profileDir);
        if (existed)
        {
            if (now.Kind == "dir" && string.Equals(now.Hash, oldProfileHash, StringComparison.Ordinal))
                return;
            if (now.Kind != "missing")
                throw new InvalidOperationException("恢复配置档案前路径仍被占用：" + profileDir);
            Fs.Guard(oldProfileDir);
            if (!Directory.Exists(oldProfileDir))
                throw new InvalidOperationException("旧配置档案归档缺失，无法恢复：" + oldProfileDir);
            ActivationTargetInfo oldState = ActivationInspect(oldProfileDir);
            if (oldState.Kind != "dir" ||
                !string.Equals(oldState.Hash, oldProfileHash, StringComparison.Ordinal))
                throw new InvalidOperationException("旧配置档案归档哈希校验失败：" + oldProfileDir);
            string? profileParent = Path.GetDirectoryName(profileDir);
            if (!string.IsNullOrEmpty(profileParent)) ActivationEnsureDirectory(profileParent);
            try { Fs.MoveDir(oldProfileDir, profileDir); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            { throw new InvalidOperationException("恢复旧配置档案失败：" + ex.Message, ex); }
            Fs.Guard(profileDir);
            if (!Directory.Exists(profileDir) ||
                !string.Equals(Fs.Tree(profileDir), oldProfileHash, StringComparison.Ordinal))
                throw new InvalidOperationException("恢复旧配置档案后哈希校验失败：" + profileDir);
            return;
        }

        if (now.Kind != "missing")
            throw new InvalidOperationException("移除新配置档案失败：" + profileDir);
    }

    private void ActivationRollbackTarget(
        string label,
        string path,
        string newLinkTarget,
        string kindBefore,
        string linkTargetBefore,
        string hashBefore,
        string backupPath,
        string newHash,
        bool linkMode)
    {
        Fs.Guard(Path.GetDirectoryName(path) ?? throw new InvalidOperationException("目标路径缺少父目录：" + path));

        ActivationTargetInfo current = ActivationInspect(path);
        if (current.Kind == "link")
        {
            if (string.Equals(kindBefore, "link", StringComparison.Ordinal) &&
                ActivationPathEq(current.LinkTarget, linkTargetBefore))
                return;
            if (ActivationPathEq(current.LinkTarget, newLinkTarget))
            {
                Links.Remove(path);
                if (Fs.Exists(path))
                    throw new InvalidOperationException("移除新 junction 后路径仍存在：" + path);
            }
            else
            {
                throw new InvalidOperationException("发现未知链接，拒绝移除：" + label + " -> " + current.LinkTarget);
            }
        }
        else if (current.Kind == "dir")
        {
            if (string.Equals(kindBefore, "dir", StringComparison.Ordinal) &&
                string.Equals(current.Hash, hashBefore, StringComparison.Ordinal))
                return;
            if (string.Equals(current.Hash, newHash, StringComparison.Ordinal))
            {
                ActivationDeleteOwnedDir(path, newHash);
            }
            else if (ActivationBackupMatches(backupPath, hashBefore))
            {
                // 旧目录已完整进入备份；此目录是本次复制中断留下的己方半成品或新副本。
                ActivationDeleteOwnedDir(path, null);
            }
            else if (!linkMode && !string.Equals(kindBefore, "dir", StringComparison.Ordinal))
            {
                // 原状态为缺失或链接，复制模式新副本复制中断留下的己方半成品。
                ActivationDeleteOwnedDir(path, null);
            }
            else
            {
                throw new InvalidOperationException("目标目录包含未知内容，拒绝删除：" + path);
            }
        }
        else if (current.Kind != "missing")
        {
            throw new InvalidOperationException("目标路径状态异常：" + path);
        }

        ActivationTargetInfo remaining = ActivationInspect(path);
        if (remaining.Kind != "missing")
            throw new InvalidOperationException("恢复前目标路径仍被占用：" + path);

        if (string.Equals(kindBefore, "missing", StringComparison.Ordinal))
            return;

        if (string.Equals(kindBefore, "link", StringComparison.Ordinal))
        {
            if (string.IsNullOrEmpty(linkTargetBefore))
                throw new InvalidOperationException("事务日志缺少原始链接目标：" + label);
            Links.Create(path, linkTargetBefore);
            if (!Links.Matches(path, linkTargetBefore))
                throw new InvalidOperationException("恢复原始 junction 后校验失败：" + path);
            return;
        }

        if (string.Equals(kindBefore, "dir", StringComparison.Ordinal))
        {
            Fs.Guard(backupPath);
            if (!Directory.Exists(backupPath))
                throw new InvalidOperationException("原始游戏目录备份缺失，无法恢复：" + backupPath);
            ActivationTargetInfo backupState = ActivationInspect(backupPath);
            if (backupState.Kind != "dir" ||
                !string.Equals(backupState.Hash, hashBefore, StringComparison.Ordinal))
                throw new InvalidOperationException("原始游戏目录备份哈希校验失败：" + backupPath);
            ActivationMoveDirectory(backupPath, path, hashBefore, "恢复" + label);
            return;
        }

        throw new InvalidOperationException("事务日志中的原始目录类型无效：" + kindBefore);
    }

    private static bool ActivationBackupMatches(string backupPath, string expectedHash)
    {
        if (string.IsNullOrEmpty(backupPath) || string.IsNullOrEmpty(expectedHash)) return false;
        try
        {
            Fs.Guard(backupPath);
            if (!Directory.Exists(backupPath)) return false;
            return string.Equals(Fs.Tree(backupPath), expectedHash, StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    private bool ActivationLiveMatchesNew(JsonObject txn)
    {
        string profileDir = ActivationTxnString(txn, "profileDir");
        string newProfileHash = ActivationTxnString(txn, "newProfileHash");
        string newPluginsHash = ActivationTxnString(txn, "newPluginsHash");
        string newConfigHash = ActivationTxnString(txn, "newConfigHash");
        string pluginsDir = ActivationTxnString(txn, "pluginsDir");
        string configDir = ActivationTxnString(txn, "configDir");
        bool linkMode = ActivationTxnBool(txn, "linkMode");

        ActivationTargetInfo profileState = ActivationInspect(profileDir);
        if (profileState.Kind != "dir" ||
            !string.Equals(profileState.Hash, newProfileHash, StringComparison.Ordinal))
            return false;

        ActivationTargetInfo pluginsState = ActivationInspect(pluginsDir);
        ActivationTargetInfo configState = ActivationInspect(configDir);
        if (linkMode)
        {
            if (pluginsState.Kind != "link" ||
                !ActivationPathEq(pluginsState.LinkTarget, Path.Combine(profileDir, "plugins")))
                return false;
            if (configState.Kind != "link" ||
                !ActivationPathEq(configState.LinkTarget, Path.Combine(profileDir, "config")))
                return false;
            return true;
        }
        if (pluginsState.Kind != "dir" ||
            !string.Equals(pluginsState.Hash, newPluginsHash, StringComparison.Ordinal))
            return false;
        if (configState.Kind != "dir" ||
            !string.Equals(configState.Hash, newConfigHash, StringComparison.Ordinal))
            return false;
        return true;
    }

    private void ActivationFinalizeRecoveredTxn(JsonObject txn)
    {
        string txnId = ActivationTxnString(txn, "txnId");
        string profileName = ActivationTxnString(txn, "profileName");
        ActivationDeleteLogFile();
        ActivationCleanupStageIfOwned(txn);
        Log("recover finalized committed activation txn=" + txnId + " profile=" + profileName);
    }

    private void ActivationRemoveOrMoveOld(
        string targetPath,
        ActivationTargetInfo beforeState,
        string backupPath,
        string label)
    {
        ActivationTargetInfo current = ActivationInspect(targetPath);
        if (!string.Equals(current.Kind, beforeState.Kind, StringComparison.Ordinal) ||
            !string.Equals(current.LinkTarget, beforeState.LinkTarget, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(current.Hash, beforeState.Hash, StringComparison.Ordinal))
            throw new InvalidOperationException("游戏目录在激活期间发生变化，拒绝继续：" + label);

        if (string.Equals(current.Kind, "link", StringComparison.Ordinal))
        {
            Links.Remove(targetPath);
            if (Fs.Exists(targetPath))
                throw new InvalidOperationException("移除旧 junction 后路径仍存在：" + targetPath);
        }
        else if (string.Equals(current.Kind, "dir", StringComparison.Ordinal))
        {
            if (Fs.Exists(backupPath))
                throw new InvalidOperationException("原始目录备份目标已存在，拒绝覆盖：" + backupPath);
            ActivationMoveDirectory(targetPath, backupPath, beforeState.Hash, label);
        }
    }

    private void ActivationGuardTxnDiskPaths(JsonObject txn)
    {
        Fs.Guard(L.Root);
        Fs.Guard(L.Profiles);
        Fs.Guard(L.Temp);
        Fs.Guard(L.Backups);
        Fs.Guard(ActivationTxnString(txn, "workDir"));
        Fs.Guard(ActivationTxnString(txn, "stageDir"));
        Fs.Guard(ActivationTxnString(txn, "oldProfileDir"));
        Fs.Guard(ActivationTxnString(txn, "oldPluginsBackup"));
        Fs.Guard(ActivationTxnString(txn, "oldConfigBackup"));
        string game = ActivationTxnString(txn, "game");
        Fs.Guard(game);
        if (!Directory.Exists(game))
            throw new InvalidOperationException("激活事务恢复失败：游戏目录不存在：" + game);
        string bepInExDir = Path.Combine(game, "BepInEx");
        Fs.Guard(bepInExDir);
        if (!Directory.Exists(bepInExDir))
            throw new InvalidOperationException("激活事务恢复失败：游戏 BepInEx 目录不存在：" + bepInExDir);
    }

    private string ActivationRequireGame()
    {
        string raw = S.Game ?? "";
        if (string.IsNullOrWhiteSpace(raw))
            throw new InvalidOperationException("未设置游戏目录。");
        if (!Path.IsPathFullyQualified(raw))
            throw new InvalidOperationException("游戏目录必须是绝对路径：" + raw);
        string game;
        try { game = Path.GetFullPath(raw); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        { throw new InvalidOperationException("游戏目录无效：" + raw, ex); }
        game = Path.TrimEndingDirectorySeparator(game);
        string root = Path.GetPathRoot(game) ?? "";
        if (game.Length == 0 || string.Equals(game.TrimEnd('\\', '/'), root.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("游戏目录不能是卷根目录。");
        Fs.Guard(game);
        if (!Directory.Exists(game))
            throw new InvalidOperationException("游戏目录不存在：" + game);
        string exe = Path.Combine(game, "Darkwood.exe");
        Fs.Guard(exe);
        if (!File.Exists(exe))
            throw new InvalidOperationException("游戏目录缺少 Darkwood.exe：" + game);
        string bepInExDir = Path.Combine(game, "BepInEx");
        Fs.Guard(bepInExDir);
        if (!Directory.Exists(bepInExDir))
            throw new InvalidOperationException("游戏目录缺少 BepInEx 目录：" + bepInExDir);
        return game;
    }

    private string ActivationRequireSaves(string game)
    {
        string raw = S.Saves ?? "";
        if (string.IsNullOrWhiteSpace(raw))
            throw new InvalidOperationException("未设置存档目录。");
        if (!Path.IsPathFullyQualified(raw))
            throw new InvalidOperationException("存档目录必须是绝对路径：" + raw);
        string saves;
        try { saves = Path.GetFullPath(raw); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        { throw new InvalidOperationException("存档目录无效：" + raw, ex); }
        string root = Path.GetPathRoot(saves) ?? "";
        if (saves.Length == 0 || string.Equals(saves.TrimEnd('\\', '/'), root.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("存档目录不能是卷根目录。");
        Fs.Separate(game, saves, L.Root);
        return saves;
    }

    private static string? ActivationResolveSourceConfig(string? sourceDir)
    {
        if (sourceDir is null) return null;
        if (string.IsNullOrWhiteSpace(sourceDir))
            throw new InvalidOperationException("来源目录不能为空。");
        if (!Path.IsPathFullyQualified(sourceDir))
            throw new InvalidOperationException("来源目录必须是绝对路径：" + sourceDir);
        string full;
        try { full = Path.GetFullPath(sourceDir); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        { throw new InvalidOperationException("来源目录无效：" + sourceDir, ex); }
        full = Path.TrimEndingDirectorySeparator(full);
        Fs.Guard(full);
        if (!Directory.Exists(full))
            throw new InvalidOperationException("来源目录不存在或不是普通目录：" + full);
        string config = Path.Combine(full, "config");
        if (Fs.Exists(config))
        {
            Fs.Guard(config);
            if (!Directory.Exists(config))
                throw new InvalidOperationException("来源目录的 config 不是普通目录：" + config);
            return config;
        }
        return full;
    }

    private static ActivationTargetInfo ActivationInspect(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            throw new InvalidOperationException("路径必须为绝对路径：" + path);
        string full;
        try { full = Path.GetFullPath(path); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        { throw new InvalidOperationException("路径无效：" + path, ex); }
        full = Path.TrimEndingDirectorySeparator(full);
        string? parent = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(parent)) Fs.Guard(parent);

        string? linkTarget = Links.Target(full);
        if (linkTarget is not null)
            return new ActivationTargetInfo("link", linkTarget, "");
        if (Fs.Exists(full))
        {
            if (Directory.Exists(full))
            {
                Fs.Guard(full);
                string hash = Fs.Tree(full);
                return new ActivationTargetInfo("dir", "", hash);
            }
            if (File.Exists(full))
                throw new InvalidOperationException("路径是普通文件而不是目录：" + full);
            throw new InvalidOperationException("路径被异常条目占用：" + full);
        }
        return new ActivationTargetInfo("missing", "", "");
    }

    private static void ActivationEnsureDirectory(string dir)
    {
        if (string.IsNullOrWhiteSpace(dir) || !Path.IsPathFullyQualified(dir))
            throw new InvalidOperationException("目录路径必须为绝对路径：" + dir);
        string full = Path.GetFullPath(dir);
        Fs.Guard(full);
        if (Fs.Exists(full))
        {
            if (!Directory.Exists(full))
                throw new InvalidOperationException("路径不是普通目录：" + full);
            return;
        }
        try { Directory.CreateDirectory(full); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        { throw new InvalidOperationException("创建目录失败：" + full + "：" + ex.Message, ex); }
        Fs.Guard(full);
        if (!Directory.Exists(full))
            throw new InvalidOperationException("目录创建后校验失败：" + full);
    }

    private static void ActivationDeleteOwnedDir(string dir, string? expectedHash)
    {
        Fs.Guard(dir);
        if (!Fs.Exists(dir)) return;
        if (!Directory.Exists(dir))
            throw new InvalidOperationException("拒绝删除非目录项：" + dir);
        Fs.Files(dir);
        if (expectedHash is not null &&
            !string.Equals(Fs.Tree(dir), expectedHash, StringComparison.Ordinal))
            throw new InvalidOperationException("受控目录哈希不一致，拒绝删除：" + dir);
        try { Directory.Delete(dir, true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { throw new InvalidOperationException("删除受控目录失败：" + dir + "：" + ex.Message, ex); }
    }

    private static void ActivationMoveDirectory(string source, string dest, string expectedHash, string label)
    {
        Fs.Guard(source);
        Fs.Guard(dest);
        if (!Directory.Exists(source))
            throw new InvalidOperationException(label + " 源目录不存在：" + source);
        if (Fs.Exists(dest))
            throw new InvalidOperationException(label + " 移动目标已存在，拒绝覆盖：" + dest);
        if (!string.Equals(Fs.Tree(source), expectedHash, StringComparison.Ordinal))
            throw new InvalidOperationException(label + " 源目录哈希不一致，拒绝移动：" + source);
        string parent = Path.GetDirectoryName(dest) ?? throw new InvalidOperationException("移动目标缺少父目录：" + dest);
        ActivationEnsureDirectory(parent);

        if (ActivationSameVolume(source, dest))
        {
            try { Fs.MoveDir(source, dest); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            { throw new InvalidOperationException(label + " 移动目录失败：" + source + " -> " + dest + "：" + ex.Message, ex); }
        }
        else
        {
            string temp = dest + ".dmm-cross-" + Guid.NewGuid().ToString("N") + ".tmp";
            if (Fs.Exists(temp))
                throw new InvalidOperationException("跨卷临时路径已存在，拒绝覆盖：" + temp);
            try
            {
                Fs.Copy(source, temp);
                if (!string.Equals(Fs.Tree(temp), expectedHash, StringComparison.Ordinal))
                    throw new InvalidOperationException(label + " 跨卷复制校验失败：" + source);
                try { Fs.MoveDir(temp, dest); }
                catch (InvalidOperationException ex)
                { throw new InvalidOperationException(label + " 跨卷移动发布失败：" + source + " -> " + dest + "：" + ex.Message, ex); }
                Fs.Guard(source);
                if (!Directory.Exists(source) ||
                    !string.Equals(Fs.Tree(source), expectedHash, StringComparison.Ordinal))
                    throw new InvalidOperationException(label + " 跨卷移动删除原目录前校验失败：" + source);
                Directory.Delete(source, true);
            }
            catch (Exception ex)
            {
                try
                {
                    if (Fs.Exists(temp) && Directory.Exists(temp))
                    {
                        Fs.Guard(temp);
                        Fs.Files(temp);
                        Directory.Delete(temp, true);
                    }
                }
                catch { }
                if (ex is InvalidOperationException) throw;
                throw new InvalidOperationException(label + " 跨卷移动失败：" + source + " -> " + dest + "：" + ex.Message, ex);
            }
        }

        Fs.Guard(dest);
        if (!Directory.Exists(dest))
            throw new InvalidOperationException(label + " 移动后目标不存在：" + dest);
        if (!string.Equals(Fs.Tree(dest), expectedHash, StringComparison.Ordinal))
            throw new InvalidOperationException(label + " 移动后哈希校验失败：" + dest);
    }

    private static void ActivationCopyOverlay(string sourceDir, string destDir)
    {
        Fs.Guard(sourceDir);
        if (!Directory.Exists(sourceDir))
            throw new InvalidOperationException("配置来源目录不存在：" + sourceDir);
        Fs.Guard(destDir);
        ActivationEnsureDirectory(destDir);

        var pending = new Stack<string>();
        pending.Push(sourceDir);
        while (pending.Count > 0)
        {
            string current = pending.Pop();
            string[] entries;
            try { entries = Directory.GetFileSystemEntries(current); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { throw new InvalidOperationException("无法枚举配置来源目录：" + current + "：" + ex.Message, ex); }
            Array.Sort(entries, StringComparer.Ordinal);
            foreach (string entry in entries)
            {
                FileAttributes attributes;
                try { attributes = File.GetAttributes(entry); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { throw new InvalidOperationException("无法读取配置来源条目：" + entry + "：" + ex.Message, ex); }
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidOperationException("拒绝复制配置来源中的重解析点：" + entry);
                string relative = Path.GetRelativePath(sourceDir, entry);
                if (string.IsNullOrEmpty(relative) || relative == "." || relative == ".." ||
                    relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
                    relative.StartsWith("../", StringComparison.Ordinal) || Path.IsPathRooted(relative))
                    throw new InvalidOperationException("配置复制相对路径越界：" + entry);
                string target = Path.Combine(destDir, relative);
                Fs.Guard(target);
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    if (Fs.Exists(target) && !Directory.Exists(target))
                        throw new InvalidOperationException("配置复制目标冲突：" + target);
                    ActivationEnsureDirectory(target);
                    pending.Push(entry);
                }
                else
                {
                    if (Fs.Exists(target) && Directory.Exists(target))
                        throw new InvalidOperationException("配置复制目标冲突：" + target);
                    string? parent = Path.GetDirectoryName(target);
                    if (!string.IsNullOrEmpty(parent)) ActivationEnsureDirectory(parent);
                    try { File.Copy(entry, target, true); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    { throw new InvalidOperationException("复制配置失败：" + entry + " -> " + target + "：" + ex.Message, ex); }
                    Fs.Guard(target);
                    if (!File.Exists(target))
                        throw new InvalidOperationException("配置复制后文件缺失：" + target);
                }
            }
        }
    }

    private static void ActivationWriteTextFile(string path, string text)
    {
        Fs.Guard(path);
        if (Fs.Exists(path) && Directory.Exists(path))
            throw new InvalidOperationException("文本目标路径是目录：" + path);
        try { File.WriteAllText(path, text, new UTF8Encoding(false)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { throw new InvalidOperationException("写入文本文件失败：" + path + "：" + ex.Message, ex); }
        Fs.Guard(path);
        if (!File.Exists(path))
            throw new InvalidOperationException("文本文件写入后校验失败：" + path);
    }

    private JsonObject ActivationBuildTxn(
        string txnId, string reason, string profileName, string profileDir,
        string stageDir, string workDir, string oldProfileDir,
        string oldPluginsBackup, string oldConfigBackup,
        string game, string pluginsDir, string configDir,
        bool profileExistedBefore, string oldProfileHash,
        ActivationTargetInfo pluginsState, ActivationTargetInfo configState,
        bool linkMode, string snapshotId, string currentBackupId, string targetBackupId,
        string newProfileHash, string newPluginsHash, string newConfigHash,
        bool oldManaged, string oldActive, string oldPrevious, string oldMode)
    {
        return new JsonObject
        {
            ["version"] = ActivationTxnVersionValue,
            ["txnId"] = txnId,
            ["reason"] = reason,
            ["phase"] = ActivationPhasePrepared,
            ["profileName"] = profileName,
            ["profileDir"] = profileDir,
            ["stageDir"] = stageDir,
            ["workDir"] = workDir,
            ["oldProfileDir"] = oldProfileDir,
            ["oldPluginsBackup"] = oldPluginsBackup,
            ["oldConfigBackup"] = oldConfigBackup,
            ["game"] = game,
            ["pluginsDir"] = pluginsDir,
            ["configDir"] = configDir,
            ["profileExistedBefore"] = profileExistedBefore,
            ["oldProfileHash"] = oldProfileHash,
            ["pluginsKindBefore"] = pluginsState.Kind,
            ["pluginsLinkTargetBefore"] = pluginsState.LinkTarget,
            ["pluginsHashBefore"] = pluginsState.Hash,
            ["configKindBefore"] = configState.Kind,
            ["configLinkTargetBefore"] = configState.LinkTarget,
            ["configHashBefore"] = configState.Hash,
            ["linkMode"] = linkMode,
            ["snapshotId"] = snapshotId,
            ["currentBackupId"] = currentBackupId,
            ["targetBackupId"] = targetBackupId,
            ["newProfileHash"] = newProfileHash,
            ["newPluginsHash"] = newPluginsHash,
            ["newConfigHash"] = newConfigHash,
            ["oldManaged"] = oldManaged,
            ["oldActive"] = oldActive,
            ["oldPrevious"] = oldPrevious,
            ["oldMode"] = oldMode,
            ["createdUtc"] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture)
        };
    }

    private string ActivationNewTxnId()
    {
        for (int attempt = 0; attempt < 16; attempt++)
        {
            string id = L.NewId();
            if (!ActivationIsId(id)) continue;
            string logPath = ActivationLogPath();
            string workDir = Path.Combine(L.Backups, ActivationWorkFolderName, id);
            string stageDir = Path.Combine(L.Temp, "activation-" + id + "-profile");
            if (!Fs.Exists(logPath) && !Fs.Exists(workDir) && !Fs.Exists(stageDir))
                return id;
        }
        throw new InvalidOperationException("无法生成唯一的激活事务标识。");
    }

    private string ActivationLogPath()
    {
        return Path.Combine(L.Backups, ActivationLogFileName);
    }

    private void ActivationWriteTxn(JsonObject txn)
    {
        string path = ActivationLogPath();
        Fs.Guard(path);
        if (Directory.Exists(path))
            throw new InvalidOperationException("激活事务日志路径是目录：" + path);
        string digest = ActivationComputeDigest(txn);
        txn["digest"] = digest;
        try { Fs.Write(path, txn); }
        catch (Exception ex) when (ex is not InvalidOperationException)
        { throw new InvalidOperationException("写入激活事务日志失败：" + ex.Message, ex); }
        JsonObject back = ActivationReadValidatedTxn();
        if (!string.Equals(ActivationTxnString(back, "digest"), digest, StringComparison.Ordinal) ||
            !string.Equals(ActivationTxnString(back, "phase"), ActivationPhasePrepared, StringComparison.Ordinal))
            throw new InvalidOperationException("激活事务日志写入回读核验失败。");
    }

    private void ActivationUpdateTxnPhase(JsonObject txn, string phase)
    {
        string path = ActivationLogPath();
        Fs.Guard(path);
        if (Directory.Exists(path))
            throw new InvalidOperationException("激活事务日志路径是目录：" + path);
        txn["phase"] = phase;
        string digest = ActivationComputeDigest(txn);
        txn["digest"] = digest;
        try { Fs.Write(path, txn); }
        catch (Exception ex) when (ex is not InvalidOperationException)
        { throw new InvalidOperationException("更新激活事务日志失败：" + ex.Message, ex); }
        JsonObject back = ActivationReadValidatedTxn();
        if (!string.Equals(ActivationTxnString(back, "phase"), phase, StringComparison.Ordinal) ||
            !string.Equals(ActivationTxnString(back, "digest"), digest, StringComparison.Ordinal))
            throw new InvalidOperationException("激活事务日志更新回读核验失败。");
    }

    private JsonObject ActivationReadTxnObject()
    {
        string path = ActivationLogPath();
        Fs.Guard(path);
        if (Directory.Exists(path) || !File.Exists(path))
            throw new InvalidOperationException("激活事务日志不存在或不是普通文件：" + path);
        JsonObject? obj;
        try { obj = Fs.Read<JsonObject>(path); }
        catch (InvalidOperationException) { throw; }
        catch (Exception ex)
        { throw new InvalidOperationException("读取激活事务日志失败：" + ex.Message, ex); }
        if (obj is null)
            throw new InvalidOperationException("激活事务日志为空。");
        return obj;
    }

    private JsonObject ActivationReadValidatedTxn()
    {
        JsonObject txn = ActivationReadTxnObject();
        ActivationValidateTxn(txn);
        return txn;
    }

    private void ActivationDeleteLogFile()
    {
        string path = ActivationLogPath();
        Fs.Guard(path);
        if (Directory.Exists(path))
            throw new InvalidOperationException("激活事务日志路径是目录，拒绝删除：" + path);
        if (!Fs.Exists(path)) return;
        if (!File.Exists(path))
            throw new InvalidOperationException("激活事务日志不是普通文件，拒绝删除：" + path);
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { throw new InvalidOperationException("删除激活事务日志失败：" + ex.Message, ex); }
        if (Fs.Exists(path))
            throw new InvalidOperationException("激活事务日志删除后仍存在：" + path);
    }

    private void ActivationCleanupStageIfOwned(JsonObject txn)
    {
        try
        {
            string txnId = ActivationTxnString(txn, "txnId");
            string stageDir = ActivationTxnString(txn, "stageDir");
            if (!Fs.Exists(stageDir)) return;
            Fs.Guard(stageDir);
            if (!Directory.Exists(stageDir)) return;
            if (!ActivationPathEq(stageDir, Path.Combine(L.Temp, "activation-" + txnId + "-profile")))
                return;
            Fs.Files(stageDir);
            Directory.Delete(stageDir, true);
        }
        catch (Exception ex)
        {
            Log("cleanup activation stage failed: " + ex.Message);
        }
    }

    private static string ActivationUniqueSibling(string parent, string baseName)
    {
        for (int i = 1; i < 1000; i++)
        {
            string name = i == 1 ? baseName : baseName + "-" + i.ToString(CultureInfo.InvariantCulture);
            string candidate = Path.Combine(parent, name);
            if (!Fs.Exists(candidate)) return candidate;
        }
        throw new InvalidOperationException("无法分配唯一的隔离目录名称：" + parent);
    }

    private bool ActivationSettingsMatch(bool managed, string active, string previous, string mode)
    {
        return S.Managed == managed &&
               string.Equals(S.Active ?? "", active ?? "", StringComparison.OrdinalIgnoreCase) &&
               string.Equals(S.Previous ?? "", previous ?? "", StringComparison.OrdinalIgnoreCase) &&
               string.Equals(S.Mode ?? "", mode ?? "", StringComparison.Ordinal);
    }

    private void ActivationValidateTxn(JsonObject txn)
    {
        try
        {
            ActivationValidateTxnCore(txn);
        }
        catch (InvalidOperationException ex) when (!ex.Message.StartsWith("激活事务日志", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("激活事务日志被篡改或损坏：" + ex.Message, ex);
        }
    }

    private void ActivationValidateTxnCore(JsonObject txn)
    {
        int keyCount = 0;
        foreach (var pair in txn)
        {
            keyCount++;
            if (!ActivationTxnKeySet.Contains(pair.Key))
                throw ActivationTxnFail("包含未知字段：" + pair.Key);
        }
        if (keyCount != ActivationTxnKeySet.Count)
            throw ActivationTxnFail("缺失必要字段。");

        if (ActivationTxnLong(txn, "version") != ActivationTxnVersionValue)
            throw ActivationTxnFail("版本无效。");
        string digest = ActivationTxnString(txn, "digest");
        if (!ActivationIsSha256(digest))
            throw ActivationTxnFail("摘要格式无效。");
        string calculated = ActivationComputeDigest(txn);
        if (!string.Equals(digest, calculated, StringComparison.Ordinal))
            throw ActivationTxnFail("摘要校验失败，可能已被篡改。");

        string txnId = ActivationTxnString(txn, "txnId");
        if (!ActivationIsId(txnId))
            throw ActivationTxnFail("事务标识无效。");
        string reason = ActivationTxnString(txn, "reason");
        if (reason.Trim().Length == 0)
            throw ActivationTxnFail("原因不能为空。");
        string phase = ActivationTxnString(txn, "phase");
        if (phase != ActivationPhasePrepared && phase != ActivationPhaseSwitching &&
            phase != ActivationPhaseProfile && phase != ActivationPhasePlugins &&
            phase != ActivationPhaseConfig && phase != ActivationPhaseCommitted)
            throw ActivationTxnFail("阶段无效。");

        string profileName = ActivationTxnString(txn, "profileName");
        string safeName;
        try { safeName = Fs.Name(profileName); }
        catch (Exception ex) when (ex is not InvalidOperationException || !ex.Message.StartsWith("激活事务日志", StringComparison.Ordinal))
        { throw ActivationTxnFail("配置名称无效：" + ex.Message); }
        if (!string.Equals(safeName, profileName, StringComparison.Ordinal))
            throw ActivationTxnFail("配置名称未规范化。");

        string profileDir = ActivationTxnString(txn, "profileDir");
        string expectedProfileDir;
        try { expectedProfileDir = L.ProfileDir(profileName); }
        catch (Exception ex) { throw ActivationTxnFail("配置目录无法推导：" + ex.Message); }
        if (!ActivationPathEq(profileDir, expectedProfileDir))
            throw ActivationTxnFail("配置目录路径不匹配。");

        string stageDir = ActivationTxnString(txn, "stageDir");
        if (!ActivationPathEq(stageDir, Path.Combine(L.Temp, "activation-" + txnId + "-profile")))
            throw ActivationTxnFail("临时重建目录路径不匹配。");
        string workDir = ActivationTxnString(txn, "workDir");
        if (!ActivationPathEq(workDir, Path.Combine(L.Backups, ActivationWorkFolderName, txnId)))
            throw ActivationTxnFail("事务工作目录路径不匹配。");
        string oldProfileDir = ActivationTxnString(txn, "oldProfileDir");
        if (!ActivationPathEq(oldProfileDir, Path.Combine(workDir, "old-profile")))
            throw ActivationTxnFail("旧配置归档路径不匹配。");
        string oldPluginsBackup = ActivationTxnString(txn, "oldPluginsBackup");
        if (!ActivationPathEq(oldPluginsBackup, Path.Combine(workDir, "original-plugins")))
            throw ActivationTxnFail("旧插件目录备份路径不匹配。");
        string oldConfigBackup = ActivationTxnString(txn, "oldConfigBackup");
        if (!ActivationPathEq(oldConfigBackup, Path.Combine(workDir, "original-config")))
            throw ActivationTxnFail("旧配置目录备份路径不匹配。");

        string game = ActivationTxnString(txn, "game");
        if (string.IsNullOrWhiteSpace(S.Game) || !ActivationPathEq(game, S.Game))
            throw ActivationTxnFail("游戏目录与当前设置不一致。");
        string pluginsDir = ActivationTxnString(txn, "pluginsDir");
        if (!ActivationPathEq(pluginsDir, Path.Combine(game, "BepInEx", "plugins")))
            throw ActivationTxnFail("游戏 plugins 路径不匹配。");
        string configDir = ActivationTxnString(txn, "configDir");
        if (!ActivationPathEq(configDir, Path.Combine(game, "BepInEx", "config")))
            throw ActivationTxnFail("游戏 config 路径不匹配。");

        bool profileExistedBefore = ActivationTxnBool(txn, "profileExistedBefore");
        string oldProfileHash = ActivationTxnString(txn, "oldProfileHash", true);
        if (profileExistedBefore)
        {
            if (!ActivationIsSha256(oldProfileHash))
                throw ActivationTxnFail("旧配置档案哈希无效。");
        }
        else if (oldProfileHash.Length != 0)
        {
            throw ActivationTxnFail("旧配置档案哈希应为空。");
        }

        bool oldManaged = ActivationTxnBool(txn, "oldManaged");
        string oldActive = ActivationTxnString(txn, "oldActive", true);
        string oldPrevious = ActivationTxnString(txn, "oldPrevious", true);
        string oldMode = ActivationTxnString(txn, "oldMode", true);
        if (oldActive.Length > 0)
        {
            try
            {
                string safeOld = Fs.Name(oldActive);
                if (!string.Equals(safeOld, oldActive, StringComparison.Ordinal))
                    throw ActivationTxnFail("旧活动配置名称未规范化。");
            }
            catch (InvalidOperationException ex) when (!ex.Message.StartsWith("激活事务日志", StringComparison.Ordinal))
            { throw ActivationTxnFail("旧活动配置名称无效：" + ex.Message); }
        }

        ActivationValidateTxnTarget(
            "pluginsKindBefore", ActivationTxnString(txn, "pluginsKindBefore", true),
            ActivationTxnString(txn, "pluginsLinkTargetBefore", true),
            ActivationTxnString(txn, "pluginsHashBefore", true),
            oldManaged, oldActive, "plugins");
        ActivationValidateTxnTarget(
            "configKindBefore", ActivationTxnString(txn, "configKindBefore", true),
            ActivationTxnString(txn, "configLinkTargetBefore", true),
            ActivationTxnString(txn, "configHashBefore", true),
            oldManaged, oldActive, "config");

        bool linkMode = ActivationTxnBool(txn, "linkMode");
        string snapshotId = ActivationTxnString(txn, "snapshotId");
        if (!ActivationIsId(snapshotId))
            throw ActivationTxnFail("快照标识无效。");
        string currentBackupId = ActivationTxnString(txn, "currentBackupId", true);
        if (currentBackupId.Length > 0 && !ActivationIsId(currentBackupId))
            throw ActivationTxnFail("当前配置备份标识无效。");
        string targetBackupId = ActivationTxnString(txn, "targetBackupId", true);
        if (targetBackupId.Length > 0 && !ActivationIsId(targetBackupId))
            throw ActivationTxnFail("目标配置备份标识无效。");

        if (!ActivationIsSha256(ActivationTxnString(txn, "newProfileHash")) ||
            !ActivationIsSha256(ActivationTxnString(txn, "newPluginsHash")) ||
            !ActivationIsSha256(ActivationTxnString(txn, "newConfigHash")))
            throw ActivationTxnFail("新配置档案哈希无效。");

        string createdUtc = ActivationTxnString(txn, "createdUtc");
        if (!DateTime.TryParse(createdUtc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _))
            throw ActivationTxnFail("创建时间无效。");
    }

    private void ActivationValidateTxnTarget(
        string kindKey, string kind, string linkTarget, string hash,
        bool oldManaged, string oldActive, string sub)
    {
        if (string.Equals(kind, "missing", StringComparison.Ordinal))
        {
            if (linkTarget.Length != 0 || hash.Length != 0)
                throw ActivationTxnFail(kindKey + " 原始缺失状态记录无效。");
            return;
        }
        if (string.Equals(kind, "dir", StringComparison.Ordinal))
        {
            if (linkTarget.Length != 0 || !ActivationIsSha256(hash))
                throw ActivationTxnFail(kindKey + " 原始普通目录记录无效。");
            return;
        }
        if (string.Equals(kind, "link", StringComparison.Ordinal))
        {
            if (linkTarget.Length == 0 || hash.Length != 0)
                throw ActivationTxnFail(kindKey + " 原始链接记录无效。");
            if (!oldManaged || oldActive.Length == 0)
                throw ActivationTxnFail(kindKey + " 原始链接缺少活动配置。");
            string oldDir;
            try { oldDir = L.ProfileDir(Fs.Name(oldActive)); }
            catch (Exception ex) { throw ActivationTxnFail(kindKey + " 原始链接目标无法推导：" + ex.Message); }
            if (!ActivationPathEq(linkTarget, Path.Combine(oldDir, sub)))
                throw ActivationTxnFail(kindKey + " 原始链接目标不匹配。");
            return;
        }
        throw ActivationTxnFail(kindKey + " 原始目录类型无效。");
    }

    private static string ActivationComputeDigest(JsonObject txn)
    {
        var sb = new StringBuilder();
        string[] stringKeys =
        {
            "txnId", "reason", "phase", "profileName", "profileDir", "stageDir", "workDir",
            "oldProfileDir", "oldPluginsBackup", "oldConfigBackup", "game", "pluginsDir", "configDir",
            "oldProfileHash", "pluginsKindBefore", "pluginsLinkTargetBefore", "pluginsHashBefore",
            "configKindBefore", "configLinkTargetBefore", "configHashBefore",
            "snapshotId", "currentBackupId", "targetBackupId",
            "newProfileHash", "newPluginsHash", "newConfigHash",
            "oldActive", "oldPrevious", "oldMode", "createdUtc"
        };
        foreach (string key in stringKeys)
        {
            string value = ActivationTxnString(txn, key, true);
            sb.Append('s').Append(' ').Append(key).Append(' ')
              .Append(value.Length.ToString(CultureInfo.InvariantCulture))
              .Append(':').Append(value).Append('\n');
        }
        sb.Append('n').Append(" version ")
          .Append(ActivationTxnLong(txn, "version").ToString(CultureInfo.InvariantCulture)).Append('\n');
        sb.Append('b').Append(" profileExistedBefore ")
          .Append(ActivationTxnBool(txn, "profileExistedBefore") ? '1' : '0').Append('\n');
        sb.Append('b').Append(" linkMode ")
          .Append(ActivationTxnBool(txn, "linkMode") ? '1' : '0').Append('\n');
        sb.Append('b').Append(" oldManaged ")
          .Append(ActivationTxnBool(txn, "oldManaged") ? '1' : '0').Append('\n');
        byte[] bytes = Encoding.UTF8.GetBytes(sb.ToString());
        byte[] hash = SHA256.HashData(bytes);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static string ActivationTxnString(JsonObject obj, string key, bool allowEmpty = false)
    {
        if (!obj.TryGetPropertyValue(key, out JsonNode? node) || !ActivationTryGetString(node, out string value))
            throw new InvalidOperationException("字段缺失或类型错误：" + key);
        if (!allowEmpty && value.Length == 0)
            throw new InvalidOperationException("字段不能为空：" + key);
        return value;
    }

    private static long ActivationTxnLong(JsonObject obj, string key)
    {
        if (!obj.TryGetPropertyValue(key, out JsonNode? node) || !ActivationTryGetLong(node, out long value))
            throw new InvalidOperationException("字段缺失或类型错误：" + key);
        return value;
    }

    private static bool ActivationTxnBool(JsonObject obj, string key)
    {
        if (!obj.TryGetPropertyValue(key, out JsonNode? node) || !ActivationTryGetBool(node, out bool value))
            throw new InvalidOperationException("字段缺失或类型错误：" + key);
        return value;
    }

    private static bool ActivationTryGetString(JsonNode? node, out string value)
    {
        value = "";
        if (node is not JsonValue v) return false;
        if (v.TryGetValue<string>(out string? s) && s is not null)
        {
            value = s;
            return true;
        }
        if (v.TryGetValue<JsonElement>(out JsonElement e) && e.ValueKind == JsonValueKind.String)
        {
            value = e.GetString() ?? "";
            return true;
        }
        return false;
    }

    private static bool ActivationTryGetLong(JsonNode? node, out long value)
    {
        value = 0;
        if (node is not JsonValue v) return false;
        if (v.TryGetValue<long>(out long l))
        {
            value = l;
            return true;
        }
        if (v.TryGetValue<int>(out int i))
        {
            value = i;
            return true;
        }
        if (v.TryGetValue<JsonElement>(out JsonElement e) &&
            e.ValueKind == JsonValueKind.Number && e.TryGetInt64(out long element))
        {
            value = element;
            return true;
        }
        return false;
    }

    private static bool ActivationTryGetBool(JsonNode? node, out bool value)
    {
        value = false;
        if (node is not JsonValue v) return false;
        if (v.TryGetValue<bool>(out bool b))
        {
            value = b;
            return true;
        }
        if (v.TryGetValue<JsonElement>(out JsonElement e))
        {
            if (e.ValueKind == JsonValueKind.True) { value = true; return true; }
            if (e.ValueKind == JsonValueKind.False) { value = false; return true; }
        }
        return false;
    }

    private static InvalidOperationException ActivationTxnFail(string detail)
    {
        return new InvalidOperationException("激活事务日志被篡改或损坏：" + detail);
    }

    private static bool ActivationIsSha256(string? value)
    {
        if (value is null || value.Length != 64) return false;
        foreach (char c in value)
        {
            if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))) return false;
        }
        return true;
    }

    private static bool ActivationIsId(string? id)
    {
        if (id is null || id.Length != 28) return false;
        for (int i = 0; i < id.Length; i++)
        {
            char c = id[i];
            if (i == 8 || i == 15 || i == 19)
            {
                if (c != '-') return false;
            }
            else if (i >= 20)
            {
                if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))) return false;
            }
            else
            {
                if (c < '0' || c > '9') return false;
            }
        }
        return true;
    }

    private static bool ActivationPathEq(string? a, string? b)
    {
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;
        try
        {
            string fullA = Path.TrimEndingDirectorySeparator(Path.GetFullPath(a));
            string fullB = Path.TrimEndingDirectorySeparator(Path.GetFullPath(b));
            return string.Equals(fullA, fullB, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static bool ActivationSameVolume(string a, string b)
    {
        string? rootA = Path.GetPathRoot(Path.GetFullPath(a));
        string? rootB = Path.GetPathRoot(Path.GetFullPath(b));
        return !string.IsNullOrEmpty(rootA) &&
               string.Equals(rootA, rootB, StringComparison.OrdinalIgnoreCase);
    }

    private readonly struct ActivationTargetInfo
    {
        public ActivationTargetInfo(string kind, string linkTarget, string hash)
        {
            Kind = kind;
            LinkTarget = linkTarget;
            Hash = hash;
        }

        public string Kind { get; }
        public string LinkTarget { get; }
        public string Hash { get; }
    }

    private sealed class ActivationRepairAction
    {
        public ActivationRepairAction(string sub, string profileSub, string path, string action, string profileHash, string currentHash)
        {
            Sub = sub;
            ProfileSub = profileSub;
            Path = path;
            Action = action;
            ProfileHash = profileHash;
            CurrentHash = currentHash;
        }

        public string Sub { get; }
        public string ProfileSub { get; }
        public string Path { get; }
        public string Action { get; }
        public string ProfileHash { get; }
        public string CurrentHash { get; }
    }
}
