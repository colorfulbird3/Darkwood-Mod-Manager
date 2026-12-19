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

public static class Vault
{
    private const string MetaFileName = "snapshot.json";
    private const string TxnFileName = "restore.txn.json";
    private const string DataDirName = "data";
    private const int TxnVersion = 1;
    private const string PhasePrepared = "prepared";
    private const string PhaseCompleted = "completed";
    private const string PhaseAborted = "aborted";

    private static readonly HashSet<string> MetaFields = new(StringComparer.Ordinal)
    {
        "id", "reason", "createdUtc", "count", "bytes", "tree", "source"
    };

    private static readonly HashSet<string> TxnFields = new(StringComparer.Ordinal)
    {
        "version", "txnId", "snapshotId", "snapshotSource", "snapshotMetaHash",
        "tree", "count", "bytes", "saves", "parent", "temp", "old",
        "backupId", "hadOriginal", "originalTree", "originalCount",
        "originalBytes", "phase", "createdUtc", "digest"
    };

    public static Snapshot Take(Layout l, string saves, string reason)
    {
        if (l is null) throw new InvalidOperationException("布局对象不能为空");
        if (string.IsNullOrWhiteSpace(reason)) throw new InvalidOperationException("快照原因不能为空");
        ValidateSaves(l, saves, out string full, out _, out _);

        bool sourceExists = Directory.Exists(full);
        if (!sourceExists && Fs.Exists(full))
            throw new InvalidOperationException("存档路径被文件或异常链接占用，拒绝快照");
        if (!sourceExists)
        {
            // 仅允许在尚无任何已发布快照时，为首次尚不存在的存档根建立显式零文件快照。
            if (List(l).Count > 0)
                throw new InvalidOperationException("存档目录不存在且已有快照，拒绝创建空快照");
        }
        else
        {
            Fs.Guard(full);
        }

        EnsureSavesRoot(l);
        string id = "";
        string staging = "";
        string final = "";
        for (int attempt = 0; attempt < 8; attempt++)
        {
            string candidate = l.NewId();
            if (!IsId(candidate))
                throw new InvalidOperationException("生成的快照标识无效");
            string f = Path.Combine(l.SavesDir, candidate);
            string s = Path.Combine(l.SavesDir, ".tmp-" + candidate);
            if (!Fs.Exists(f) && !Fs.Exists(s) && !Directory.Exists(f) && !Directory.Exists(s))
            {
                id = candidate;
                final = f;
                staging = s;
                break;
            }
        }
        if (id.Length == 0)
            throw new InvalidOperationException("无法分配唯一快照标识");

        DateTime createdUtc = DateTime.UtcNow;
        int count;
        long bytes;
        string tree;
        try
        {
            Directory.CreateDirectory(staging);
            Fs.Guard(staging);
            string dataDir = Path.Combine(staging, DataDirName);
            Directory.CreateDirectory(dataDir);

            if (sourceExists)
            {
                Measure(full, out int beforeCount, out long beforeBytes, out string beforeTree);
                Fs.Copy(full, dataDir);
                Measure(full, out int afterCount, out long afterBytes, out string afterTree);
                if (!string.Equals(beforeTree, afterTree, StringComparison.Ordinal) ||
                    beforeCount != afterCount || beforeBytes != afterBytes)
                    throw new InvalidOperationException("快照期间存档目录发生变化，已中止");

                Measure(dataDir, out int copyCount, out long copyBytes, out string copyTree);
                if (!string.Equals(copyTree, beforeTree, StringComparison.Ordinal) ||
                    copyCount != beforeCount || copyBytes != beforeBytes)
                    throw new InvalidOperationException("快照副本核验失败，已中止");

                count = copyCount;
                bytes = copyBytes;
                tree = copyTree;
            }
            else
            {
                if (Directory.Exists(full) || Fs.Exists(full))
                    throw new InvalidOperationException("快照期间存档目录出现，已中止");
                Measure(dataDir, out count, out bytes, out tree);
                if (count != 0 || bytes != 0)
                    throw new InvalidOperationException("零文件快照核验失败，已中止");
            }

            JsonObject meta = new JsonObject
            {
                ["id"] = id,
                ["reason"] = reason,
                ["createdUtc"] = createdUtc.ToString("O", CultureInfo.InvariantCulture),
                ["count"] = count,
                ["bytes"] = bytes,
                ["tree"] = tree,
                ["source"] = full
            };
            string metaPath = Path.Combine(staging, MetaFileName);
            Fs.Write(metaPath, meta);

            ReadMeta(staging, id, out string metaReason, out DateTime metaUtc,
                out int metaCount, out long metaBytes, out string metaTree, out string metaSource, out _);
            if (!string.Equals(metaReason, reason, StringComparison.Ordinal) ||
                metaUtc != createdUtc || metaCount != count || metaBytes != bytes ||
                !string.Equals(metaTree, tree, StringComparison.Ordinal) ||
                metaSource.Length == 0 || !PathEq(metaSource, full))
                throw new InvalidOperationException("快照元数据回读核验失败，已中止");

            if (Fs.Exists(final) || Directory.Exists(final))
                throw new InvalidOperationException("快照目标已存在，拒绝覆盖");
            Fs.MoveDir(staging, final);
        }
        catch (Exception ex)
        {
            try
            {
                SafeDeleteOwnedDir(staging, l.SavesDir, ".tmp-" + id);
            }
            catch
            {
                // 清理自身暂存失败时保留暂存目录，不删除任何真实数据。
            }
            if (ex is InvalidOperationException) throw;
            throw new InvalidOperationException("创建快照失败: " + ex.Message, ex);
        }

        Log(l, "snapshot " + id + " count=" + count.ToString(CultureInfo.InvariantCulture) +
            " bytes=" + bytes.ToString(CultureInfo.InvariantCulture) + " reason=" + Sanitize(reason));
        return new Snapshot(id, reason, createdUtc, count, bytes);
    }

