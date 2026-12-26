#nullable enable
using System;
using System.Collections.Generic;
using System.IO;

namespace Dmm;

public sealed partial class Manager
{
    // 首次接管：从普通目录只读捕获现有 plugins/config 为独立新 profile，再经 事务激活。
    public void Adopt(string name)
    {
        Locked<int>(() =>
        {
            if (S.Managed)
                throw new InvalidOperationException("当前安装已由 DMM 接管，不能重复执行首次接管。");
            Ready();
            string safeName = Fs.Name(name);
            Bootstrap.Capture(L, S, safeName);
            Profile captured = Profiles.Load(L, safeName);
            bool activationTried = false;
            try
            {
                OpsEnsureErrors(Checks.Validate(L, captured), "接管前校验失败");
                activationTried = true;
                Activate(captured, "adopt");
            }
            catch (Exception ex)
            {
                string cleanup;
                try
                {
                    cleanup = OpsCleanupCapturedProfile(safeName, activationTried);
                }
                catch (Exception cleanupEx)
                {
                    cleanup = "；清理未激活的捕获配置失败：" + cleanupEx.Message;
                }
                if (cleanup.Length == 0 && ex is InvalidOperationException) throw;
                throw new InvalidOperationException("首次接管失败：" + ex.Message + cleanup, ex);
            }
            Log("首次接管完成，已捕获并激活配置：“" + safeName + "”。");
            return 0;
        });
    }

