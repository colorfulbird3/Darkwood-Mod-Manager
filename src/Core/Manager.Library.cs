using System.Security.Cryptography;
using System.Text;

namespace Dmm;

public sealed partial class Manager
{
    public const string DmfAdapterId = "com.darkwood.multiplayer.framework.rebuilt.adapter";

    public List<Mod> LibraryItems() => Packages.List(L);

    // Store only. Never deploy a download or change a profile.
    public Mod? AddDownloadToLibrary(string path)
    {
        if (!string.Equals(Path.GetExtension(path), ".zip", StringComparison.OrdinalIgnoreCase)) return null;
        return Locked<Mod?>(() =>
        {
            var draft = Packages.Inspect(L, path);
            try
            {
                if (draft.NeedsMapping) return null;
                RestoreLibraryPackage(draft.Mod);
                return Packages.Commit(L, draft);
            }
            finally { Packages.DiscardMarketPreview(draft); }
        });
    }

    // Old builds copied the complete installer tree under plugins. Verify both the
    // old tree and the recovered plugin subset before accepting a different digest.
    public void RepairDmfInstaller(Mod old)
    {
        if (old.Id != DmfAdapterId)
            throw new InvalidOperationException("请选择旧版 DMF 安装包。");
        string stored = L.Package(old);
        CheckLibraryFiles(stored, old);
        string plugins = Path.Combine(L.Payload(old), "Payload", "BepInEx", "plugins");
        string zip = Path.Combine(stored, "original.zip");
        Preview fresh = Preview(File.Exists(zip) ? zip : Path.Combine(stored, "original"));
        if (fresh.Mod.Id != DmfAdapterId || fresh.NeedsMapping || fresh.Files.Length != 8 ||
            !string.Equals(fresh.Mod.Sha256, Fs.Tree(plugins), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("原包里的插件与上次记录不同。请重新选择可信的 DMF 安装包。");
        Install(fresh);
    }

    private static bool SameSlot(Mod a, Mod b) =>
        string.Equals(a.Id, b.Id, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(a.Version, b.Version, StringComparison.OrdinalIgnoreCase);

    // The version remains immutable. A detached package can be recovered by profile rollback.
    private string LibraryArchive(Mod item)
    {
        string key = Fs.Name(item.Id).ToUpperInvariant() + "\n" + Fs.Name(item.Version).ToUpperInvariant();
        string slot = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        string path = Path.Combine(L.Backups, "removed-mods", slot);
        Fs.Guard(path);
        return path;
    }

    private static void CheckLibraryFiles(string path, Mod expected)
    {
        Fs.Guard(path);
        var stored = Fs.Read<Mod>(Path.Combine(path, "mod.json"));
        if (!SameSlot(stored, expected) ||
            !string.Equals(stored.Sha256, expected.Sha256, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Fs.Tree(Path.Combine(path, "payload")), expected.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("这个版本的文件已变化。请刷新 MOD 库后重试，或重新下载原版。");
        _ = Fs.Files(path); // refuse reparse points, including those in the original folder
    }

    private void RestoreLibraryPackage(Mod item)
    {
        string archive = LibraryArchive(item);
        if (!Fs.Exists(archive)) return;
        string target = L.Package(item);
        Fs.Guard(target);
        if (Fs.Exists(target)) return;
        CheckLibraryFiles(archive, item);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        Fs.MoveDir(archive, target);
        Log("已从备份找回模组 " + item.Id + "@" + item.Version);
    }

    public void DeleteLibraryVersion(Mod item, string expectedProfile)
    {
        ArgumentNullException.ThrowIfNull(item);
        Locked(() =>
        {
            Ready();
            Profile active = OpsRequireActiveProfile();
            if (!string.Equals(expectedProfile, active.Name, StringComparison.Ordinal))
                throw new InvalidOperationException("当前整合包已切换，请刷新后再选要删除的版本。");
            string source = L.Package(item);
            CheckLibraryFiles(source, item);
            string archive = LibraryArchive(item);
            if (Fs.Exists(archive))
                throw new InvalidOperationException("已有同一版本的删除备份。为避免覆盖，已停止删除。");
            var users = Profiles.List(L).Where(p =>
                !string.Equals(p.Name, active.Name, StringComparison.OrdinalIgnoreCase) &&
                p.Mods.Any(m => SameSlot(m, item))).Select(p => p.Name).ToArray();
            if (users.Length != 0)
                throw new InvalidOperationException("以下整合包还在用这个版本，请先从中移除（仅禁用仍会保留）\n" +
                    string.Join("、", users));

            Directory.CreateDirectory(Path.GetDirectoryName(archive)!);
            Profile next = OpsCloneProfile(active, active.Name);
            bool attached = next.Mods.RemoveAll(m => SameSlot(m, item)) > 0;
            if (attached)
            {
                OpsEnsureErrors(Checks.Validate(L, next), "其他模组需要这个版本，无法删除");
                Activate(next, "library-remove");
            }
            // Keep the package readable throughout activation and its crash recovery.
            try
            {
                Fs.MoveDir(source, archive);
            }
            catch (Exception moveError) when (attached)
            {
                try { Activate(active, "library-undo"); }
                catch (Exception undoError)
                {
                    throw new InvalidOperationException("删除中断。请从整合包备份恢复删除前的组合。" +
                        moveError.Message + " / " + undoError.Message, moveError);
                }
                throw new InvalidOperationException("未能移到备份，已恢复原整合包。" + moveError.Message, moveError);
            }
            Log("从 MOD 库删除 " + item.Id + "@" + item.Version + "，保留在 " + archive);
        });
    }

    // Only a byte-identical, DMF-only capture may be collapsed. Never drop unrelated user files.
    private void MergeExistingDmf(Profile next, Mod replacement)
    {
        if (!string.Equals(replacement.Id, DmfAdapterId, StringComparison.OrdinalIgnoreCase)) return;
        var legacy = next.Mods.SingleOrDefault(m => m.Id == "legacy.local");
        if (legacy is null || !string.Equals(legacy.Sha256, replacement.Sha256, StringComparison.OrdinalIgnoreCase))
            return;
        if (!File.Exists(Path.Combine(L.Payload(replacement), "DarkwoodMultiplayerFramework.DarkwoodAdapter.dll")))
            return;
        CheckLibraryFiles(L.Package(legacy), legacy);
        next.Mods.Remove(legacy);
    }
}