    public static List<Snapshot> List(Layout l)
    {
        if (l is null) throw new InvalidOperationException("布局对象不能为空");
        var result = new List<Snapshot>();
        if (!SavesRootExists(l)) return result;

        string savesDir = NormalizePathForCompare(l.SavesDir);
        string[] dirs;
        try
        {
            dirs = Directory.GetDirectories(savesDir);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("读取快照目录失败: " + ex.Message, ex);
        }

        foreach (string raw in dirs)
        {
            string id = Path.GetFileName(raw);
            if (!IsId(id)) continue;
            string dir = NormalizePathForCompare(raw);
            if (!PathEq(Path.GetDirectoryName(dir) ?? "", savesDir)) continue;
            Fs.Guard(dir);
            if (!Directory.Exists(dir))
                throw new InvalidOperationException("快照目录异常: " + id);

            ReadMeta(dir, id, out string reason, out DateTime createdUtc,
                out int count, out long bytes, out _, out _, out _);
            string dataDir = Path.Combine(dir, DataDirName);
            Fs.Guard(dataDir);
            if (!Directory.Exists(dataDir))
                throw new InvalidOperationException("快照数据目录缺失: " + id);
            result.Add(new Snapshot(id, reason, createdUtc, count, bytes));
        }

        return result
            .OrderByDescending(s => s.CreatedUtc)
            .ThenBy(s => s.Id, StringComparer.Ordinal)
            .ToList();
    }

    public static void Restore(Layout l, string saves, string id)
    {
        if (l is null) throw new InvalidOperationException("布局对象不能为空");
        ValidateSaves(l, saves, out string full, out string parent, out string name);
        if (!IsId(id)) throw new InvalidOperationException("快照标识无效");
        if (!SavesRootExists(l))
            throw new InvalidOperationException("尚无快照存储目录，无法恢复");

        string txnPath = Path.Combine(l.SavesDir, TxnFileName);
        Fs.Guard(txnPath);
        if (Directory.Exists(txnPath))
            throw new InvalidOperationException("事务日志路径异常");
        if (Fs.Exists(txnPath) || File.Exists(txnPath))
        {
            if (!File.Exists(txnPath))
                throw new InvalidOperationException("事务日志不是有效文件");
            JsonObject previous = ReadTxnValidated(l, full, out _);
            string previousPhase = RequireString(previous, "phase");
            if (!string.Equals(previousPhase, PhaseCompleted, StringComparison.Ordinal) &&
                !string.Equals(previousPhase, PhaseAborted, StringComparison.Ordinal))
                throw new InvalidOperationException("存在未完成的恢复事务，请先执行 Recover");
        }

        VerifySnapshotBound(l, full, id, out string tree, out int count, out long bytes,
            out string snapshotSource, out string metaHash);

        bool hadOriginal = Directory.Exists(full);
        if (!hadOriginal && Fs.Exists(full))
            throw new InvalidOperationException("存档路径被文件或异常链接占用，拒绝恢复");
        if (hadOriginal && count == 0)
            throw new InvalidOperationException("不能用空快照覆盖现有存档目录");

        if (!Directory.Exists(parent))
        {
            if (Fs.Exists(parent))
                throw new InvalidOperationException("存档父目录不是有效目录，无法创建同父临时目录");
            throw new InvalidOperationException("存档父目录不存在，无法创建同父临时目录");
        }
        Fs.Guard(parent);

        string backupId = "";
        string originalTree = "";
        int originalCount = 0;
        long originalBytes = 0;
        if (hadOriginal)
        {
            Snapshot backup = Take(l, saves, "恢复前备份");
            backupId = backup.Id;
            string backupDir = Path.Combine(l.SavesDir, backupId);
            ReadMeta(backupDir, backupId, out _, out _, out originalCount,
                out originalBytes, out originalTree, out string backupSource, out _);
            if (backupSource.Length == 0 || !PathEq(backupSource, full))
                throw new InvalidOperationException("恢复前备份快照来源绑定核验失败");
        }

        string txnId = l.NewId();
        if (!IsId(txnId)) throw new InvalidOperationException("生成的事务标识无效");
        string tempName = "." + name + ".dmm-restore-" + txnId + ".tmp";
        string oldName = "." + name + ".dmm-original-" + txnId;
        string temp = Path.Combine(parent, tempName);
        string old = Path.Combine(parent, oldName);
        if (Fs.Exists(temp) || Fs.Exists(old) || Directory.Exists(temp) || Directory.Exists(old))
            throw new InvalidOperationException("恢复临时路径已存在，拒绝覆盖");
        Fs.Guard(temp);
        Fs.Guard(old);

        string dataDir = Path.Combine(l.SavesDir, id, DataDirName);
        try
        {
            Directory.CreateDirectory(temp);
            Fs.Guard(temp);
            Fs.Copy(dataDir, temp);
            Measure(temp, out int tempCount, out long tempBytes, out string tempTree);
            if (tempCount != count || tempBytes != bytes ||
                !string.Equals(tempTree, tree, StringComparison.Ordinal))
                throw new InvalidOperationException("恢复临时目录核验失败，目标快照可能已被篡改");

            VerifySnapshotBound(l, full, id, out string tree2, out int count2, out long bytes2,
                out string source2, out string metaHash2);
            if (tree2 != tree || count2 != count || bytes2 != bytes ||
                !PathEq(source2, snapshotSource) ||
                !string.Equals(metaHash2, metaHash, StringComparison.Ordinal))
                throw new InvalidOperationException("准备恢复期间目标快照发生变化，已中止");

            JsonObject txn = new JsonObject
            {
                ["version"] = TxnVersion,
                ["txnId"] = txnId,
                ["snapshotId"] = id,
                ["snapshotSource"] = snapshotSource,
                ["snapshotMetaHash"] = metaHash,
                ["tree"] = tree,
                ["count"] = count,
                ["bytes"] = bytes,
                ["saves"] = full,
                ["parent"] = parent,
                ["temp"] = temp,
                ["old"] = old,
                ["backupId"] = backupId,
                ["hadOriginal"] = hadOriginal,
                ["originalTree"] = originalTree,
                ["originalCount"] = originalCount,
                ["originalBytes"] = originalBytes,
                ["phase"] = PhasePrepared,
                ["createdUtc"] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture)
            };
            string digest = TxnDigest(txn);
            txn["digest"] = digest;
            Fs.Guard(txnPath);
            Fs.Write(txnPath, txn);

            JsonObject back = ReadTxnValidated(l, full, out _);
            if (!string.Equals(RequireString(back, "phase"), PhasePrepared, StringComparison.Ordinal) ||
                !string.Equals(RequireString(back, "txnId"), txnId, StringComparison.Ordinal) ||
                !string.Equals(RequireString(back, "snapshotId"), id, StringComparison.Ordinal) ||
                !PathEq(RequireString(back, "snapshotSource"), snapshotSource) ||
                !string.Equals(RequireString(back, "digest"), digest, StringComparison.Ordinal))
                throw new InvalidOperationException("事务日志写入回读核验失败");
        }
        catch (Exception ex)
        {
            try
            {
                SafeDeleteOwnedDir(temp, parent, tempName);
            }
            catch
            {
                // 保留异常现场，交由 Recover 复核。
            }
            try
            {
                if (File.Exists(txnPath))
                {
                    JsonObject residue = ReadTxnValidated(l, full, out _);
                    if (string.Equals(RequireString(residue, "phase"), PhasePrepared, StringComparison.Ordinal))
                        ResolveTransaction(l, full, parent, name, txnPath, residue, false);
                }
            }
            catch
            {
                // 回滚失败时保留事务日志，Restore 会要求先执行 Recover。
            }
            if (ex is InvalidOperationException) throw;
            throw new InvalidOperationException("准备恢复失败: " + ex.Message, ex);
        }

