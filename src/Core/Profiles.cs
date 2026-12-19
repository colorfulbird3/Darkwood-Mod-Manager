#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Dmm;

public static class Profiles
{
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(false);

    public static Profile Load(Layout l, string name)
    {
        ValidateLayout(l);
        var safeName = Fs.Name(name);
        var dir = ProfileDirectory(l, safeName);
        var profile = ReadProfileDirectory(dir, $"配置档案“{safeName}”");
        if (!string.Equals(profile.Name, safeName, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"配置档案目录“{safeName}”与 profile.json 中的名称“{profile.Name}”不一致");
        return profile;
    }

    public static List<Profile> List(Layout l)
    {
        ValidateLayout(l);
        var result = new List<Profile>();
        var root = Path.GetFullPath(l.Profiles);
        Fs.Guard(root);
        if (!Fs.Exists(root))
            return result;
        if (!Directory.Exists(root))
            throw new InvalidOperationException($"配置档案根路径不是目录：{root}");

        foreach (var dir in Directory.GetDirectories(root))
        {
            var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(dir));
            result.Add(Load(l, name));
        }

        result.Sort((left, right) =>
        {
            var compared = StringComparer.OrdinalIgnoreCase.Compare(left.Name, right.Name);
            return compared != 0 ? compared : StringComparer.Ordinal.Compare(left.Name, right.Name);
        });
        return result;
    }

