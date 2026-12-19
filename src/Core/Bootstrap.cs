using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Dmm;

public static class Bootstrap
{
    private const string LegacyId = "legacy.local";

    public static void Capture(Layout l, Settings s, string name)
    {
        if (l is null) throw new InvalidOperationException("布局不能为空。");
        if (s is null) throw new InvalidOperationException("设置不能为空。");
        if (string.IsNullOrWhiteSpace(name)) throw new InvalidOperationException("profile 名称不能为空。");
        string profileName = Fs.Name(name);

        if (s.Managed)
            throw new InvalidOperationException("当前安装已由 DMM 接管（Managed=true），不能重复捕获现有配置。");

        if (string.IsNullOrWhiteSpace(s.Game))
            throw new InvalidOperationException("尚未配置游戏目录，无法捕获现有配置。");
        if (!Path.IsPathFullyQualified(s.Game))
            throw new InvalidOperationException("游戏目录必须为绝对路径：" + s.Game);

        string game = Path.GetFullPath(s.Game);
        Fs.Guard(game);
        if (!Directory.Exists(game))
            throw new InvalidOperationException("游戏目录不存在：" + game);

        if (Doctor.Running(game))
            throw new InvalidOperationException("游戏正在运行，请先完全退出游戏后再捕获现有配置。");

        string profileDir = l.ProfileDir(profileName);
        if (Fs.Exists(profileDir))
            throw new InvalidOperationException("目标 profile 已存在，不能覆盖：" + profileName);

        string pluginsDir = Path.Combine(game, "BepInEx", "plugins");
        string configDir = Path.Combine(game, "BepInEx", "config");

        bool pluginsPresent = Fs.Exists(pluginsDir);
        bool configPresent = Fs.Exists(configDir);

        if (pluginsPresent)
            VerifyOrdinaryTree(pluginsDir, "plugins");
        if (configPresent)
            VerifyOrdinaryTree(configDir, "config");

        string[] pluginFiles = pluginsPresent ? Fs.Files(pluginsDir) : Array.Empty<string>();
        bool hasPlugins = pluginFiles.Length > 0;

        string? entryDir = null;
        string? unique = null;
        string? packageDir = null;
        string? version = null;
        string? tree = null;
        bool packageExistedBefore = false;
        bool profileAttempted = false;
        bool success = false;

        try
        {
            Mod? legacyMod = null;

            if (hasPlugins)
            {
                Fs.Guard(l.Temp);
                if (Fs.Exists(l.Temp) && !Directory.Exists(l.Temp))
                    throw new InvalidOperationException("临时目录路径不是目录：" + l.Temp);
                Directory.CreateDirectory(l.Temp);

                unique = l.NewId();
                entryDir = Path.Combine(l.Temp, unique);
                while (Fs.Exists(entryDir))
                {
                    unique = l.NewId();
                    entryDir = Path.Combine(l.Temp, unique);
                }
                Directory.CreateDirectory(entryDir);
                Fs.Guard(entryDir);

                string originalDir = Path.Combine(entryDir, "original");
                string payloadDir = Path.Combine(entryDir, "payload");

                string sourceTree = Fs.Tree(pluginsDir);
                Fs.Copy(pluginsDir, originalDir);
                Fs.Copy(pluginsDir, payloadDir);
                tree = Fs.Tree(payloadDir);
                if (!string.Equals(Fs.Tree(originalDir), sourceTree, StringComparison.Ordinal) ||
                    !string.Equals(tree, sourceTree, StringComparison.Ordinal))
                    throw new InvalidOperationException("复制现有 plugins 后目录树不一致，已中止捕获。");

                if (tree.Length < 12)
                    throw new InvalidOperationException("目录树哈希长度不足 12 位，无法生成 legacy 包版本。");
                version = tree.Substring(0, 12);

                var draftMod = new Mod
                {
                    Id = LegacyId,
                    Name = "Legacy",
                    Version = version,
                    Author = "",
                    Description = "捕获自现有 plugins 目录的本地 legacy 包",
                    Tags = new[] { "legacy" },
                    Conflicts = Array.Empty<string>(),
                    Dependencies = new Dictionary<string, string>(),
                    Sha256 = tree,
                    Enabled = true
                };

                Fs.Write(Path.Combine(entryDir, "mod.json"), draftMod);

                string[] payloadFiles = Fs.Files(payloadDir)
                    .Select(f => Path.GetRelativePath(payloadDir, f).Replace('\\', '/'))
                    .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(f => f, StringComparer.Ordinal)
                    .ToArray();

                var preview = new Preview(
                    pluginsDir,
                    entryDir,
                    draftMod,
                    payloadFiles,
                    false,
                    "手工捕获现有 plugins，保持原始相对路径，不做单层目录剥离。");

                packageDir = l.Package(draftMod);
                packageExistedBefore = Fs.Exists(packageDir);

                if (packageExistedBefore)
                {
                    if (!Directory.Exists(packageDir))
                        throw new InvalidOperationException("已存在的 legacy 包路径不是目录：" + packageDir);
                    string existingModPath = Path.Combine(packageDir, "mod.json");
                    string existingPayload = Path.Combine(packageDir, "payload");
                    if (!File.Exists(existingModPath) || !Directory.Exists(existingPayload))
                        throw new InvalidOperationException("已存在的 legacy 包不完整：" + packageDir);
                    string existingTree = Fs.Tree(existingPayload);
                    if (!string.Equals(existingTree, tree, StringComparison.Ordinal))
                        throw new InvalidOperationException("已存在的 legacy 包内容与现有 plugins 不一致：" + packageDir);
                    Mod existingMod = Fs.Read<Mod>(existingModPath);
                    if (existingMod is null ||
                        !string.Equals(existingMod.Id, LegacyId, StringComparison.Ordinal) ||
                        !string.Equals(existingMod.Version, version, StringComparison.Ordinal) ||
                        !string.Equals(existingMod.Sha256, tree, StringComparison.Ordinal))
                        throw new InvalidOperationException("已存在的 legacy 包元数据不一致：" + packageDir);
                    if (!Directory.Exists(Path.Combine(packageDir, "original")) &&
                        !File.Exists(Path.Combine(packageDir, "original.zip")))
                        throw new InvalidOperationException("已存在的 legacy 包缺少原始备份：" + packageDir);
                    legacyMod = existingMod;
                }
                else
                {
                    legacyMod = Packages.Commit(l, preview);
                    if (legacyMod is null)
                        throw new InvalidOperationException("Packages.Commit 未返回 legacy 包信息。");
                    if (!string.Equals(legacyMod.Id, LegacyId, StringComparison.Ordinal) ||
                        !string.Equals(legacyMod.Version, version, StringComparison.Ordinal) ||
                        !string.Equals(legacyMod.Sha256, tree, StringComparison.Ordinal))
                        throw new InvalidOperationException("Packages.Commit 返回的 legacy 包信息与捕获结果不一致。");
                }

                string committedPayload = l.Payload(legacyMod);
                if (!Directory.Exists(committedPayload))
                    throw new InvalidOperationException("legacy 包缺少 payload 目录：" + committedPayload);
                if (!string.Equals(Fs.Tree(committedPayload), tree, StringComparison.Ordinal))
                    throw new InvalidOperationException("legacy 包 payload 目录树与源 plugins 不一致。");
            }

            profileAttempted = true;
            Profiles.Create(l, profileName, null);

            if (!Directory.Exists(profileDir))
                throw new InvalidOperationException("创建 profile 后未找到 profile 目录：" + profileDir);

            Profile profile = Profiles.Load(l, profileName);
            if (profile is null)
                throw new InvalidOperationException("创建 profile 后无法读取 profile：" + profileName);

            profile.Name = profileName;
            profile.Mods = new List<Mod>();
            if (legacyMod is not null)
                profile.Mods.Add(legacyMod);

            Fs.Write(Path.Combine(profileDir, "profile.json"), profile);

            string profileConfig = Path.Combine(profileDir, "config");
            if (configPresent)
            {
                Fs.Copy(configDir, profileConfig);
            }
            else
            {
                Directory.CreateDirectory(profileConfig);
            }

            string profilePlugins = Path.Combine(profileDir, "plugins");
            if (legacyMod is not null)
            {
                Fs.Copy(l.Payload(legacyMod), profilePlugins);
            }
            else
            {
                Directory.CreateDirectory(profilePlugins);
            }

            Profile saved = Profiles.Load(l, profileName);
            if (saved is null || !string.Equals(saved.Name, profileName, StringComparison.Ordinal))
                throw new InvalidOperationException("profile 写入后回读名称不一致。");

            string lockJson = Checks.Lock(saved);
            string lockPath = Path.Combine(profileDir, "lock.json");
            WriteRawTextAtomic(lockPath, lockJson);

            if (legacyMod is null)
            {
                if (saved.Mods is null || saved.Mods.Count != 0)
                    throw new InvalidOperationException("空 plugins 捕获后 profile 不应包含任何 mod。");
                if (Fs.Files(profilePlugins).Length != 0)
                    throw new InvalidOperationException("空 plugins 捕获后 profile/plugins 不应包含文件。");
            }
            else
            {
                if (saved.Mods is null || saved.Mods.Count != 1)
                    throw new InvalidOperationException("捕获后 profile 应只包含一个 legacy 包。");
                Mod savedMod = saved.Mods[0];
                if (!string.Equals(savedMod.Id, LegacyId, StringComparison.Ordinal) ||
                    !string.Equals(savedMod.Version, version ?? "", StringComparison.Ordinal) ||
                    !string.Equals(savedMod.Sha256, tree ?? "", StringComparison.Ordinal))
                    throw new InvalidOperationException("回读 profile 中的 legacy 包信息与捕获结果不一致。");
                string savedPayload = l.Payload(savedMod);
                if (!Directory.Exists(savedPayload) ||
                    !string.Equals(Fs.Tree(savedPayload), tree, StringComparison.Ordinal))
                    throw new InvalidOperationException("回读 profile 对应的 legacy 包 payload 不一致。");
                string savedPackageDir = l.Package(savedMod);
                if (!Directory.Exists(Path.Combine(savedPackageDir, "original")) &&
                    !File.Exists(Path.Combine(savedPackageDir, "original.zip")))
                    throw new InvalidOperationException("回读发现 legacy 包缺少 original。");
                if (!Directory.Exists(profilePlugins) ||
                    !string.Equals(Fs.Tree(profilePlugins), tree, StringComparison.Ordinal))
                    throw new InvalidOperationException("profile/plugins 与 legacy 包内容不一致。");
            }

            if (configPresent)
            {
                if (!string.Equals(Fs.Tree(configDir), Fs.Tree(profileConfig), StringComparison.Ordinal))
                    throw new InvalidOperationException("profile/config 与现有 config 不一致。");
            }
            else if (Fs.Files(profileConfig).Length != 0)
            {
                throw new InvalidOperationException("未发现现有 config，但 profile/config 不是空目录。");
            }

            string? lockOnDisk = File.Exists(lockPath) ? File.ReadAllText(lockPath) : null;
            if (lockOnDisk is null || !Checks.SameLock(lockJson, lockOnDisk))
                throw new InvalidOperationException("profile/lock.json 回读校验不一致。");

            List<Finding> findings = Checks.Validate(l, saved);
            ThrowOnErrors(findings, "profile/store 校验失败");

            List<Finding> drift = Checks.Drift(l, saved, profilePlugins);
            ThrowOnErrors(drift, "profile 与实际插件文件不一致");

            success = true;
        }
        catch (Exception ex)
        {
            string? quarantineRoot = null;
            var quarantineNotes = new List<string>();

            if (packageDir is not null && !packageExistedBefore && Fs.Exists(packageDir))
                TryQuarantine(l, packageDir, "package-legacy.local-" + (version ?? "unknown"), quarantineNotes, ref quarantineRoot);

            if (entryDir is not null && Fs.Exists(entryDir))
                TryQuarantine(l, entryDir, "entry-" + (unique ?? "unknown"), quarantineNotes, ref quarantineRoot);

            if (profileAttempted && Fs.Exists(profileDir))
                TryQuarantine(l, profileDir, "profile-" + profileName, quarantineNotes, ref quarantineRoot);

            if (packageDir is not null && !packageExistedBefore)
            {
                try
                {
                    string? pkgParent = Path.GetDirectoryName(packageDir);
                    if (!string.IsNullOrEmpty(pkgParent) && Directory.Exists(pkgParent) &&
                        !Directory.EnumerateFileSystemEntries(pkgParent).Any())
                        Directory.Delete(pkgParent);
                }
                catch
                {
                    // best effort cleanup of empty package parent
                }
            }

            string message = "捕获现有配置失败：" + ex.Message;
            if (quarantineRoot is not null)
                message += "；未完成目录已隔离至 " + quarantineRoot;
            if (quarantineNotes.Count > 0)
                message += "；隔离异常：" + string.Join("；", quarantineNotes);
            throw new InvalidOperationException(message, ex);
        }
        finally
        {
            if (success && entryDir is not null)
            {
                try
                {
                    if (Directory.Exists(entryDir))
                    {
                        Fs.Guard(entryDir);
                        Directory.Delete(entryDir, true);
                    }
                }
                catch
                {
                    // best effort cleanup of completed temp entry
                }
            }
        }
    }