    public void Create(string name, string? copyFrom = null)
    {
        Locked<int>(() =>
        {
            Ready();
            string safeName = Fs.Name(name);
            string? source = copyFrom is null ? null : Fs.Name(copyFrom);
            if (source is not null && string.Equals(source, safeName, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("复制来源不能与新配置同名：" + safeName);
            Profiles.Create(L, safeName, source);
            Log(source is null
                ? "新建配置：“" + safeName + "”。"
                : "新建配置：“" + safeName + "”（复制自“" + source + "”）。");
            return 0;
        });
    }

    public void Delete(string name)
    {
        Locked<int>(() =>
        {
            Ready();
            string safeName = Fs.Name(name);
            Profiles.Delete(L, S, safeName);
            Log("删除配置（移入备份）：“" + safeName + "”。");
            return 0;
        });
    }

    public void Switch(string name)
    {
        Locked<int>(() =>
        {
            Ready();
            OpsRequireManaged();
            Profile target = Profiles.Load(L, name);
            string active = S.Active ?? "";
            if (!string.IsNullOrWhiteSpace(active) &&
                string.Equals(target.Name, active, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("配置“" + target.Name + "”已经是当前活动配置，无需切换。");
            OpsEnsureErrors(Checks.Validate(L, target), "切换前校验失败");
            Activate(target, "switch");
            Log("切换活动配置至：“" + target.Name + "”。");
            return 0;
        });
    }

    public Preview Preview(string source)
    {
        return Locked<Preview>(() => Packages.Inspect(L, source));
    }

    public void Install(Preview draft, bool enabled = true) => InstallForProfile(draft, enabled, null);

    internal void InstallForProfile(Preview draft, bool enabled, string? expected)
    {
        if (draft is null) throw new InvalidOperationException("预览草稿不能为空。");
        if (draft.Mod is null) throw new InvalidOperationException("预览草稿缺少模组元数据。");
        Locked<int>(() =>
        {
            Ready();
            Profile active = OpsRequireActiveProfile();
            if(expected!=null && active.Name!=expected) throw new InvalidOperationException("整合包已切换 / Playset changed.");
            InstallLocked(active, draft, enabled);
            return 0;
        });
    }

    internal void SyncManualDmf(string profile, Finding confirmed)
    {
        Locked(() =>
        {
            Ready();
            Profile active = OpsRequireActiveProfile();
            var checks = Doctor.Inspect(L, S, active);
            if (active.Name != profile || confirmed.Code != "dmf.manual" ||
                !checks.Contains(confirmed) || checks.Exists(f => f != confirmed && f.Level != "ok"))
                throw new InvalidOperationException("状态已变化或有其他问题，请重新体检。 / Check the playset again.");
            string plugins = S.Mode == "copy" ? Path.Combine(S.Game, "BepInEx", "plugins")
                : Path.Combine(L.ProfileDir(active.Name), "plugins");
            var draft = Packages.CaptureDmf(L, plugins, confirmed.DetectedDmfVersion ?? throw new InvalidOperationException());
            try { InstallLocked(active, draft, true); }
            finally { Packages.DiscardMarketPreview(draft); }
        });
    }

    private void InstallLocked(Profile active, Preview draft, bool enabled)
    {
        Mod wanted = draft.Mod;
        string wantedId = wanted.Id ?? "";
        string wantedName = wanted.Name ?? "";
        string wantedVersion = wanted.Version ?? "";
        if (string.IsNullOrWhiteSpace(wantedId))
            throw new InvalidOperationException("缺少模组 ID，请补全映射后再安装。");
        if (string.IsNullOrWhiteSpace(wantedName))
            throw new InvalidOperationException("缺少模组 Name，请补全映射后再安装。");
        if (string.IsNullOrWhiteSpace(wantedVersion))
            throw new InvalidOperationException("缺少模组 Version，请补全映射后再安装。");
        if (!string.Equals(wantedId, wantedId.Trim(), StringComparison.Ordinal) ||
            !string.Equals(wantedVersion, wantedVersion.Trim(), StringComparison.Ordinal))
            throw new InvalidOperationException("模组 ID 与 Version 不能包含首尾空白：ID=" + wantedId + "，Version=" + wantedVersion);

        // store 只增不改；此处会校验 payload 哈希、文件清单、包布局和映射。
        RestoreLibraryPackage(wanted);
        Mod committed = Packages.Commit(L, draft);
        if (committed is null)
            throw new InvalidOperationException("提交模组至 store 后未返回元数据：" + wantedId + "@" + wantedVersion);
        if (!string.Equals(committed.Id ?? "", wantedId, StringComparison.Ordinal))
            throw new InvalidOperationException("提交后的模组 ID 与预览映射不一致：期望 " + wantedId + "，实际 " + (committed.Id ?? ""));
        if (!string.Equals(committed.Version ?? "", wantedVersion, StringComparison.Ordinal))
            throw new InvalidOperationException("提交后的模组版本与预览映射不一致：期望 " + wantedVersion + "，实际 " + (committed.Version ?? ""));

        Mod entry = OpsCloneMod(committed);
        entry.Enabled = enabled;

        Profile next = OpsCloneProfile(active, active.Name);
        MergeExistingDmf(next, entry);
        var mods = new List<Mod>(next.Mods.Count + 1);
        bool replaced = false;
        foreach (Mod existing in next.Mods)
        {
            if (string.Equals(existing.Id, wantedId, StringComparison.OrdinalIgnoreCase))
            {
                // 同 ID 视为版本替换：新版本占据原位置，旧条目移除。
                if (!replaced)
                {
                    mods.Add(entry);
                    replaced = true;
                }
                continue;
            }
            mods.Add(existing);
        }
        if (!replaced) mods.Add(entry);
        next.Mods = mods;

        OpsEnsureErrors(Checks.Validate(L, next), "安装模组校验失败");
        Activate(next, "install");
        Log("安装模组 “" + wantedId + "@" + wantedVersion + "”" + (enabled ? "（启用）" : "（禁用）") +
            " 到配置“" + active.Name + "”。");
    }

    public void Toggle(string id, bool enabled)
    {
        Locked<int>(() =>
        {
            Ready();
            Profile active = OpsRequireActiveProfile();
            string modId = id ?? "";
            if (string.IsNullOrWhiteSpace(modId))
                throw new InvalidOperationException("模组 ID 不能为空。");

            Profile next = OpsCloneProfile(active, active.Name);
            Mod? target = null;
            int matches = 0;
            foreach (Mod mod in next.Mods)
            {
                if (string.Equals(mod.Id, modId, StringComparison.OrdinalIgnoreCase))
                {
                    target = mod;
                    matches++;
                }
            }
            if (matches == 0)
                throw new InvalidOperationException("当前组合中不存在模组：" + modId);
            if (matches > 1)
                throw new InvalidOperationException("当前组合中存在多个同 ID 的模组条目，无法确定启禁目标：" + modId);
            if (target!.Enabled == enabled) return 0;

            target.Enabled = enabled;
            OpsEnsureErrors(Checks.Validate(L, next), enabled ? "启用模组校验失败" : "禁用模组校验失败");
            Activate(next, enabled ? "enable" : "disable");
            Log((enabled ? "启用" : "禁用") + "模组：“" + modId + "”（配置“" + active.Name + "”）。");
            return 0;
        });
    }

    public void Uninstall(string id)
    {
        Locked<int>(() =>
        {
            Ready();
            Profile active = OpsRequireActiveProfile();
            string modId = id ?? "";
            if (string.IsNullOrWhiteSpace(modId))
                throw new InvalidOperationException("模组 ID 不能为空。");

            Profile next = OpsCloneProfile(active, active.Name);
            int removed = next.Mods.RemoveAll(m => string.Equals(m.Id, modId, StringComparison.OrdinalIgnoreCase));
            if (removed == 0)
                throw new InvalidOperationException("当前组合中不存在模组：" + modId);
            OpsEnsureErrors(Checks.Validate(L, next), "卸载模组校验失败");
            Activate(next, "uninstall");
            Log("从配置“" + active.Name + "”移除模组：“" + modId + "”（store 保留，未删除包）。");
            return 0;
        });
    }

    public void Rollback(string backupId)
    {
        Locked<int>(() =>
        {
            Ready();
            OpsRequireManaged();
            string safeId = Fs.Name(backupId);
            ProfileBackup meta = OpsFindBackup(safeId);

            string backupDir = Profiles.BackupPath(L, safeId);
            Fs.Guard(backupDir);
            if (!Directory.Exists(backupDir))
                throw new InvalidOperationException("配置备份目录不存在：" + backupDir);
            string backupProfileJson = Path.Combine(backupDir, "profile.json");
            Profile preview = Fs.Read<Profile>(backupProfileJson);
            if (preview is null)
                throw new InvalidOperationException("配置备份缺少有效的 profile.json：" + safeId);
            if (!string.Equals(preview.Name, meta.Name, StringComparison.Ordinal))
                throw new InvalidOperationException("配置备份“" + safeId + "”的元数据名称与 profile.json 不一致。");
            if (preview.Mods is null) preview.Mods = new List<Mod>();
            foreach (Mod saved in preview.Mods) RestoreLibraryPackage(saved);
            OpsEnsureErrors(Checks.Validate(L, preview), "配置备份校验失败");

            string targetDir = L.ProfileDir(meta.Name);
            Fs.Guard(targetDir);
            bool hadExisting = Directory.Exists(targetDir);
            if (!hadExisting && Fs.Exists(targetDir))
                throw new InvalidOperationException("配置路径被文件或异常链接占用，无法回滚：" + targetDir);

            string? holdDir = null;
            if (hadExisting)
            {
                // 先用 Profiles.Backup 保全当前同名配置，再将其移到隔离区，为 FromBackup 让出目标路径。
                Profiles.Backup(L, meta.Name);
                string quarantine = OpsQuarantineRoot();
                holdDir = Path.Combine(quarantine, "old-" + L.NewId());
                Fs.Guard(holdDir);
                if (Fs.Exists(holdDir))
                    throw new InvalidOperationException("回滚暂存路径已存在：" + holdDir);
                Fs.MoveDir(targetDir, holdDir);
            }

            try
            {
                Profile restored = Profiles.FromBackup(L, safeId);
                OpsEnsureErrors(Checks.Validate(L, restored), "恢复的配置校验失败");
                Activate(restored, "rollback");
                Log("回滚配置至备份 " + safeId + "（" + meta.Name + "）。");
            }
            catch (Exception ex)
            {
                string notes = OpsRestoreRollbackDirectory(targetDir, holdDir);
                if (notes.Length == 0 && ex is InvalidOperationException) throw;
                throw new InvalidOperationException("回滚配置失败（备份 " + safeId + "）：" + ex.Message + notes, ex);
            }
            return 0;
        });
    }

    public void RestorePrevious()
    {
        Locked<int>(() =>
        {
            Ready();
            OpsRequireManaged();
            string previous = S.Previous ?? "";
            if (string.IsNullOrWhiteSpace(previous))
                throw new InvalidOperationException("没有可恢复的上一配置（Previous 为空）。");
            string active = S.Active ?? "";
            if (!string.IsNullOrWhiteSpace(active) &&
                string.Equals(previous, active, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("上一配置与当前配置相同，无需恢复：" + previous);
            Profile target = Profiles.Load(L, previous);
            OpsEnsureErrors(Checks.Validate(L, target), "恢复上一配置前校验失败");
            Activate(target, "restore-previous");
            Log("恢复上一配置：“" + target.Name + "”。");
            return 0;
        });
    }

    public Snapshot SnapshotNow()
    {
        return Locked<Snapshot>(() =>
        {
            Ready();
            string saves = OpsRequireSaves();
            Snapshot snapshot = Vault.Take(L, saves, "手动快照");
            Log("创建存档快照：" + snapshot.Id + "（" + snapshot.Count + " 个文件，" + snapshot.Bytes + " 字节）。");
            return snapshot;
        });
    }

    public void RestoreSave(string id)
    {
        Locked<int>(() =>
        {
            Ready();
            string saves = OpsRequireSaves();
            Vault.Restore(L, saves, id);
            Log("恢复存档快照：" + id + "。");
            return 0;
        });
    }

    private void OpsRequireManaged()
    {
        if (!S.Managed)
            throw new InvalidOperationException("尚未接管游戏，不能执行该操作；请先完成首次接管（Adopt）。");
    }

    private Profile OpsRequireActiveProfile()
    {
        OpsRequireManaged();
        string active = S.Active ?? "";
        if (string.IsNullOrWhiteSpace(active))
            throw new InvalidOperationException("已接管但未设置当前活动配置（Active 为空），请先恢复或切换配置。");
        Profile profile = Profiles.Load(L, active);
        if (!string.Equals(profile.Name, active, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("活动配置名称不一致：Active=" + active + "，profile.json=" + profile.Name);
        return profile;
    }

    private string OpsRequireSaves()
    {
        string saves = S.Saves ?? "";
        if (string.IsNullOrWhiteSpace(saves))
            throw new InvalidOperationException("尚未配置存档目录（Saves），无法执行存档快照操作。");
        if (!Path.IsPathFullyQualified(saves))
            throw new InvalidOperationException("存档目录必须是绝对路径：" + saves);
        return saves;
    }

    private static void OpsEnsureErrors(List<Finding>? findings, string prefix)
    {
        if (findings is null) return;
        var errors = new List<string>();
        foreach (Finding finding in findings)
        {
            if (finding is null) continue;
            if (!string.Equals(finding.Level, "error", StringComparison.OrdinalIgnoreCase)) continue;
            string code = finding.Code ?? "";
            string message = finding.Message ?? "";
            errors.Add(code.Length == 0 ? message : code + "：" + message);
        }
        if (errors.Count > 0)
            throw new InvalidOperationException(prefix + "：" + string.Join("；", errors) + "。");
    }

    private static Profile OpsCloneProfile(Profile source, string name)
    {
        var clone = new Profile { Name = name, Mods = new List<Mod>() };
        if (source.Mods is not null)
        {
            foreach (Mod mod in source.Mods)
            {
                if (mod is not null) clone.Mods.Add(OpsCloneMod(mod));
            }
        }
        return clone;
    }

    private static Mod OpsCloneMod(Mod source)
    {
        string[] tags = source.Tags ?? Array.Empty<string>();
        string[] conflicts = source.Conflicts ?? Array.Empty<string>();
        var dependencies = new Dictionary<string, string>();
        if (source.Dependencies is not null)
        {
            foreach (KeyValuePair<string, string> pair in source.Dependencies)
            {
                dependencies[pair.Key] = pair.Value ?? "";
            }
        }
        return new Mod
        {
            Id = source.Id ?? "",
            Name = source.Name ?? "",
            Version = source.Version ?? "",
            Author = source.Author ?? "",
            Description = source.Description ?? "",
            Tags = (string[])tags.Clone(),
            Conflicts = (string[])conflicts.Clone(),
            Dependencies = dependencies,
            Sha256 = source.Sha256 ?? "",
            Enabled = source.Enabled
        };
    }

    private ProfileBackup OpsFindBackup(string safeId)
    {
        List<ProfileBackup> history = Profiles.History(L);
        foreach (ProfileBackup item in history)
        {
            if (item is not null && string.Equals(item.Id, safeId, StringComparison.Ordinal))
                return item;
        }
        throw new InvalidOperationException("配置备份不存在：" + safeId);
    }

    private string OpsQuarantineRoot()
    {
        string temp = L.Temp;
        Fs.Guard(temp);
        if (Fs.Exists(temp) && !Directory.Exists(temp))
            throw new InvalidOperationException("临时目录路径不是普通目录：" + temp);
        if (!Directory.Exists(temp))
        {
            try
            {
                Directory.CreateDirectory(temp);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                throw new InvalidOperationException("创建临时目录失败：" + temp, ex);
            }
        }
        Fs.Guard(temp);
        if (!Directory.Exists(temp))
            throw new InvalidOperationException("临时目录不可用：" + temp);

        for (int attempt = 0; attempt < 16; attempt++)
        {
            string dir = Path.Combine(temp, "quarantine-" + L.NewId());
            Fs.Guard(dir);
            if (Fs.Exists(dir)) continue;
            try
            {
                Directory.CreateDirectory(dir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                throw new InvalidOperationException("创建隔离目录失败：" + dir, ex);
            }
            Fs.Guard(dir);
            if (!Directory.Exists(dir))
                throw new InvalidOperationException("隔离目录创建后校验失败：" + dir);
            return dir;
        }
        throw new InvalidOperationException("无法分配唯一隔离目录：" + temp);
    }

    private string OpsCleanupCapturedProfile(string profileName, bool activationTried)
    {
        string profileDir = L.ProfileDir(profileName);
        if (!Directory.Exists(profileDir))
        {
            if (Fs.Exists(profileDir))
                return "；未激活的捕获配置路径异常：" + profileDir;
            return "";
        }
        Fs.Guard(profileDir);
        if (activationTried && (OpsGameReferencesProfile(profileDir) ||
            (S.Managed && string.Equals(S.Active, profileName, StringComparison.OrdinalIgnoreCase))))
            return "；激活未完成且当前状态仍引用该配置，未移动捕获配置：" + profileDir;

        string quarantine = OpsQuarantineRoot();
        string dest = Path.Combine(quarantine, "adopt-" + L.NewId());
        Fs.Guard(dest);
        if (Fs.Exists(dest))
            throw new InvalidOperationException("隔离目标已存在：" + dest);
        Fs.MoveDir(profileDir, dest);
        return "；未激活的捕获配置已隔离至 " + dest;
    }

    private bool OpsGameReferencesProfile(string profileDir)
    {
        try
        {
            string game = S.Game ?? "";
            if (string.IsNullOrWhiteSpace(game) || !Path.IsPathFullyQualified(game)) return true;
            foreach (string kind in new[] { "plugins", "config" })
            {
                string gameSub = Path.Combine(game, "BepInEx", kind);
                string? link = Links.Target(gameSub);
                if (link is null) continue;
                string expected = Path.Combine(profileDir, kind);
                string actualFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(link));
                string expectedFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(expected));
                if (string.Equals(actualFull, expectedFull, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }
        catch
        {
            // 无法确认游戏目录状态时保守保留，不移动配置。
            return true;
        }
    }

    private string OpsRestoreRollbackDirectory(string targetDir, string? holdDir)
    {
        var notes = new List<string>();
        try
        {
            Fs.Guard(targetDir);
            bool targetPresent = Directory.Exists(targetDir);
            if (!targetPresent && Fs.Exists(targetDir))
            {
                notes.Add("配置路径被文件或异常链接占用，未处理：" + targetDir);
            }
            else if (targetPresent)
            {
                string quarantine = OpsQuarantineRoot();
                string failedDir = Path.Combine(quarantine, "failed-" + L.NewId());
                Fs.Guard(failedDir);
                if (Fs.Exists(failedDir))
                    throw new InvalidOperationException("隔离路径已存在：" + failedDir);
                Fs.MoveDir(targetDir, failedDir);
                notes.Add("未提交的恢复配置已隔离至 " + failedDir);
            }
        }
        catch (Exception ex)
        {
            notes.Add("移出未提交的恢复配置失败：" + ex.Message);
        }

        if (holdDir is not null)
        {
            try
            {
                if (!Directory.Exists(holdDir))
                {
                    notes.Add("回滚前的配置目录不存在，无法还原：" + holdDir);
                }
                else if (Directory.Exists(targetDir) || Fs.Exists(targetDir))
                {
                    notes.Add("回滚前的配置仍保留在 " + holdDir + "，目标路径已被占用：" + targetDir);
                }
                else
                {
                    Fs.Guard(targetDir);
                    Fs.Guard(holdDir);
                    Fs.MoveDir(holdDir, targetDir);
                    notes.Add("已还原回滚前的配置目录");
                }
            }
            catch (Exception ex)
            {
                notes.Add("还原回滚前的配置目录失败（原目录保留在 " + holdDir + "）：" + ex.Message);
            }
        }

        if (notes.Count == 0) return "";
        return "；" + string.Join("；", notes) + "。";
    }
}