    public static void Create(Layout l, string name, string? copyFrom)
    {
        ValidateLayout(l);
        var safeName = Fs.Name(name);
        var target = ProfileDirectory(l, safeName);
        if (PathExists(target))
            throw new InvalidOperationException($"配置档案“{safeName}”已存在");

        string? source = null;
        string? sourceName = null;
        if (copyFrom is not null)
        {
            sourceName = Fs.Name(copyFrom);
            source = ProfileDirectory(l, sourceName);
            var sourceProfile = ReadProfileDirectory(source, $"来源配置档案“{sourceName}”");
            if (!string.Equals(sourceProfile.Name, sourceName, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"来源配置档案目录“{sourceName}”与 profile.json 中的名称“{sourceProfile.Name}”不一致");
            ValidateOptionalProfileParts(source, $"来源配置档案“{sourceName}”");
            Fs.Files(source);
            Fs.Separate(source, target);
        }

        var stage = NewTempDirectory(l, "profile-create");
        if (source is not null)
            CopyDirectory(source, stage, $"复制来源配置档案“{sourceName}”失败");

        var profile = source is not null
            ? ReadProfileDirectory(stage, "复制的配置档案")
            : new Profile { Name = safeName, Mods = new List<Mod>() };
        profile.Name = safeName;
        if (profile.Mods is null)
            profile.Mods = new List<Mod>();

        EnsureDirectory(Path.Combine(stage, "plugins"), "配置档案 plugins 目录");
        EnsureDirectory(Path.Combine(stage, "config"), "配置档案 config 目录");
        WriteJson(Path.Combine(stage, "profile.json"), profile, "profile.json");
        WriteLock(stage, profile);

        var checkedProfile = RequireCompleteProfile(stage, "新建配置档案临时目录");
        if (!string.Equals(checkedProfile.Name, safeName, StringComparison.Ordinal))
            throw new InvalidOperationException("新建配置档案的名称校验失败");

        EnsureDirectory(l.Profiles, "配置档案根目录");
        if (PathExists(target))
            throw new InvalidOperationException($"配置档案“{safeName}”已存在");
        MoveDirectory(stage, target, $"创建配置档案“{safeName}”失败");
    }

    public static void Delete(Layout l, Settings s, string name)
    {
        ValidateLayout(l);
        if (s is null)
            throw new InvalidOperationException("设置不能为空");
        var safeName = Fs.Name(name);
        if (IsProtected(s.Active, safeName) || IsProtected(s.Previous, safeName))
            throw new InvalidOperationException($"配置档案“{safeName}”是当前配置或上一配置，不能删除");

        var source = ProfileDirectory(l, safeName);
        var profile = RequireCompleteProfile(source, $"配置档案“{safeName}”");
        if (!string.Equals(profile.Name, safeName, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"配置档案目录“{safeName}”与 profile.json 中的名称“{profile.Name}”不一致");

        var treeHash = ComputeTree(source);
        EnsureDirectory(BackupRoot(l), "配置档案备份根目录");
        EnsureDirectory(MetaRoot(l), "配置档案备份元数据目录");
        var slot = AllocateBackup(l);
        Fs.Separate(source, slot.Dir);
        MoveDirectory(source, slot.Dir, $"删除配置档案“{safeName}”并移入备份失败");

        var finalHash = ComputeTree(slot.Dir);
        if (!string.Equals(treeHash, finalHash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("配置档案移入备份后的完整树哈希不一致");

        var createdUtc = DateTime.UtcNow;
        WriteTextFile(slot.HashPath, treeHash, "备份树哈希");
        WriteJson(slot.MetaPath, new ProfileBackup(slot.Id, profile.Name, createdUtc), "备份元数据");
    }

    public static ProfileBackup Backup(Layout l, string name)
    {
        ValidateLayout(l);
        var safeName = Fs.Name(name);
        var source = ProfileDirectory(l, safeName);
        var profile = RequireCompleteProfile(source, $"配置档案“{safeName}”");
        if (!string.Equals(profile.Name, safeName, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"配置档案目录“{safeName}”与 profile.json 中的名称“{profile.Name}”不一致");

        var sourceHash = ComputeTree(source);
        var stage = NewTempDirectory(l, "profile-backup");
        CopyDirectory(source, stage, $"复制配置档案“{safeName}”到临时目录失败");
        var stagedProfile = RequireCompleteProfile(stage, "配置档案备份临时副本");
        if (!string.Equals(stagedProfile.Name, profile.Name, StringComparison.Ordinal))
            throw new InvalidOperationException("备份临时副本的 profile.json 名称不一致");
        var treeHash = ComputeTree(stage);
        if (!string.Equals(sourceHash, treeHash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("备份临时副本的完整树哈希与源配置档案不一致");

        EnsureDirectory(BackupRoot(l), "配置档案备份根目录");
        EnsureDirectory(MetaRoot(l), "配置档案备份元数据目录");
        var slot = AllocateBackup(l);
        Fs.Separate(source, slot.Dir);
        MoveDirectory(stage, slot.Dir, "写入配置档案备份失败");

        var finalHash = ComputeTree(slot.Dir);
        if (!string.Equals(treeHash, finalHash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("配置档案备份的完整树哈希校验失败");

        var createdUtc = DateTime.UtcNow;
        WriteTextFile(slot.HashPath, treeHash, "备份树哈希");
        WriteJson(slot.MetaPath, new ProfileBackup(slot.Id, stagedProfile.Name, createdUtc), "备份元数据");
        return new ProfileBackup(slot.Id, stagedProfile.Name, createdUtc);
    }

    public static List<ProfileBackup> History(Layout l)
    {
        ValidateLayout(l);
        var result = new List<ProfileBackup>();
        var root = Path.GetFullPath(MetaRoot(l));
        Fs.Guard(root);
        if (!Fs.Exists(root))
            return result;
        if (!Directory.Exists(root))
            throw new InvalidOperationException($"配置档案备份元数据路径不是目录：{root}");

        var files = Directory.GetFiles(root, "*.json", SearchOption.TopDirectoryOnly);
        Array.Sort(files, StringComparer.Ordinal);
        foreach (var file in files)
        {
            var id = Path.GetFileNameWithoutExtension(file);
            Fs.Name(id);
            var meta = ReadMeta(file);
            if (!string.Equals(meta.Id, id, StringComparison.Ordinal))
                throw new InvalidOperationException($"备份元数据标识“{meta.Id}”与文件名“{id}”不一致");
            if (string.IsNullOrWhiteSpace(meta.Name))
                throw new InvalidOperationException($"备份“{id}”的元数据缺少名称");
            Fs.Name(meta.Name);
            result.Add(meta);
        }

        result.Sort((left, right) =>
        {
            var compared = right.CreatedUtc.CompareTo(left.CreatedUtc);
            return compared != 0 ? compared : StringComparer.Ordinal.Compare(right.Id, left.Id);
        });
        return result;
    }

    public static Profile FromBackup(Layout l, string id)
    {
        ValidateLayout(l);
        var safeId = Fs.Name(id);
        var backupDir = BackupDirectory(l, safeId);
        var metaPath = MetaFilePath(l, safeId, ".json");
        var hashPath = MetaFilePath(l, safeId, ".sha256");
        RequireDirectory(backupDir, $"配置档案备份“{safeId}”不存在或不是目录：{backupDir}");
        RequireFile(metaPath, $"配置档案备份“{safeId}”缺少元数据：{metaPath}");
        RequireFile(hashPath, $"配置档案备份“{safeId}”缺少完整树哈希：{hashPath}");

        var meta = ReadMeta(metaPath);
        if (!string.Equals(meta.Id, safeId, StringComparison.Ordinal))
            throw new InvalidOperationException($"备份元数据标识“{meta.Id}”与请求标识“{safeId}”不一致");
        if (string.IsNullOrWhiteSpace(meta.Name))
            throw new InvalidOperationException($"配置档案备份“{safeId}”的元数据缺少名称");
        var safeName = Fs.Name(meta.Name);
        if (!string.Equals(safeName, meta.Name, StringComparison.Ordinal))
            throw new InvalidOperationException($"配置档案备份“{safeId}”的名称无效：{meta.Name}");

        var profile = RequireCompleteProfile(backupDir, $"配置档案备份“{safeId}”");
        if (!string.Equals(profile.Name, meta.Name, StringComparison.Ordinal))
            throw new InvalidOperationException($"配置档案备份“{safeId}”的 profile.json 名称与元数据不一致");
        var storedHash = ReadStoredHash(hashPath, safeId);
        var actualHash = ComputeTree(backupDir);
        if (!string.Equals(storedHash, actualHash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"配置档案备份“{safeId}”的完整树哈希校验失败");

        var target = ProfileDirectory(l, safeName);
        if (PathExists(target))
            throw new InvalidOperationException($"配置档案“{safeName}”已存在，不能从备份覆盖");
        Fs.Separate(backupDir, target);

        var stage = NewTempDirectory(l, "profile-restore");
        CopyDirectory(backupDir, stage, $"从备份“{safeId}”恢复配置档案失败");
        var stagedProfile = RequireCompleteProfile(stage, "配置档案恢复临时目录");
        if (!string.Equals(stagedProfile.Name, meta.Name, StringComparison.Ordinal))
            throw new InvalidOperationException("恢复临时副本的 profile.json 名称不一致");
        var stagedHash = ComputeTree(stage);
        if (!string.Equals(storedHash, stagedHash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("恢复临时副本的完整树哈希校验失败");

        EnsureDirectory(l.Profiles, "配置档案根目录");
        if (PathExists(target))
            throw new InvalidOperationException($"配置档案“{safeName}”已存在，不能从备份覆盖");
        MoveDirectory(stage, target, $"恢复配置档案“{safeName}”失败");
        return Load(l, safeName);
    }

    public static string BackupPath(Layout l, string id)
    {
        ValidateLayout(l);
        var safeId = Fs.Name(id);
        return BackupDirectory(l, safeId);
    }

    private static void ValidateLayout(Layout l)
    {
        if (l is null)
            throw new InvalidOperationException("布局不能为空");
        if (string.IsNullOrWhiteSpace(l.Root))
            throw new InvalidOperationException("布局根目录为空");
        Fs.Guard(l.Root);
    }

    private static string ProfileDirectory(Layout l, string name)
    {
        var safeName = Fs.Name(name);
        var root = Path.GetFullPath(l.Profiles);
        Fs.Guard(root);
        var dir = Path.GetFullPath(l.ProfileDir(safeName));
        EnsureDirectChild(root, dir, safeName);
        return dir;
    }

    private static string BackupRoot(Layout l)
    {
        return Path.GetFullPath(Path.Combine(l.Backups, "profiles"));
    }

    private static string MetaRoot(Layout l)
    {
        return Path.GetFullPath(Path.Combine(l.Backups, "profile-meta"));
    }

    private static string BackupDirectory(Layout l, string id)
    {
        var safeId = Fs.Name(id);
        var root = BackupRoot(l);
        Fs.Guard(root);
        var dir = Path.GetFullPath(Path.Combine(root, safeId));
        EnsureDirectChild(root, dir, safeId);
        return dir;
    }

    private static string MetaFilePath(Layout l, string id, string suffix)
    {
        var safeId = Fs.Name(id);
        var root = MetaRoot(l);
        Fs.Guard(root);
        var fileName = safeId + suffix;
        var file = Path.GetFullPath(Path.Combine(root, fileName));
        EnsureDirectChild(root, file, fileName);
        return file;
    }

    private static (string Id, string Dir, string MetaPath, string HashPath) AllocateBackup(Layout l)
    {
        for (var attempt = 0; attempt < 64; attempt++)
        {
            var id = Fs.Name(l.NewId());
            var dir = BackupDirectory(l, id);
            var metaPath = MetaFilePath(l, id, ".json");
            var hashPath = MetaFilePath(l, id, ".sha256");
            if (!PathExists(dir) && !PathExists(metaPath) && !PathExists(hashPath))
                return (id, dir, metaPath, hashPath);
        }
        throw new InvalidOperationException("无法生成唯一的备份标识");
    }

    private static void EnsureDirectChild(string root, string child, string label)
    {
        var rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var childFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(child));
        var parent = Path.GetDirectoryName(childFull);
        if (parent is not null)
            parent = Path.TrimEndingDirectorySeparator(parent);
        if (string.Equals(childFull, rootFull, StringComparison.OrdinalIgnoreCase) ||
            parent is null ||
            !string.Equals(parent, rootFull, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"名称“{label}”越界，必须是“{rootFull}”的直接子项");
    }

    private static bool PathExists(string path)
    {
        return Fs.Exists(path) || File.Exists(path) || Directory.Exists(path);
    }

    private static void RequireDirectory(string path, string message)
    {
        Fs.Guard(path);
        if (!Fs.Exists(path) || !Directory.Exists(path))
            throw new InvalidOperationException(message);
    }

    private static void RequireFile(string path, string message)
    {
        Fs.Guard(path);
        if (!Fs.Exists(path) || !File.Exists(path))
            throw new InvalidOperationException(message);
    }

    private static void EnsureDirectory(string path, string label)
    {
        Fs.Guard(path);
        if (PathExists(path))
        {
            if (!Directory.Exists(path))
                throw new InvalidOperationException($"{label}不是普通目录：{path}");
            return;
        }

        try
        {
            Directory.CreateDirectory(path);
        }
        catch (Exception ex) when (ex is not InvalidOperationException)
        {
            throw new InvalidOperationException($"无法创建{label}：{ex.Message}", ex);
        }
        Fs.Guard(path);
    }

    private static string NewTempDirectory(Layout l, string prefix)
    {
        var tempRoot = Path.GetFullPath(l.Temp);
        EnsureDirectory(tempRoot, "临时目录");
        for (var attempt = 0; attempt < 64; attempt++)
        {
            var candidate = Path.GetFullPath(Path.Combine(tempRoot, prefix + "-" + Guid.NewGuid().ToString("N")));
            EnsureDirectChild(tempRoot, candidate, prefix);
            if (PathExists(candidate))
                continue;
            try
            {
                Directory.CreateDirectory(candidate);
            }
            catch (Exception ex) when (ex is not InvalidOperationException)
            {
                throw new InvalidOperationException($"无法创建临时目录：{ex.Message}", ex);
            }
            Fs.Guard(candidate);
            return candidate;
        }
        throw new InvalidOperationException("无法分配唯一的临时目录");
    }

    private static void CopyDirectory(string source, string destination, string message)
    {
        Fs.Guard(source);
        Fs.Guard(destination);
        try
        {
            Fs.Copy(source, destination);
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"{message}：{ex.Message}", ex);
        }
    }

    private static void MoveDirectory(string source, string destination, string message)
    {
        Fs.Guard(source);
        Fs.Guard(destination);
        try
        {
            Fs.MoveDir(source, destination);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"{message}：{ex.Message}", ex);
        }
    }

    private static void WriteJson<T>(string path, T value, string label)
    {
        Fs.Guard(path);
        try
        {
            Fs.Write(path, value);
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"写入{label}失败：{ex.Message}", ex);
        }
    }

    private static void WriteTextFile(string path, string content, string label)
    {
        Fs.Guard(path);
        if (PathExists(path) && !File.Exists(path))
            throw new InvalidOperationException($"{label}路径不是普通文件：{path}");
        try
        {
            File.WriteAllText(path, content, Utf8NoBom);
        }
        catch (Exception ex) when (ex is not InvalidOperationException)
        {
            throw new InvalidOperationException($"写入{label}失败：{ex.Message}", ex);
        }
    }

    private static void WriteLock(string directory, Profile profile)
    {
        var lockJson = Checks.Lock(profile);
        if (string.IsNullOrWhiteSpace(lockJson))
            throw new InvalidOperationException("生成的 lock.json 为空");
        WriteTextFile(Path.Combine(directory, "lock.json"), lockJson, "lock.json");
    }

    private static Profile ReadProfileDirectory(string dir, string label)
    {
        RequireDirectory(dir, $"{label}不存在或不是目录：{dir}");
        Fs.Guard(dir);
        var profileJson = Path.Combine(dir, "profile.json");
        RequireFile(profileJson, $"{label}缺少 profile.json：{dir}");
        return ReadProfileFile(profileJson, label);
    }

    private static Profile ReadProfileFile(string path, string label)
    {
        Fs.Guard(path);
        if (!File.Exists(path))
            throw new InvalidOperationException($"{label}缺少 profile.json：{path}");

        Profile? profile;
        try
        {
            profile = Fs.Read<Profile>(path);
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"{label}的 profile.json 无法读取：{ex.Message}", ex);
        }

        if (profile is null)
            throw new InvalidOperationException($"{label}的 profile.json 内容为空");
        if (string.IsNullOrWhiteSpace(profile.Name))
            throw new InvalidOperationException($"{label}的 profile.json 缺少名称");

        string safeName;
        try
        {
            safeName = Fs.Name(profile.Name);
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"{label}的配置档案名称无效：{profile.Name}", ex);
        }
        if (!string.Equals(safeName, profile.Name, StringComparison.Ordinal))
            throw new InvalidOperationException($"{label}的配置档案名称无效：{profile.Name}");

        if (profile.Mods is null)
            profile.Mods = new List<Mod>();
        foreach (var mod in profile.Mods)
        {
            if (mod is null)
                throw new InvalidOperationException($"{label}的 profile.json 的 mods 包含空项");
        }
        return profile;
    }

    private static Profile RequireCompleteProfile(string dir, string label)
    {
        var profile = ReadProfileDirectory(dir, label);
        RequireDirectory(Path.Combine(dir, "plugins"), $"{label}缺少 plugins 目录：{dir}");
        RequireDirectory(Path.Combine(dir, "config"), $"{label}缺少 config 目录：{dir}");
        RequireFile(Path.Combine(dir, "lock.json"), $"{label}缺少 lock.json：{dir}");
        Fs.Files(dir);
        return profile;
    }

    private static void ValidateOptionalProfileParts(string dir, string label)
    {
        var plugins = Path.Combine(dir, "plugins");
        if (Fs.Exists(plugins))
            RequireDirectory(plugins, $"{label}的 plugins 不是目录：{plugins}");
        var config = Path.Combine(dir, "config");
        if (Fs.Exists(config))
            RequireDirectory(config, $"{label}的 config 不是目录：{config}");
        var lockFile = Path.Combine(dir, "lock.json");
        if (Fs.Exists(lockFile))
            RequireFile(lockFile, $"{label}的 lock.json 不是文件：{lockFile}");
    }

    private static string ComputeTree(string dir)
    {
        Fs.Guard(dir);
        Fs.Files(dir);
        var hash = Fs.Tree(dir);
        if (string.IsNullOrWhiteSpace(hash))
            throw new InvalidOperationException("完整树哈希为空");
        return hash;
    }

    private static ProfileBackup ReadMeta(string path)
    {
        Fs.Guard(path);
        ProfileBackup? meta;
        try
        {
            meta = Fs.Read<ProfileBackup>(path);
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"读取备份元数据失败：{ex.Message}", ex);
        }
        if (meta is null)
            throw new InvalidOperationException("备份元数据为空");
        return meta;
    }

    private static string ReadStoredHash(string path, string id)
    {
        Fs.Guard(path);
        string text;
        try
        {
            text = File.ReadAllText(path, Encoding.UTF8);
        }
        catch (Exception ex) when (ex is not InvalidOperationException)
        {
            throw new InvalidOperationException($"读取配置档案备份“{id}”的树哈希失败：{ex.Message}", ex);
        }
        var hash = text.Trim();
        if (hash.Length == 0)
            throw new InvalidOperationException($"配置档案备份“{id}”的树哈希为空");
        return hash;
    }

    private static bool IsProtected(string? protectedName, string name)
    {
        return !string.IsNullOrWhiteSpace(protectedName) &&
               string.Equals(protectedName, name, StringComparison.OrdinalIgnoreCase);
    }
}