    private static void VerifyOrdinaryTree(string root, string label)
    {
        Fs.Guard(root);
        if (!Directory.Exists(root))
            throw new InvalidOperationException(label + " 不是普通目录：" + root);

        FileAttributes rootAttrs = File.GetAttributes(root);
        if ((rootAttrs & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException(label + " 不允许是链接或重解析点：" + root);

        var options = new EnumerationOptions
        {
            RecurseSubdirectories = false,
            IgnoreInaccessible = false,
            AttributesToSkip = 0,
            ReturnSpecialDirectories = false
        };

        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            string dir = pending.Pop();
            string[] entries;
            try
            {
                entries = Directory.GetFileSystemEntries(dir, "*", options);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException("无法读取 " + label + " 目录：" + dir, ex);
            }

            foreach (string entry in entries)
            {
                Fs.Guard(entry);
                FileAttributes attrs;
                try
                {
                    attrs = File.GetAttributes(entry);
                }
                catch (Exception ex)
                {
                    throw new InvalidOperationException("无法读取 " + label + " 条目属性：" + entry, ex);
                }

                if ((attrs & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidOperationException(label + " 内不允许链接或重解析点：" + entry);

                if ((attrs & FileAttributes.Directory) != 0)
                    pending.Push(entry);
            }
        }
    }

    private static void ThrowOnErrors(List<Finding>? findings, string prefix)
    {
        if (findings is null)
            return;
        var errors = findings
            .Where(f => f is not null && string.Equals(f.Level, "error", StringComparison.OrdinalIgnoreCase))
            .Select(f => string.IsNullOrEmpty(f.Code) ? f.Message : f.Code + "：" + f.Message)
            .ToArray();
        if (errors.Length > 0)
            throw new InvalidOperationException(prefix + "：" + string.Join("；", errors));
    }

    private static void WriteRawTextAtomic(string path, string content)
    {
        string? dir = Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(dir))
            throw new InvalidOperationException("目标文件路径无效：" + path);
        Directory.CreateDirectory(dir);

        string tempPath = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(tempPath, content, new UTF8Encoding(false));
            File.Move(tempPath, path, true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { }
            }
        }
    }

    private static void TryQuarantine(
        Layout l,
        string sourcePath,
        string label,
        List<string> notes,
        ref string? quarantineRoot)
    {
        try
        {
            if (!Fs.Exists(sourcePath))
                return;

            if (quarantineRoot is null)
            {
                string baseDir = Path.Combine(l.Temp, "quarantine");
                string id = l.NewId();
                string candidate = Path.Combine(baseDir, id);
                int suffix = 1;
                while (Fs.Exists(candidate))
                {
                    candidate = Path.Combine(baseDir, id + "-" + suffix);
                    suffix++;
                }
                Directory.CreateDirectory(candidate);
                quarantineRoot = candidate;
            }

            string safeLabel = string.IsNullOrWhiteSpace(label) ? "incomplete" : label;
            string destination = Path.Combine(quarantineRoot, safeLabel);
            int extra = 1;
            while (Fs.Exists(destination))
            {
                destination = Path.Combine(quarantineRoot, safeLabel + "-" + extra);
                extra++;
            }

            Fs.MoveDir(sourcePath, destination);
        }
        catch (Exception ex)
        {
            notes.Add(label + "（" + ex.Message + "）");
        }
    }
}