        try
        {
            Fs.Guard(full);
            if (hadOriginal)
            {
                if (!Directory.Exists(full))
                    throw new InvalidOperationException("存档目录在恢复期间消失");
                if (Fs.Exists(old) || Directory.Exists(old))
                    throw new InvalidOperationException("恢复原件路径已存在，拒绝覆盖");
                Fs.MoveDir(full, old);
            }
            else
            {
                if (Directory.Exists(full) || Fs.Exists(full))
                    throw new InvalidOperationException("存档目录在恢复期间出现，拒绝覆盖");
            }

            if (!Directory.Exists(temp))
                throw new InvalidOperationException("恢复临时目录丢失");
            if (Directory.Exists(full) || Fs.Exists(full))
                throw new InvalidOperationException("存档路径被占用，拒绝覆盖");
            Fs.MoveDir(temp, full);

            Measure(full, out int restoredCount, out long restoredBytes, out string restoredTree);
            if (restoredCount != count || restoredBytes != bytes ||
                !string.Equals(restoredTree, tree, StringComparison.Ordinal))
                throw new InvalidOperationException("恢复后存档核验失败");

            VerifySnapshotBound(l, full, id, out string tree3, out int count3, out long bytes3,
                out _, out string metaHash3);
            if (tree3 != tree || count3 != count || bytes3 != bytes ||
                !string.Equals(metaHash3, metaHash, StringComparison.Ordinal))
                throw new InvalidOperationException("恢复后目标快照核验失败");
        }
        catch (Exception ex)
        {
            try
            {
                JsonObject residue = ReadTxnValidated(l, full, out _);
                ResolveTransaction(l, full, parent, name, txnPath, residue, false);
            }
            catch (Exception rollbackEx)
            {
                throw new InvalidOperationException(
                    "恢复失败且自动回滚未完成，请执行 Recover 重试: " + ex.Message + " / " + rollbackEx.Message,
                    rollbackEx);
            }
            throw new InvalidOperationException("恢复失败，已恢复原存档: " + ex.Message, ex);
        }

        try
        {
            JsonObject current = ReadTxnValidated(l, full, out _);
            if (!string.Equals(RequireString(current, "phase"), PhasePrepared, StringComparison.Ordinal))
                throw new InvalidOperationException("事务日志状态异常");
            SetTxnPhase(txnPath, current, PhaseCompleted);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                "恢复已交换并核验，但事务日志收尾失败，请执行 Recover 重试: " + ex.Message, ex);
        }

        Log(l, "restore " + id + " backup=" + backupId + " preserved=" + old);
    }

    public static void Recover(Layout l, string saves)
    {
        if (l is null) throw new InvalidOperationException("布局对象不能为空");
        ValidateSaves(l, saves, out string full, out string parent, out string name);
        if (!SavesRootExists(l)) return;

        string txnPath = Path.Combine(l.SavesDir, TxnFileName);
        Fs.Guard(txnPath);
        if (Directory.Exists(txnPath))
            throw new InvalidOperationException("事务日志路径异常");
        if (!Fs.Exists(txnPath) && !File.Exists(txnPath)) return;
        if (!File.Exists(txnPath))
            throw new InvalidOperationException("事务日志不是有效文件");

        JsonObject txn = ReadTxnValidated(l, full, out _);
        string phase = RequireString(txn, "phase");
        if (string.Equals(phase, PhaseCompleted, StringComparison.Ordinal) ||
            string.Equals(phase, PhaseAborted, StringComparison.Ordinal))
            return;
        if (!string.Equals(phase, PhasePrepared, StringComparison.Ordinal))
            throw new InvalidOperationException("事务日志阶段无效");

        if (!Directory.Exists(parent))
        {
            if (Fs.Exists(parent))
                throw new InvalidOperationException("存档父目录不是有效目录");
            throw new InvalidOperationException("存档父目录不存在，无法恢复事务");
        }
        Fs.Guard(parent);

        string snapshotId = RequireString(txn, "snapshotId");
        string snapshotSourceField = RequireString(txn, "snapshotSource");
        string metaHash = RequireString(txn, "snapshotMetaHash");
        string tree = RequireString(txn, "tree");
        int count = RequireCount(txn, "count");
        long bytes = RequireNonNegativeLong(txn, "bytes");
        if (!Path.IsPathFullyQualified(snapshotSourceField) || !PathEq(snapshotSourceField, full))
            throw new InvalidOperationException("事务日志快照来源与目标存档目录不一致，拒绝继续（目标未改动）");

        // 元数据与来源绑定核验失败时直接拒绝，不改动目标存档或回滚目录。
        ReadSnapshotMeta(l, snapshotId, out string snapshotTree, out int snapshotCount,
            out long snapshotBytes, out string snapshotSource, out string snapshotMetaHash);
        RequireSnapshotSourceBinding(snapshotId, snapshotSource, full);
        if (!PathEq(snapshotSourceField, snapshotSource))
            throw new InvalidOperationException("事务日志快照来源与快照元数据不一致，拒绝继续（目标未改动）");
        if (!string.Equals(snapshotMetaHash, metaHash, StringComparison.Ordinal) ||
            !string.Equals(snapshotTree, tree, StringComparison.Ordinal) ||
            snapshotCount != count || snapshotBytes != bytes)
            throw new InvalidOperationException("目标快照元数据与事务记录不一致，拒绝继续（目标未改动）");

        string snapshotError = "";
        bool snapshotOk = false;
        try
        {
            VerifySnapshotData(l, snapshotId, snapshotTree, snapshotCount, snapshotBytes);
            snapshotOk = true;
        }
        catch (Exception ex)
        {
            snapshotError = ex.Message;
        }

        string txnId = RequireString(txn, "txnId");
        if (!snapshotOk)
        {
            try
            {
                ResolveTransaction(l, full, parent, name, txnPath, txn, false);
            }
            catch (Exception rollbackEx)
            {
                throw new InvalidOperationException(
                    "目标快照校验失败且回滚未完成: " + snapshotError + " / " + rollbackEx.Message,
                    rollbackEx);
            }
            throw new InvalidOperationException("目标快照校验失败，已回滚原存档: " + snapshotError);
        }

        ResolveTransaction(l, full, parent, name, txnPath, txn, true);
        Log(l, "recover txn=" + txnId);
    }

    private static void ResolveTransaction(
        Layout l, string full, string parent, string name,
        string txnPath, JsonObject txn, bool allowFinalize)
    {
        string txnId = RequireString(txn, "txnId");
        string snapshotId = RequireString(txn, "snapshotId");
        string snapshotSource = RequireString(txn, "snapshotSource");
        string metaHash = RequireString(txn, "snapshotMetaHash");
        string tree = RequireString(txn, "tree");
        int count = RequireCount(txn, "count");
        long bytes = RequireNonNegativeLong(txn, "bytes");
        string temp = RequireString(txn, "temp");
        string old = RequireString(txn, "old");
        bool hadOriginal = RequireBool(txn, "hadOriginal");
        string originalTree = RequireString(txn, "originalTree", true);
        int originalCount = RequireCount(txn, "originalCount");
        long originalBytes = RequireNonNegativeLong(txn, "originalBytes");
        string phase = RequireString(txn, "phase");
        if (!string.Equals(phase, PhasePrepared, StringComparison.Ordinal)) return;

        string expectedTemp = Path.Combine(parent, "." + name + ".dmm-restore-" + txnId + ".tmp");
        string expectedOld = Path.Combine(parent, "." + name + ".dmm-original-" + txnId);
        if (!PathEq(RequireString(txn, "saves"), full) ||
            !Path.IsPathFullyQualified(snapshotSource) || !PathEq(snapshotSource, full) ||
            !PathEq(RequireString(txn, "parent"), parent) ||
            !PathEq(temp, expectedTemp) || !PathEq(old, expectedOld))
            throw new InvalidOperationException("事务日志路径被篡改，拒绝继续");

        bool savesExists = EntityDirExists(full, "存档目录");
        bool tempExists = EntityDirExists(temp, "恢复临时目录");
        bool oldExists = EntityDirExists(old, "恢复原件目录");

        if (!hadOriginal)
        {
            if (oldExists)
                throw new InvalidOperationException("恢复事务状态异常：存在未知原件目录，拒绝继续");
            if (tempExists && savesExists)
                throw new InvalidOperationException("恢复事务状态异常：临时目录与存档目录同时存在，拒绝继续");
            if (tempExists && !savesExists)
            {
                DeleteTargetCopy(temp, parent, name, txnId, tree, count, bytes);
                SetTxnPhase(txnPath, txn, PhaseAborted);
                return;
            }
            if (!tempExists && !savesExists)
            {
                SetTxnPhase(txnPath, txn, PhaseAborted);
                return;
            }

            // 临时目录不存在且存档目录存在。
            if (allowFinalize && Matches(full, tree, count, bytes) &&
                SnapshotMatches(l, full, snapshotId, metaHash, tree, count, bytes))
            {
                SetTxnPhase(txnPath, txn, PhaseCompleted);
                return;
            }
            if (allowFinalize)
                throw new InvalidOperationException("恢复事务状态异常：存档目录与事务记录不一致或快照被篡改，拒绝继续");

            if (Directory.Exists(temp) || Fs.Exists(temp))
                throw new InvalidOperationException("恢复临时路径被占用，拒绝回滚");
            Fs.MoveDir(full, temp);
            DeleteTargetCopy(temp, parent, name, txnId, tree, count, bytes);
            SetTxnPhase(txnPath, txn, PhaseAborted);
            return;
        }

        if (oldExists && savesExists && tempExists)
            throw new InvalidOperationException("恢复事务状态异常：原件、临时与存档目录同时存在，拒绝继续");

        if (oldExists && savesExists && !tempExists)
        {
            bool savesIsTarget = Matches(full, tree, count, bytes);
            if (allowFinalize && savesIsTarget &&
                SnapshotMatches(l, full, snapshotId, metaHash, tree, count, bytes))
            {
                SetTxnPhase(txnPath, txn, PhaseCompleted);
                return;
            }

            if (Directory.Exists(temp) || Fs.Exists(temp))
                throw new InvalidOperationException("恢复临时路径被占用，拒绝回滚");
            Fs.MoveDir(full, temp);
            if (Directory.Exists(full) || Fs.Exists(full))
                throw new InvalidOperationException("存档目录回滚时仍被占用");
            Fs.MoveDir(old, full);
            DeleteTargetCopy(temp, parent, name, txnId, tree, count, bytes);
            SetTxnPhase(txnPath, txn, PhaseAborted);
            return;
        }

        if (oldExists && !savesExists && tempExists)
        {
            Fs.MoveDir(old, full);
            DeleteTargetCopy(temp, parent, name, txnId, tree, count, bytes);
            SetTxnPhase(txnPath, txn, PhaseAborted);
            return;
        }

        if (oldExists && !savesExists && !tempExists)
        {
            Fs.MoveDir(old, full);
            SetTxnPhase(txnPath, txn, PhaseAborted);
            return;
        }

        if (!oldExists && savesExists && tempExists)
        {
            if (!Matches(full, originalTree, originalCount, originalBytes))
                throw new InvalidOperationException("恢复事务状态异常：存档目录与原件记录不一致，拒绝继续");
            DeleteTargetCopy(temp, parent, name, txnId, tree, count, bytes);
            SetTxnPhase(txnPath, txn, PhaseAborted);
            return;
        }

        if (!oldExists && savesExists && !tempExists)
        {
            if (!Matches(full, originalTree, originalCount, originalBytes))
                throw new InvalidOperationException("恢复事务状态异常：存档目录与原件记录不一致，拒绝继续");
            SetTxnPhase(txnPath, txn, PhaseAborted);
            return;
        }

        if (!oldExists && !savesExists && tempExists)
            throw new InvalidOperationException("恢复事务状态异常：原件与存档目录均缺失，拒绝继续");

        throw new InvalidOperationException("恢复事务状态异常：无法确定原件位置，拒绝继续");
    }

    private static void ValidateSaves(Layout l, string saves, out string full, out string parent, out string name)
    {
        if (l is null) throw new InvalidOperationException("布局对象不能为空");
        if (string.IsNullOrWhiteSpace(saves))
            throw new InvalidOperationException("存档目录路径不能为空");
        if (!Path.IsPathFullyQualified(saves))
            throw new InvalidOperationException("存档目录必须为绝对路径");

        full = NormalizePathForCompare(saves);
        string root = Path.GetPathRoot(full) ?? "";
        string checkFull = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string checkRoot = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (checkFull.Length == 0 || string.Equals(checkFull, checkRoot, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("存档目录不能是卷根目录");

        ValidateLayoutRoot(l);
        Fs.Guard(full);
        Fs.Separate(full, l.Root);

        parent = NormalizePathForCompare(
            Directory.GetParent(full)?.FullName
            ?? throw new InvalidOperationException("存档目录缺少父目录"));
        name = Path.GetFileName(full);
        if (string.IsNullOrEmpty(name))
            throw new InvalidOperationException("存档目录名称无效");
    }

    private static void ValidateLayoutRoot(Layout l)
    {
        if (l is null) throw new InvalidOperationException("布局对象不能为空");
        if (!Path.IsPathFullyQualified(l.Root))
            throw new InvalidOperationException("管理器根目录必须为绝对路径");
        Fs.Guard(l.Root);
        if (Fs.Exists(l.Root) && !Directory.Exists(l.Root))
            throw new InvalidOperationException("管理器根目录不是有效目录");
    }

    private static void EnsureSavesRoot(Layout l)
    {
        ValidateLayoutRoot(l);
        string dir = NormalizePathForCompare(l.SavesDir);
        Fs.Guard(dir);
        if (Fs.Exists(dir) && !Directory.Exists(dir))
            throw new InvalidOperationException("快照存储路径被文件或异常链接占用");
        if (!Directory.Exists(dir))
        {
            try
            {
                Directory.CreateDirectory(dir);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException("无法创建快照存储目录: " + ex.Message, ex);
            }
        }
        Fs.Guard(dir);
    }

    private static bool SavesRootExists(Layout l)
    {
        ValidateLayoutRoot(l);
        string dir = NormalizePathForCompare(l.SavesDir);
        Fs.Guard(dir);
        if (Fs.Exists(dir) && !Directory.Exists(dir))
            throw new InvalidOperationException("快照存储路径被文件或异常链接占用");
        return Directory.Exists(dir);
    }

    private static void ReadSnapshotMeta(
        Layout l, string id, out string tree, out int count, out long bytes,
        out string source, out string metaHash)
    {
        if (!IsId(id)) throw new InvalidOperationException("快照标识无效");
        string dir = Path.Combine(l.SavesDir, id);
        Fs.Guard(dir);
        if (!Directory.Exists(dir))
            throw new InvalidOperationException("快照不存在: " + id);

        ReadMeta(dir, id, out _, out _, out count, out bytes, out tree, out source, out string metaPath);
        metaHash = Fs.Hash(metaPath);
        if (!IsHash64(metaHash))
            throw new InvalidOperationException("快照元数据摘要无效: " + id);

        string dataDir = Path.Combine(dir, DataDirName);
        Fs.Guard(dataDir);
        if (!Directory.Exists(dataDir))
            throw new InvalidOperationException("快照数据目录缺失: " + id);
    }

    private static void VerifySnapshotData(
        Layout l, string id, string tree, int count, long bytes)
    {
        string dir = Path.Combine(l.SavesDir, id);
        string dataDir = Path.Combine(dir, DataDirName);
        Fs.Guard(dataDir);
        if (!Directory.Exists(dataDir))
            throw new InvalidOperationException("快照数据目录缺失: " + id);
        try
        {
            Measure(dataDir, out int actualCount, out long actualBytes, out string actualTree);
            if (actualCount != count || actualBytes != bytes ||
                !string.Equals(actualTree, tree, StringComparison.Ordinal))
                throw new InvalidOperationException("快照数据与元数据不一致，可能已被篡改: " + id);
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("快照数据核验失败: " + id + " / " + ex.Message, ex);
        }
    }

    private static void VerifySnapshot(
        Layout l, string id,
        out string tree, out int count, out long bytes, out string source, out string metaHash)
    {
        ReadSnapshotMeta(l, id, out tree, out count, out bytes, out source, out metaHash);
        VerifySnapshotData(l, id, tree, count, bytes);
    }

    private static void VerifySnapshotBound(
        Layout l, string savesFull, string id,
        out string tree, out int count, out long bytes, out string source, out string metaHash)
    {
        VerifySnapshot(l, id, out tree, out count, out bytes, out source, out metaHash);
        RequireSnapshotSourceBinding(id, source, savesFull);
    }

    private static void RequireSnapshotSourceBinding(string id, string source, string savesFull)
    {
        if (string.IsNullOrEmpty(source))
            throw new InvalidOperationException(
                "快照未绑定来源路径，原版快照仅保留只读，禁止恢复，请重新创建快照: " + id);
        if (!PathEq(source, savesFull))
            throw new InvalidOperationException(
                "快照来源与目标存档目录不一致，拒绝恢复: " + id);
    }

    private static bool SnapshotMatches(
        Layout l, string savesFull, string id, string metaHash, string tree, int count, long bytes)
    {
        try
        {
            VerifySnapshotBound(l, savesFull, id, out string t, out int c, out long b, out _, out string mh);
            return string.Equals(t, tree, StringComparison.Ordinal) &&
                   c == count && b == bytes &&
                   string.Equals(mh, metaHash, StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    private static void ReadMeta(
        string snapshotDir, string expectedId,
        out string reason, out DateTime createdUtc, out int count, out long bytes,
        out string tree, out string source, out string metaPath)
    {
        metaPath = Path.Combine(snapshotDir, MetaFileName);
        if (!File.Exists(metaPath))
            throw new InvalidOperationException("快照元数据缺失: " + expectedId);
        Fs.Guard(metaPath);
        JsonObject meta = ReadJsonObjectFile(metaPath, "快照元数据");
        try
        {
            foreach (KeyValuePair<string, JsonNode?> pair in meta)
            {
                if (!MetaFields.Contains(pair.Key))
                    throw new InvalidOperationException("包含未知字段: " + pair.Key);
            }
            string id = RequireString(meta, "id");
            if (!string.Equals(id, expectedId, StringComparison.Ordinal))
                throw new InvalidOperationException("快照元数据标识与目录不一致: " + expectedId);
            reason = RequireString(meta, "reason");
            createdUtc = RequireUtc(meta, "createdUtc");
            count = RequireCount(meta, "count");
            bytes = RequireNonNegativeLong(meta, "bytes");
            tree = RequireString(meta, "tree");
            if (meta.TryGetPropertyValue("source", out JsonNode? sourceNode))
            {
                if (!TryGetString(sourceNode, out string rawSource) || rawSource.Length == 0)
                    throw new InvalidOperationException("来源字段缺失或类型错误: source");
                if (!TryNormalizeBoundSource(rawSource, out string normalizedSource))
                    throw new InvalidOperationException("来源字段路径无效或被篡改: source");
                source = normalizedSource;
            }
            else
            {
                // 原版未绑定来源的快照保留只读，由恢复入口阻断。
                source = "";
            }
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidOperationException("快照元数据损坏或被篡改: " + expectedId + " / " + ex.Message, ex);
        }
    }

    private static bool TryNormalizeBoundSource(string raw, out string normalized)
    {
        normalized = "";
        if (string.IsNullOrWhiteSpace(raw) || !Path.IsPathFullyQualified(raw)) return false;
        try
        {
            string root = Path.GetPathRoot(raw) ?? "";
            string trimmed = raw.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string trimmedRoot = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (root.Length == 0 || trimmed.Length == 0 ||
                string.Equals(trimmed, trimmedRoot, StringComparison.OrdinalIgnoreCase))
                return false;
            Fs.Guard(raw);
            string full = NormalizePathForCompare(raw);
            if (!string.Equals(raw, full, StringComparison.OrdinalIgnoreCase)) return false;
            normalized = full;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void Measure(string dir, out int count, out long bytes, out string tree)
    {
        string[] files = Fs.Files(dir);
        long total = 0;
        foreach (string file in files)
        {
            var fi = new FileInfo(file);
            if (!fi.Exists)
                throw new InvalidOperationException("文件在统计期间消失: " + file);
            try
            {
                total = checked(total + fi.Length);
            }
            catch (OverflowException)
            {
                throw new InvalidOperationException("目录文件总大小超出范围: " + dir);
            }
        }
        count = files.Length;
        bytes = total;
        tree = Fs.Tree(dir);
    }

    private static bool Matches(string dir, string tree, int count, long bytes)
    {
        try
        {
            Measure(dir, out int c, out long b, out string t);
            return c == count && b == bytes && string.Equals(t, tree, StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    private static bool EntityDirExists(string path, string label)
    {
        Fs.Guard(path);
        if (Directory.Exists(path)) return true;
        if (Fs.Exists(path))
            throw new InvalidOperationException(label + " 路径被文件或异常链接占用，拒绝继续");
        return false;
    }

    private static void DeleteTargetCopy(
        string temp, string parent, string name, string txnId,
        string tree, int count, long bytes)
    {
        string expected = Path.Combine(parent, "." + name + ".dmm-restore-" + txnId + ".tmp");
        if (!PathEq(temp, expected))
            throw new InvalidOperationException("拒绝清理非受控恢复临时目录");
        Fs.Guard(temp);
        if (!Directory.Exists(temp))
        {
            if (Fs.Exists(temp))
                throw new InvalidOperationException("恢复临时路径异常，拒绝清理");
            return;
        }
        // 仅删除已核验为目标快照副本的临时目录；未知内容一律保留，避免误删真实数据。
        if (!Matches(temp, tree, count, bytes)) return;
        Directory.Delete(temp, true);
    }

    private static void SafeDeleteOwnedDir(string path, string parent, string expectedName)
    {
        if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(expectedName)) return;
        if (!expectedName.StartsWith(".", StringComparison.Ordinal))
            throw new InvalidOperationException("拒绝删除非受控临时目录");
        if (!Path.IsPathFullyQualified(parent) || !Path.IsPathFullyQualified(path))
            throw new InvalidOperationException("拒绝删除非绝对路径的临时目录");

        string expected = NormalizePathForCompare(Path.Combine(parent, expectedName));
        string actual = NormalizePathForCompare(path);
        if (!PathEq(actual, expected))
            throw new InvalidOperationException("拒绝删除非受控路径: " + path);
        string actualParent = NormalizePathForCompare(Path.GetDirectoryName(actual) ?? "");
        if (!PathEq(actualParent, parent))
            throw new InvalidOperationException("拒绝删除非直接子目录: " + path);
        if (File.Exists(actual) || (Fs.Exists(actual) && !Directory.Exists(actual)))
            throw new InvalidOperationException("临时路径不是有效目录，拒绝删除: " + path);
        if (!Directory.Exists(actual)) return;
        Fs.Guard(actual);
        Directory.Delete(actual, true);
    }

    private static JsonObject ReadTxnValidated(Layout l, string savesFull, out string txnPath)
    {
        txnPath = Path.Combine(l.SavesDir, TxnFileName);
        Fs.Guard(txnPath);
        if (Directory.Exists(txnPath))
            throw new InvalidOperationException("事务日志路径异常");
        if (!File.Exists(txnPath))
        {
            if (Fs.Exists(txnPath))
                throw new InvalidOperationException("事务日志路径异常");
            throw new InvalidOperationException("事务日志不存在");
        }
        JsonObject txn = ReadJsonObjectFile(txnPath, "事务日志");
        ValidateTxn(l, savesFull, txn);
        return txn;
    }

    private static void ValidateTxn(Layout l, string savesFull, JsonObject txn)
    {
        try
        {
            foreach (KeyValuePair<string, JsonNode?> pair in txn)
            {
                if (!TxnFields.Contains(pair.Key))
                    throw new InvalidOperationException("事务日志包含未知字段: " + pair.Key);
            }
            long version = RequireLong(txn, "version");
            if (version != TxnVersion)
                throw new InvalidOperationException("事务日志版本无效");

            string txnId = RequireString(txn, "txnId");
            if (!IsId(txnId)) throw new InvalidOperationException("事务标识无效");
            string snapshotId = RequireString(txn, "snapshotId");
            if (!IsId(snapshotId)) throw new InvalidOperationException("快照标识无效");
            if (!txn.TryGetPropertyValue("snapshotSource", out JsonNode? sourceNode) ||
                !TryGetString(sourceNode, out string snapshotSource) || snapshotSource.Length == 0)
                throw new InvalidOperationException("事务日志缺少快照来源绑定，拒绝继续");
            if (!TryNormalizeBoundSource(snapshotSource, out string normalizedSource) ||
                !PathEq(normalizedSource, savesFull))
                throw new InvalidOperationException("事务日志快照来源与存档路径不一致或被篡改");
            string metaHash = RequireString(txn, "snapshotMetaHash");
            if (!IsHash64(metaHash)) throw new InvalidOperationException("快照元数据摘要无效");
            RequireString(txn, "tree");
            RequireCount(txn, "count");
            RequireNonNegativeLong(txn, "bytes");

            string savesField = RequireString(txn, "saves");
            if (!Path.IsPathFullyQualified(savesField) || !PathEq(savesField, savesFull))
                throw new InvalidOperationException("事务日志存档路径不匹配");

            string parent = NormalizePathForCompare(
                Directory.GetParent(savesFull)?.FullName
                ?? throw new InvalidOperationException("存档目录缺少父目录"));
            string name = Path.GetFileName(savesFull);
            string expectedTemp = Path.Combine(parent, "." + name + ".dmm-restore-" + txnId + ".tmp");
            string expectedOld = Path.Combine(parent, "." + name + ".dmm-original-" + txnId);
            string parentField = RequireString(txn, "parent");
            string tempField = RequireString(txn, "temp");
            string oldField = RequireString(txn, "old");
            if (!Path.IsPathFullyQualified(parentField) || !PathEq(parentField, parent) ||
                !Path.IsPathFullyQualified(tempField) || !PathEq(tempField, expectedTemp) ||
                !Path.IsPathFullyQualified(oldField) || !PathEq(oldField, expectedOld))
                throw new InvalidOperationException("事务日志受限路径被篡改");

            string backupId = RequireString(txn, "backupId", true);
            if (backupId.Length > 0 && !IsId(backupId))
                throw new InvalidOperationException("事务日志备份标识无效");

            bool hadOriginal = RequireBool(txn, "hadOriginal");
            string originalTree = RequireString(txn, "originalTree", true);
            int originalCount = RequireCount(txn, "originalCount");
            long originalBytes = RequireNonNegativeLong(txn, "originalBytes");
            if (hadOriginal)
            {
                if (originalTree.Length == 0)
                    throw new InvalidOperationException("事务日志原件摘要缺失");
            }
            else
            {
                if (originalTree.Length != 0 || originalCount != 0 || originalBytes != 0)
                    throw new InvalidOperationException("事务日志原件记录无效");
            }

            string phase = RequireString(txn, "phase");
            if (!string.Equals(phase, PhasePrepared, StringComparison.Ordinal) &&
                !string.Equals(phase, PhaseCompleted, StringComparison.Ordinal) &&
                !string.Equals(phase, PhaseAborted, StringComparison.Ordinal))
                throw new InvalidOperationException("事务日志阶段无效");
            RequireUtc(txn, "createdUtc");

            string digest = RequireString(txn, "digest");
            if (!IsHash64(digest))
                throw new InvalidOperationException("事务日志摘要无效");
            string calculated = TxnDigest(txn);
            if (!string.Equals(digest, calculated, StringComparison.Ordinal))
                throw new InvalidOperationException("事务日志摘要校验失败，可能已被篡改");
        }
        catch (InvalidOperationException ex)
        {
            if (ex.Message.StartsWith("事务日志", StringComparison.Ordinal)) throw;
            throw new InvalidOperationException("事务日志字段无效: " + ex.Message, ex);
        }
    }

    private static string TxnDigest(JsonObject txn)
    {
        string[] stringKeys =
        {
            "txnId", "snapshotId", "snapshotSource", "snapshotMetaHash", "tree", "saves", "parent",
            "temp", "old", "backupId", "originalTree", "phase", "createdUtc"
        };
        var sb = new StringBuilder();
        foreach (string key in stringKeys)
        {
            string value = RequireString(txn, key, true);
            sb.Append('s').Append(' ').Append(key).Append(' ')
              .Append(value.Length.ToString(CultureInfo.InvariantCulture))
              .Append(':').Append(value).Append('\n');
        }

        string[] longKeys = { "version", "count", "bytes", "originalCount", "originalBytes" };
        foreach (string key in longKeys)
        {
            long value = RequireLong(txn, key);
            sb.Append('n').Append(' ').Append(key).Append(' ')
              .Append(value.ToString(CultureInfo.InvariantCulture)).Append('\n');
        }

        bool hadOriginal = RequireBool(txn, "hadOriginal");
        sb.Append('b').Append(" hadOriginal ").Append(hadOriginal ? '1' : '0').Append('\n');

        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static void SetTxnPhase(string txnPath, JsonObject txn, string phase)
    {
        txn["phase"] = phase;
        string digest = TxnDigest(txn);
        txn["digest"] = digest;
        try
        {
            Fs.Write(txnPath, txn);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("写入事务日志失败: " + ex.Message, ex);
        }
        JsonObject back = ReadJsonObjectFile(txnPath, "事务日志");
        string backPhase = RequireString(back, "phase");
        string backDigest = RequireString(back, "digest");
        if (!string.Equals(backPhase, phase, StringComparison.Ordinal) ||
            !string.Equals(backDigest, digest, StringComparison.Ordinal))
            throw new InvalidOperationException("事务日志写入回读核验失败");
    }

    private static JsonObject ReadJsonObjectFile(string path, string label)
    {
        try
        {
            JsonObject? obj = Fs.Read<JsonObject>(path);
            if (obj is null)
                throw new InvalidOperationException(label + "为空或损坏");
            return obj;
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(label + "损坏或被篡改: " + ex.Message, ex);
        }
    }

    private static string RequireString(JsonObject obj, string key, bool allowEmpty = false)
    {
        if (!obj.TryGetPropertyValue(key, out JsonNode? node) || !TryGetString(node, out string value))
            throw new InvalidOperationException("字段缺失或类型错误: " + key);
        if (!allowEmpty && value.Length == 0)
            throw new InvalidOperationException("字段不能为空: " + key);
        return value;
    }

    private static long RequireLong(JsonObject obj, string key)
    {
        if (!obj.TryGetPropertyValue(key, out JsonNode? node) || !TryGetLong(node, out long value))
            throw new InvalidOperationException("字段缺失或类型错误: " + key);
        return value;
    }

    private static int RequireCount(JsonObject obj, string key)
    {
        long value = RequireLong(obj, key);
        if (value < 0 || value > int.MaxValue)
            throw new InvalidOperationException("字段超出范围: " + key);
        return (int)value;
    }

    private static long RequireNonNegativeLong(JsonObject obj, string key)
    {
        long value = RequireLong(obj, key);
        if (value < 0)
            throw new InvalidOperationException("字段不能为负数: " + key);
        return value;
    }

    private static bool RequireBool(JsonObject obj, string key)
    {
        if (!obj.TryGetPropertyValue(key, out JsonNode? node) || !TryGetBool(node, out bool value))
            throw new InvalidOperationException("字段缺失或类型错误: " + key);
        return value;
    }

    private static DateTime RequireUtc(JsonObject obj, string key)
    {
        string text = RequireString(obj, key);
        if (!DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime value))
            throw new InvalidOperationException("时间字段无效: " + key);
        if (value.Kind == DateTimeKind.Unspecified)
            return DateTime.SpecifyKind(value, DateTimeKind.Utc);
        return value.ToUniversalTime();
    }

    private static bool TryGetString(JsonNode? node, out string value)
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

    private static bool TryGetLong(JsonNode? node, out long value)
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
            e.ValueKind == JsonValueKind.Number && e.TryGetInt64(out long el))
        {
            value = el;
            return true;
        }
        return false;
    }

    private static bool TryGetBool(JsonNode? node, out bool value)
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

    private static bool IsId(string? id)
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

    private static bool IsHash64(string? value)
    {
        if (value is null || value.Length != 64) return false;
        foreach (char c in value)
        {
            if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))) return false;
        }
        return true;
    }

    private static string NormalizePathForCompare(string path)
    {
        string full = Path.GetFullPath(path);
        string? root = Path.GetPathRoot(full);
        if (!string.IsNullOrEmpty(root) && full.Length > root.Length)
            full = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return full;
    }

    private static bool PathEq(string a, string b)
    {
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;
        try
        {
            return string.Equals(
                NormalizePathForCompare(a),
                NormalizePathForCompare(b),
                StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static string Sanitize(string text)
    {
        return text.Replace('\r', ' ').Replace('\n', ' ');
    }

    private static void Log(Layout l, string message)
    {
        try
        {
            Fs.Log(l, "vault " + Sanitize(message));
        }
        catch
        {
            // 审计日志为尽力而为，不因日志失败影响已经完成并核验的快照/恢复结果。
        }
    }
}
