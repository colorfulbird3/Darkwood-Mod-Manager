#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Dmm;

// 启动会话、跨实例持锁、crash 状态、启动前 lock/联机锁/实装文件校验、
// 游戏退出后的复制模式同步（复用 SyncCopy）。
public sealed partial class Manager
{
    private const int LaunchStateVersion = 1;
    private const string LaunchSessionFileName = "launch.session.json";
    private const string LaunchCrashFileName = "launch.crash.json";
    private const int LaunchMaxStateFileBytes = 1024 * 1024;

    private int _launchActive;

    public async Task<int> LaunchAsync()
    {
        bool flagOwned = false;
        FileStream? sessionLock = null;
        Process? process = null;
        string? sessionId = null;
        string? startedUtc = null;
        string game = "";
        string saves = "";
        string exe = "";
        string ours = "";
        string peerLock = "";
        string profileName = "";
        string snapshotId = "";
        string modeLabel = "link";
        bool sessionFileActive = false;

        try
        {
            if (Interlocked.CompareExchange(ref _managerLockHeld, 1, 0) != 0)
                throw new InvalidOperationException("管理器不支持嵌套或并发加锁：另一个操作正在进行，已拒绝启动游戏。");
            flagOwned = true;

            try
            {
                sessionLock = LaunchOpenManagerLock();
            }
            catch (Exception ex)
            {
                Log("launch lock acquire failed: " + ex.Message);
                throw;
            }
            Interlocked.Exchange(ref _launchActive, 1);

            try
            {
                RefreshSettingsFromDisk();
            }
            catch (Exception ex)
            {
                string readMsg = "读取设置失败，无法启动游戏：" + ex.Message;
                Log("launch rejected: " + readMsg);
                throw new InvalidOperationException(readMsg, ex);
            }

            try
            {
                EnsureGameNotRunning();
            }
            catch (Exception ex)
            {
                string runMsg = ex is InvalidOperationException
                    ? ex.Message
                    : "无法检测 Darkwood 运行状态，已拒绝启动：" + ex.Message;
                if (S is not null)
                {
                    string runSaveErr = LaunchRecordFailure(runMsg);
                    if (runSaveErr.Length > 0) runMsg += "；记录 LastError 失败：" + runSaveErr;
                }
                Log("launch rejected: " + runMsg);
                throw new InvalidOperationException(runMsg, ex);
            }

            try
            {
                LaunchHandleStaleSessionBeforeLaunch();
                Ready();
                EnsureConfiguredAndValid(out game, out saves);
                if (!S.Managed)
                    throw new InvalidOperationException("游戏尚未接管（Managed=false），已拒绝启动。");
                string activeName = S.Active ?? "";
                if (string.IsNullOrWhiteSpace(activeName))
                    throw new InvalidOperationException("已接管但未设置活动配置（Active 为空），已拒绝启动。");
                Profile profile = Profiles.Load(L, activeName);
                if (!string.Equals(profile.Name, activeName, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException(
                        "活动配置名称与 profile.json 不一致：Active=" + activeName + "，Profile=" + profile.Name);
                profileName = profile.Name;
                LaunchEnsureNoValidationErrors(Checks.Validate(L, profile), "活动配置校验失败");
                ours = Checks.Lock(profile);
                if (string.IsNullOrWhiteSpace(ours))
                    throw new InvalidOperationException("生成的当前配置 lock 内容为空，无法校验启动环境。");

                LaunchVerifyDiskLock(profileName, ours);
                peerLock = LaunchVerifyPeerLock(ours);
                LaunchRunDoctorInspect(profile);

                exe = Path.Combine(game, "Darkwood.exe");
                LaunchVerifyGameExe(exe, game);

                Snapshot snapshot;
                try
                {
                    snapshot = Vault.Take(L, saves, "启动前快照：" + profileName);
                }
                catch (Exception ex)
                {
                    throw new InvalidOperationException("启动前存档快照失败，已取消启动：" + ex.Message, ex);
                }
                if (snapshot is null)
                    throw new InvalidOperationException("启动前存档快照返回空结果，已取消启动。");
                if (string.IsNullOrWhiteSpace(snapshot.Id))
                    throw new InvalidOperationException("启动前存档快照缺少有效标识，已取消启动。");
                snapshotId = snapshot.Id;

                // 快照可能耗时，启动进程前最后复核运行状态、落盘锁与对端锁。
                EnsureGameNotRunning();
                LaunchVerifyDiskLock(profileName, ours);
                peerLock = LaunchVerifyPeerLock(ours);
                LaunchVerifyGameExe(exe, game);

                LaunchCopyModeActiveSafe(out modeLabel);
                sessionId = L.NewId();
                if (string.IsNullOrWhiteSpace(sessionId))
                    throw new InvalidOperationException("无法生成启动会话标识。");
                startedUtc = LaunchUtcNow();

                LaunchWriteSessionState(
                    sessionId, "starting", startedUtc, game, exe, profileName, snapshotId,
                    0, S.Multiplayer, peerLock, LaunchSha256Hex(ours));
                sessionFileActive = true;
                S.Session = sessionId;
                S.LastError = "";
                Save();
            }
            catch (Exception pre)
            {
                if (sessionId is not null)
                {
                    try { LaunchDeleteOwnStateFile(LaunchSessionPath()); }
                    catch (Exception cleanupEx) { Log("launch cleanup session file failed: " + cleanupEx.Message); }
                    sessionFileActive = false;
                    try { if (S is not null) S.Session = ""; }
                    catch { }
                }
                string message = "启动游戏失败：" + pre.Message;
                if (S is not null)
                {
                    string saveErr = LaunchRecordFailure(message);
                    if (saveErr.Length > 0) message += "；记录 LastError 失败：" + saveErr;
                }
                Log("launch rejected: " + message);
                throw new InvalidOperationException(message, pre);
            }

            Process startedProcess;
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo
                {
                    FileName = exe,
                    WorkingDirectory = game,
                    Arguments = "",
                    UseShellExecute = false,
                    CreateNoWindow = false
                };
                Process? started = Process.Start(psi);
                if (started is null)
                    throw new InvalidOperationException("未能创建游戏进程。");
                startedProcess = started;
            }
            catch (Exception ex)
            {
                if (sessionId is not null)
                {
                    try { LaunchDeleteOwnStateFile(LaunchSessionPath()); }
                    catch (Exception cleanupEx) { Log("launch cleanup session file failed: " + cleanupEx.Message); }
                    sessionFileActive = false;
                    try { if (S is not null) S.Session = ""; }
                    catch { }
                }
                string message = "启动游戏失败：" + ex.Message;
                if (S is not null)
                {
                    string saveErr = LaunchRecordFailure(message);
                    if (saveErr.Length > 0) message += "；记录 LastError 失败：" + saveErr;
                }
                Log("launch start failed: " + message);
                throw new InvalidOperationException(message, ex);
            }
            process = startedProcess;

            int gamePid = 0;
            try { gamePid = startedProcess.Id; }
            catch (Exception ex) { Log("launch read pid failed: " + ex.Message); }
            if (gamePid > 0)
            {
                try
                {
                    LaunchWriteSessionState(
                        sessionId!, "running", startedUtc!, game, exe, profileName, snapshotId,
                        gamePid, S.Multiplayer, peerLock, LaunchSha256Hex(ours));
                }
                catch (Exception ex)
                {
                    Log("launch failed to update session pid session=" + sessionId + " error=" + ex.Message);
                }
            }
            Log("launch started session=" + sessionId + " pid=" + gamePid.ToString(CultureInfo.InvariantCulture) +
                " profile=" + profileName + " snapshot=" + snapshotId + " mode=" + modeLabel +
                " multiplayer=" + (S.Multiplayer ? "1" : "0") + " peerLock=" + peerLock);

            LaunchWaitResult wait = await LaunchWaitForExitAsync(startedProcess, game).ConfigureAwait(false);
            string endedUtc = LaunchUtcNow();

            Exception? syncException = null;
            string syncError = "";
            try
            {
                if (CopyModeActive())
                {
                    SyncCopy();
                    Log("launch post-exit copy sync completed session=" + sessionId);
                }
            }
            catch (Exception ex)
            {
                syncException = ex;
                syncError = ex.Message;
                Log("launch post-exit copy sync failed session=" + sessionId + " error=" + ex.Message);
            }

            bool lost = wait.Lost || !wait.ExitCode.HasValue;
            int exitCode = wait.ExitCode ?? -1;
            bool abnormal = lost || exitCode != 0;

            string detail = "会话：" + (sessionId ?? "") +
                "；配置：" + profileName +
                "；游戏：" + exe +
                "；开始：" + (startedUtc ?? "") +
                "；结束：" + endedUtc +
                "；快照：" + snapshotId +
                "；模式：" + modeLabel +
                "；日志：" + LaunchLogPath();
            if (wait.Detail.Length > 0) detail += "；进程：" + wait.Detail;
            if (syncError.Length > 0) detail += "；复制模式同步错误：" + syncError;

            if (!abnormal && syncError.Length == 0)
            {
                S.Session = "";
                S.LastError = "";
                try
                {
                    Save();
                }
                catch (Exception saveEx)
                {
                    if (sessionFileActive)
                    {
                        try { LaunchDeleteOwnStateFile(LaunchSessionPath()); }
                        catch (Exception cleanupEx) { Log("launch cleanup session file failed: " + cleanupEx.Message); }
                        sessionFileActive = false;
                    }
                    string saveMsg = "游戏已正常退出（退出码 0），但保存设置状态失败：" + saveEx.Message;
                    Log("launch normal exit save failed session=" + sessionId + " error=" + saveEx.Message);
                    throw new InvalidOperationException(saveMsg, saveEx);
                }
                if (sessionFileActive)
                {
                    try { LaunchDeleteOwnStateFile(LaunchSessionPath()); }
                    catch (Exception cleanupEx) { Log("launch cleanup session file failed: " + cleanupEx.Message); }
                    sessionFileActive = false;
                }
                try { LaunchDeleteOwnStateFile(LaunchCrashPath()); }
                catch (Exception crashClearEx) { Log("launch clear crash notice failed: " + crashClearEx.Message); }
                Log("launch exited normally session=" + sessionId + " exitCode=0 snapshot=" + snapshotId +
                    " profile=" + profileName);
                return 0;
            }

            string kind;
            string headline;
            if (syncError.Length > 0 && !abnormal)
            {
                kind = "post-exit-sync";
                headline = "游戏已正常退出（退出码 0），但退出后的复制模式配置同步失败：" + syncError + "。";
            }
            else if (lost)
            {
                kind = "process-lost";
                headline = "游戏进程状态丢失，无法确认正常退出（退出码未知）。";
                if (syncError.Length > 0)
                    headline += " 退出后的复制模式配置同步也失败：" + syncError + "。";
            }
            else
            {
                kind = "nonzero-exit";
                headline = "游戏非正常退出，退出码 " + exitCode + "。";
                if (syncError.Length > 0)
                    headline += " 退出后的复制模式配置同步也失败：" + syncError + "。";
            }

            string fullMessage = detail.Length > 0 ? headline + " " + detail : headline;
            string crashWriteError = "";
            try
            {
                LaunchWriteCrashState(
                    sessionId ?? "", kind, wait.ExitCode, startedUtc ?? "", endedUtc,
                    game, exe, profileName, snapshotId, headline, detail, LaunchLogPath());
            }
            catch (Exception crashEx)
            {
                crashWriteError = crashEx.Message;
                fullMessage += "；写入崩溃提示记录失败：" + crashWriteError;
                Log("launch write crash notice failed session=" + sessionId + " error=" + crashEx.Message);
            }

            S.Session = "";
            S.LastError = fullMessage;
            string postSaveErr = "";
            try
            {
                Save();
            }
            catch (Exception saveEx)
            {
                postSaveErr = saveEx.Message;
                Log("launch save crash state failed session=" + sessionId + " error=" + saveEx.Message);
            }
            if (sessionFileActive)
            {
                try { LaunchDeleteOwnStateFile(LaunchSessionPath()); }
                catch (Exception cleanupEx) { Log("launch cleanup session file failed: " + cleanupEx.Message); }
                sessionFileActive = false;
            }
            Log("launch abnormal exit session=" + sessionId + " kind=" + kind +
                " exitCode=" + (wait.ExitCode.HasValue
                    ? wait.ExitCode.Value.ToString(CultureInfo.InvariantCulture)
                    : "unknown") +
                " syncError=" + syncError + " detail=" + detail);

            if (postSaveErr.Length > 0)
                throw new InvalidOperationException(fullMessage + "；保存 LastError 失败：" + postSaveErr);
            if (string.Equals(kind, "post-exit-sync", StringComparison.Ordinal))
                throw new InvalidOperationException(fullMessage, syncException);
            if (lost) return -1;
            return exitCode;
        }
        finally
        {
            if (process is not null)
            {
                try { process.Dispose(); }
                catch { }
            }
            if (sessionFileActive)
            {
                try { LaunchDeleteOwnStateFile(LaunchSessionPath()); }
                catch (Exception ex) { Log("launch finally cleanup session file failed: " + ex.Message); }
            }
            if (sessionLock is not null)
            {
                try { sessionLock.Dispose(); }
                catch { }
            }
            if (flagOwned)
            {
                Interlocked.Exchange(ref _launchActive, 0);
                Interlocked.Exchange(ref _managerLockHeld, 0);
            }
        }
    }

    public bool IsRunning()
    {
        if (Volatile.Read(ref _launchActive) != 0) return true;

        bool gameRunning;
        try
        {
            gameRunning = Doctor.Running(S?.Game ?? "");
        }
        catch
        {
            // 无法确认进程状态时保守视为运行中。
            return true;
        }
        if (gameRunning) return true;

        try
        {
            string sessionPath = LaunchSessionPath();
            Fs.Guard(sessionPath);
            if (!Fs.Exists(sessionPath)) return false;
            if (!File.Exists(sessionPath)) return true;
            return LaunchManagerLockBusy();
        }
        catch
        {
            return true;
        }
    }

    public string? CrashNotice()
    {
        try
        {
            string crashPath = LaunchCrashPath();
            Fs.Guard(crashPath);
            if (Fs.Exists(crashPath))
            {
                if (!File.Exists(crashPath))
                    return "检测到崩溃提示记录路径异常（不是普通文件）：" + crashPath;
                try
                {
                    JsonObject crash = LaunchReadCrashObject(crashPath);
                    return LaunchCombineCrashMessage(crash);
                }
                catch (Exception ex)
                {
                    return "检测到崩溃提示记录损坏或被篡改：" + crashPath + "：" + ex.Message;
                }
            }
            return LaunchPeekStaleSessionNotice();
        }
        catch (Exception ex)
        {
            return "读取崩溃提示失败：" + ex.Message;
        }
    }

    private FileStream LaunchOpenManagerLock()
    {
        EnsureManagerRoot();
        string lockPath = Path.Combine(L.Root, LockFileName);
        Fs.Guard(lockPath);
        if (Fs.Exists(lockPath) && !File.Exists(lockPath))
            throw new InvalidOperationException("管理器锁路径不是普通文件：" + lockPath);

        FileStream stream;
        try
        {
            stream = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None);
        }
        catch (IOException ex)
        {
            throw new InvalidOperationException("管理器正被另一个进程或并发操作占用，已拒绝启动游戏：" + L.Root, ex);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new InvalidOperationException("无法获取管理器排它锁（文件被占用或权限不足）：" + lockPath, ex);
        }

        try
        {
            Fs.Guard(lockPath);
            if (Fs.Exists(lockPath) && !File.Exists(lockPath))
                throw new InvalidOperationException("管理器锁路径不是普通文件：" + lockPath);
            return stream;
        }
        catch
        {
            try { stream.Dispose(); }
            catch { }
            throw;
        }
    }

    private bool LaunchManagerLockBusy()
    {
        string lockPath = Path.Combine(L.Root, LockFileName);
        try
        {
            Fs.Guard(lockPath);
            if (!Fs.Exists(lockPath)) return false;
            if (!File.Exists(lockPath)) return true;
            try
            {
                using (var probe = new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None))
                {
                    return false;
                }
            }
            catch (IOException)
            {
                return true;
            }
            catch (UnauthorizedAccessException)
            {
                return true;
            }
        }
        catch
        {
            return true;
        }
    }

    private string LaunchSessionPath()
    {
        return Path.Combine(L.Root, LaunchSessionFileName);
    }

    private string LaunchCrashPath()
    {
        return Path.Combine(L.Root, LaunchCrashFileName);
    }

    private string LaunchLogPath()
    {
        return Path.Combine(L.Logs, "dmm.log");
    }

    private string? LaunchPeekStaleSessionNotice()
    {
        string sessionPath = LaunchSessionPath();
        Fs.Guard(sessionPath);
        if (!Fs.Exists(sessionPath)) return null;
        if (!File.Exists(sessionPath))
            return "检测到上次启动会话记录路径异常（不是普通文件）：" + sessionPath;
        if (Volatile.Read(ref _launchActive) != 0) return null;
        if (LaunchManagerLockBusy()) return null;

        JsonObject stale;
        try
        {
            stale = LaunchReadSessionObject(sessionPath);
        }
        catch (Exception ex)
        {
            return "检测到上次启动会话记录损坏，无法确认游戏是否正常退出：" + sessionPath + "：" + ex.Message;
        }

        string sid = LaunchRequireString(stale, "sessionId", false, "启动会话记录");
        string started = LaunchRequireString(stale, "startedUtc", false, "启动会话记录");
        string gamePath = LaunchRequireString(stale, "game", false, "启动会话记录");
        string prof = LaunchRequireString(stale, "profile", false, "启动会话记录");
        long pid = LaunchRequireInteger(stale, "processId", "启动会话记录");
        string snap = LaunchRequireString(stale, "snapshotId", false, "启动会话记录");

        bool stillRunning;
        try { stillRunning = Doctor.Running(gamePath); }
        catch { stillRunning = false; }

        string msg = "检测到上次启动会话未正常结束（会话 " + sid + "，开始于 " + started +
            "，配置 " + prof + "，PID " + pid.ToString(CultureInfo.InvariantCulture) +
            "，快照 " + snap + "）。未记录正常退出。";
        if (stillRunning)
            msg += " Darkwood 进程仍在运行，但管理器会话锁已失效（管理器可能异常终止），请先确认并关闭游戏。";
        else
            msg += " 游戏进程已不存在或管理器未完成收尾。";
        msg += " 会话记录：" + sessionPath + "；日志：" + LaunchLogPath();
        return msg;
    }

    private void LaunchHandleStaleSessionBeforeLaunch()
    {
        string sessionPath = LaunchSessionPath();
        Fs.Guard(sessionPath);
        bool fileExists = Fs.Exists(sessionPath);
        string settingSession = S.Session ?? "";
        if (!fileExists && settingSession.Length == 0) return;

        string endedUtc = LaunchUtcNow();
        string sid = settingSession.Length > 0 ? settingSession : "unknown";
        string started = "";
        string gamePath = S.Game ?? "";
        string exePath = "";
        string prof = S.Active ?? "";
        string snap = "";
        string message;
        string detail;

        if (fileExists)
        {
            if (!File.Exists(sessionPath))
                throw new InvalidOperationException("启动会话记录路径异常（不是普通文件），无法安全启动：" + sessionPath);
            JsonObject? stale = null;
            string readErr = "";
            try { stale = LaunchReadSessionObject(sessionPath); }
            catch (Exception ex) { readErr = ex.Message; }

            if (stale is null)
            {
                message = "检测到上次启动会话记录损坏，无法确认游戏是否正常结束（未记录正常退出）。";
                detail = "会话记录：" + sessionPath + "；错误：" + readErr + "；日志：" + LaunchLogPath();
            }
            else
            {
                sid = LaunchRequireString(stale, "sessionId", false, "启动会话记录");
                started = LaunchRequireString(stale, "startedUtc", false, "启动会话记录");
                gamePath = LaunchRequireString(stale, "game", false, "启动会话记录");
                exePath = LaunchRequireString(stale, "exe", false, "启动会话记录");
                prof = LaunchRequireString(stale, "profile", false, "启动会话记录");
                snap = LaunchRequireString(stale, "snapshotId", false, "启动会话记录");
                long stalePid = LaunchRequireInteger(stale, "processId", "启动会话记录");
                message = "检测到上次启动会话未正常结束（管理器或游戏进程非正常退出，未记录退出码）。";
                detail = "会话：" + sid + "；开始：" + started +
                    "；进程PID：" + stalePid.ToString(CultureInfo.InvariantCulture) +
                    "；配置：" + prof + "；快照：" + snap +
                    "；会话记录：" + sessionPath + "；日志：" + LaunchLogPath();
            }
        }
        else
        {
            message = "检测到上次启动会话未正常结束（会话记录文件缺失，仅设置中保留了会话标识）。";
            detail = "会话：" + settingSession + "；配置：" + prof + "；日志：" + LaunchLogPath();
        }

        LaunchWriteCrashState(sid, "stale-session", null, started, endedUtc, gamePath, exePath, prof, snap, message, detail, LaunchLogPath());
        if (fileExists) LaunchDeleteOwnStateFile(sessionPath);
        S.Session = "";
        S.LastError = detail.Length > 0 ? message + " " + detail : message;
        Save();
        Log("launch previous abnormal session detected session=" + sid + " kind=stale-session");
    }

    private void LaunchVerifyDiskLock(string profileName, string ours)
    {
        string profileDir = L.ProfileDir(profileName);
        Fs.Guard(profileDir);
        if (Fs.Exists(profileDir) && !Directory.Exists(profileDir))
            throw new InvalidOperationException("活动配置路径不是目录，已拒绝启动：" + profileDir);
        if (!Directory.Exists(profileDir))
            throw new InvalidOperationException("活动配置目录不存在，已拒绝启动：" + profileDir);

        string lockPath = Path.Combine(profileDir, "lock.json");
        Fs.Guard(lockPath);
        if (Directory.Exists(lockPath))
            throw new InvalidOperationException("活动配置 lock.json 是目录，已拒绝启动：" + lockPath);
        if (!Fs.Exists(lockPath) || !File.Exists(lockPath))
            throw new InvalidOperationException("活动配置缺少实际落盘的 lock.json，已拒绝启动：" + lockPath);

        string diskLock = ReadTextFile(lockPath, "活动配置 lock.json");
        if (!Checks.SameLock(ours, diskLock))
            throw new InvalidOperationException(
                "活动配置 lock.json 与当前配置校验结果不一致（检测到漂移，SameLock=false），已拒绝启动：" + lockPath +
                "。请重新激活或修复活动配置后重试。");
    }

    private string LaunchVerifyPeerLock(string ours)
    {
        if (!S.Multiplayer) return "";
        string raw = S.PeerLock ?? "";
        if (string.IsNullOrWhiteSpace(raw))
            throw new InvalidOperationException("联机模式已开启但未设置对端 lock 文件路径（PeerLock），已拒绝启动。");

        string peer = NormalizeAbsolute(raw, "对端 lock 文件");
        if (Directory.Exists(peer))
            throw new InvalidOperationException("联机对端 lock 路径是目录而不是文件，已拒绝启动：" + peer);
        if (!Fs.Exists(peer) || !File.Exists(peer))
            throw new InvalidOperationException("联机模式缺少对端 lock 文件，已拒绝启动：" + peer);

        string peerText = ReadTextFile(peer, "对端 lock 文件");
        if (!Checks.SameLock(ours, peerText))
            throw new InvalidOperationException(
                "联机对端 lock 与当前活动配置不一致（对方锁缺失或版本/SHA256 不同，SameLock=false），已拒绝启动：" + peer);
        return peer;
    }

    private void LaunchRunDoctorInspect(Profile profile)
    {
        List<Finding> findings;
        try
        {
            findings = Doctor.Inspect(L, S, profile);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("启动前 Doctor.Inspect 诊断失败：" + ex.Message, ex);
        }
        if (findings is null)
            throw new InvalidOperationException("启动前 Doctor.Inspect 返回空结果，无法确认环境安全，已拒绝启动。");

        var errors = new List<string>();
        var warnings = new List<string>();
        foreach (Finding finding in findings)
        {
            if (finding is null) continue;
            string level = finding.Level ?? "";
            string code = finding.Code ?? "";
            string message = finding.Message ?? "";
            string text = code.Length > 0 ? code + "：" + message : message;
            if (string.Equals(level, "error", StringComparison.OrdinalIgnoreCase))
                errors.Add(text);
            else if (string.Equals(level, "warning", StringComparison.OrdinalIgnoreCase))
                warnings.Add(text);
        }
        foreach (string warning in warnings)
            Log("launch doctor warning: " + warning);
        if (errors.Count > 0)
            throw new InvalidOperationException("启动前 Doctor.Inspect 发现错误，已拒绝启动：" + string.Join("；", errors));
    }

    private static void LaunchEnsureNoValidationErrors(List<Finding>? findings, string prefix)
    {
        if (findings is null) return;
        var errors = new List<string>();
        foreach (Finding finding in findings)
        {
            if (finding is null) continue;
            if (!string.Equals(finding.Level ?? "", "error", StringComparison.OrdinalIgnoreCase)) continue;
            string code = finding.Code ?? "";
            string message = finding.Message ?? "";
            errors.Add(code.Length > 0 ? code + "：" + message : message);
        }
        if (errors.Count > 0)
            throw new InvalidOperationException(prefix + "：" + string.Join("；", errors) + "。");
    }

    private static void LaunchVerifyGameExe(string exe, string game)
    {
        Fs.Guard(game);
        if (!Directory.Exists(game))
            throw new InvalidOperationException("游戏目录不存在，已拒绝启动：" + game);
        Fs.Guard(exe);
        if (Directory.Exists(exe))
            throw new InvalidOperationException("游戏目录中的 Darkwood.exe 是目录，已拒绝启动：" + exe);
        if (!Fs.Exists(exe) || !File.Exists(exe))
            throw new InvalidOperationException("游戏目录缺少 Darkwood.exe，已拒绝启动：" + exe);
    }

    private bool LaunchCopyModeActiveSafe(out string mode)
    {
        try
        {
            bool copy = CopyModeActive();
            mode = copy ? "copy" : "link";
            return copy;
        }
        catch
        {
            bool copy = S.ForceCopy || string.Equals(S.Mode ?? "", "copy", StringComparison.OrdinalIgnoreCase);
            mode = copy ? "copy" : "link";
            return copy;
        }
    }

    private string LaunchRecordFailure(string message)
    {
        try
        {
            if (S is null) return "设置对象为空";
            S.LastError = message;
            Save();
            return "";
        }
        catch (Exception ex)
        {
            Log("launch failed to record LastError: " + ex.Message + " message=" + message);
            return ex.Message;
        }
    }

    private sealed class LaunchWaitResult
    {
        public bool Lost { get; set; }
        public int? ExitCode { get; set; }
        public string Detail { get; set; } = "";
    }

    private async Task<LaunchWaitResult> LaunchWaitForExitAsync(Process process, string game)
    {
        var result = new LaunchWaitResult();
        try
        {
            await process.WaitForExitAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            result.Lost = true;
            result.Detail = "等待游戏进程退出时发生异常：" + ex.Message;
            Log("launch wait exception: " + ex.Message);
        }

        if (result.Lost)
        {
            bool stillRunning = LaunchIsGameStillRunning(process, game);
            int polls = 0;
            while (stillRunning)
            {
                try { await Task.Delay(500).ConfigureAwait(false); }
                catch (Exception delayEx)
                {
                    result.Detail += "；等待重试被中断：" + delayEx.Message;
                    break;
                }
                polls++;
                stillRunning = LaunchIsGameStillRunning(process, game);
                if (polls % 120 == 0)
                    Log("launch still waiting for game process after handle loss polls=" + polls.ToString(CultureInfo.InvariantCulture));
            }
            try
            {
                process.Refresh();
                if (process.HasExited)
                {
                    result.ExitCode = process.ExitCode;
                    result.Detail += "；随后读取到退出码 " + process.ExitCode.ToString(CultureInfo.InvariantCulture);
                }
            }
            catch (Exception ex)
            {
                result.Detail += "；仍无法读取退出码：" + ex.Message;
            }
        }
        else
        {
            try
            {
                process.Refresh();
                result.ExitCode = process.ExitCode;
            }
            catch (Exception ex)
            {
                result.Lost = true;
                result.Detail = "游戏进程已结束但无法读取退出码：" + ex.Message;
            }
        }
        return result;
    }

    private static bool LaunchIsGameStillRunning(Process process, string game)
    {
        try
        {
            process.Refresh();
            return !process.HasExited;
        }
        catch
        {
            // 进程对象句柄失效时退回按游戏名保守探测。
        }
        try
        {
            return Doctor.Running(game);
        }
        catch
        {
            return false;
        }
    }

    private void LaunchWriteSessionState(
        string sessionId, string state, string startedUtc, string game, string exe,
        string profile, string snapshotId, int processId, bool multiplayer, string peerLock, string lockHash)
    {
        string path = LaunchSessionPath();
        Fs.Guard(path);
        if (Fs.Exists(path) && !File.Exists(path))
            throw new InvalidOperationException("启动会话记录路径不是普通文件：" + path);

        var obj = new JsonObject
        {
            ["version"] = LaunchStateVersion,
            ["sessionId"] = sessionId ?? "",
            ["state"] = state ?? "",
            ["startedUtc"] = startedUtc ?? "",
            ["game"] = game ?? "",
            ["exe"] = exe ?? "",
            ["profile"] = profile ?? "",
            ["snapshotId"] = snapshotId ?? "",
            ["processId"] = processId,
            ["multiplayer"] = multiplayer,
            ["peerLock"] = peerLock ?? "",
            ["lockHash"] = lockHash ?? ""
        };

        try
        {
            Fs.Write(path, obj);
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("写入启动会话记录失败：" + path + "：" + ex.Message, ex);
        }

        JsonObject back = LaunchReadSessionObject(path);
        if (!LaunchSessionMatches(back, sessionId, state, startedUtc, game, exe, profile, snapshotId, processId, multiplayer, peerLock, lockHash))
            throw new InvalidOperationException("启动会话记录写入后回读校验不一致：" + path);
    }

    private void LaunchWriteCrashState(
        string sessionId, string kind, int? exitCode, string startedUtc, string endedUtc,
        string game, string exe, string profile, string snapshotId, string message, string detail, string logPath)
    {
        string path = LaunchCrashPath();
        Fs.Guard(path);
        if (Fs.Exists(path) && !File.Exists(path))
            throw new InvalidOperationException("崩溃提示记录路径不是普通文件：" + path);

        var obj = new JsonObject
        {
            ["version"] = LaunchStateVersion,
            ["sessionId"] = sessionId ?? "",
            ["kind"] = kind ?? "",
            ["startedUtc"] = startedUtc ?? "",
            ["endedUtc"] = endedUtc ?? "",
            ["game"] = game ?? "",
            ["exe"] = exe ?? "",
            ["profile"] = profile ?? "",
            ["snapshotId"] = snapshotId ?? "",
            ["message"] = message ?? "",
            ["detail"] = detail ?? "",
            ["logPath"] = logPath ?? ""
        };
        if (exitCode.HasValue) obj["exitCode"] = exitCode.Value;

        try
        {
            Fs.Write(path, obj);
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("写入崩溃提示记录失败：" + path + "：" + ex.Message, ex);
        }

        JsonObject back = LaunchReadCrashObject(path);
        if (!LaunchCrashMatches(back, sessionId, kind, exitCode, startedUtc, endedUtc, game, exe, profile, snapshotId, message, detail, logPath))
            throw new InvalidOperationException("崩溃提示记录写入后回读校验不一致：" + path);
    }

    private static JsonObject LaunchReadStateObject(string path, string label)
    {
        Fs.Guard(path);
        if (!Fs.Exists(path) || !File.Exists(path))
            throw new InvalidOperationException(label + "不存在或不是普通文件：" + path);

        long length;
        try
        {
            length = new FileInfo(path).Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            throw new InvalidOperationException("无法读取" + label + "大小：" + path + "：" + ex.Message, ex);
        }
        if (length > LaunchMaxStateFileBytes)
            throw new InvalidOperationException(label + "过大（超过 1MB）：" + path);

        JsonObject? obj;
        try
        {
            obj = Fs.Read<JsonObject>(path);
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("读取" + label + "失败：" + path + "：" + ex.Message, ex);
        }
        if (obj is null)
            throw new InvalidOperationException(label + "为空：" + path);
        return obj;
    }

    private static JsonObject LaunchReadSessionObject(string path)
    {
        JsonObject obj = LaunchReadStateObject(path, "启动会话记录");
        LaunchValidateSessionSchema(obj, path);
        return obj;
    }

    private static JsonObject LaunchReadCrashObject(string path)
    {
        JsonObject obj = LaunchReadStateObject(path, "崩溃提示记录");
        LaunchValidateCrashSchema(obj, path);
        return obj;
    }

    private static void LaunchValidateSessionSchema(JsonObject obj, string path)
    {
        const string label = "启动会话记录";
        string[] required =
        {
            "version", "sessionId", "state", "startedUtc", "game", "exe",
            "profile", "snapshotId", "processId", "multiplayer", "peerLock", "lockHash"
        };
        LaunchRequireExactKeys(obj, required, Array.Empty<string>(), label);

        long version = LaunchRequireInteger(obj, "version", label);
        if (version != LaunchStateVersion)
            throw new InvalidOperationException(label + "版本无效：" + path + "（version=" + version.ToString(CultureInfo.InvariantCulture) + "）");
        LaunchRequireString(obj, "sessionId", false, label);
        string state = LaunchRequireString(obj, "state", false, label);
        if (!string.Equals(state, "starting", StringComparison.Ordinal) &&
            !string.Equals(state, "running", StringComparison.Ordinal))
            throw new InvalidOperationException(label + "状态无效：" + state);
        string started = LaunchRequireString(obj, "startedUtc", false, label);
        LaunchValidateUtcText(started, label + " startedUtc");
        string game = LaunchRequireString(obj, "game", false, label);
        if (!LaunchIsAbsolutePath(game))
            throw new InvalidOperationException(label + "游戏路径无效：" + game);
        string exe = LaunchRequireString(obj, "exe", false, label);
        if (!LaunchIsAbsolutePath(exe))
            throw new InvalidOperationException(label + "程序路径无效：" + exe);
        LaunchRequireString(obj, "profile", false, label);
        LaunchRequireString(obj, "snapshotId", false, label);
        long pid = LaunchRequireInteger(obj, "processId", label);
        if (pid < 0 || pid > int.MaxValue)
            throw new InvalidOperationException(label + "进程号超出范围：" + pid.ToString(CultureInfo.InvariantCulture));
        LaunchRequireBool(obj, "multiplayer", label);
        LaunchRequireString(obj, "peerLock", true, label);
        string lockHash = LaunchRequireString(obj, "lockHash", false, label);
        if (!LaunchIsSha256Hex(lockHash))
            throw new InvalidOperationException(label + " lockHash 无效：" + lockHash);
    }

    private static void LaunchValidateCrashSchema(JsonObject obj, string path)
    {
        const string label = "崩溃提示记录";
        string[] required =
        {
            "version", "sessionId", "kind", "startedUtc", "endedUtc", "game",
            "exe", "profile", "snapshotId", "message", "detail", "logPath"
        };
        string[] optional = { "exitCode" };
        LaunchRequireExactKeys(obj, required, optional, label);

        long version = LaunchRequireInteger(obj, "version", label);
        if (version != LaunchStateVersion)
            throw new InvalidOperationException(label + "版本无效：" + path + "（version=" + version.ToString(CultureInfo.InvariantCulture) + "）");
        LaunchRequireString(obj, "sessionId", false, label);
        string kind = LaunchRequireString(obj, "kind", false, label);
        if (!LaunchIsCrashKind(kind))
            throw new InvalidOperationException(label + "类型无效：" + kind);
        string started = LaunchRequireString(obj, "startedUtc", true, label);
        if (started.Length > 0) LaunchValidateUtcText(started, label + " startedUtc");
        string ended = LaunchRequireString(obj, "endedUtc", false, label);
        LaunchValidateUtcText(ended, label + " endedUtc");
        LaunchRequireString(obj, "game", true, label);
        LaunchRequireString(obj, "exe", true, label);
        LaunchRequireString(obj, "profile", true, label);
        LaunchRequireString(obj, "snapshotId", true, label);
        LaunchRequireString(obj, "message", false, label);
        LaunchRequireString(obj, "detail", true, label);
        LaunchRequireString(obj, "logPath", true, label);
        LaunchReadOptionalInt(obj, "exitCode", label);
    }

    private static bool LaunchSessionMatches(
        JsonObject back, string? sessionId, string? state, string? startedUtc, string? game, string? exe,
        string? profile, string? snapshotId, int processId, bool multiplayer, string? peerLock, string? lockHash)
    {
        try
        {
            const string label = "启动会话记录";
            return string.Equals(LaunchRequireString(back, "sessionId", false, label), sessionId ?? "", StringComparison.Ordinal) &&
                   string.Equals(LaunchRequireString(back, "state", false, label), state ?? "", StringComparison.Ordinal) &&
                   string.Equals(LaunchRequireString(back, "startedUtc", false, label), startedUtc ?? "", StringComparison.Ordinal) &&
                   string.Equals(LaunchRequireString(back, "game", false, label), game ?? "", StringComparison.Ordinal) &&
                   string.Equals(LaunchRequireString(back, "exe", false, label), exe ?? "", StringComparison.Ordinal) &&
                   string.Equals(LaunchRequireString(back, "profile", false, label), profile ?? "", StringComparison.Ordinal) &&
                   string.Equals(LaunchRequireString(back, "snapshotId", false, label), snapshotId ?? "", StringComparison.Ordinal) &&
                   LaunchRequireInteger(back, "processId", label) == processId &&
                   LaunchRequireBool(back, "multiplayer", label) == multiplayer &&
                   string.Equals(LaunchRequireString(back, "peerLock", true, label), peerLock ?? "", StringComparison.Ordinal) &&
                   string.Equals(LaunchRequireString(back, "lockHash", false, label), lockHash ?? "", StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    private static bool LaunchCrashMatches(
        JsonObject back, string? sessionId, string? kind, int? exitCode, string? startedUtc, string? endedUtc,
        string? game, string? exe, string? profile, string? snapshotId, string? message, string? detail, string? logPath)
    {
        try
        {
            const string label = "崩溃提示记录";
            int? backExit = LaunchReadOptionalInt(back, "exitCode", label);
            return string.Equals(LaunchRequireString(back, "sessionId", false, label), sessionId ?? "", StringComparison.Ordinal) &&
                   string.Equals(LaunchRequireString(back, "kind", false, label), kind ?? "", StringComparison.Ordinal) &&
                   backExit == exitCode &&
                   string.Equals(LaunchRequireString(back, "startedUtc", true, label), startedUtc ?? "", StringComparison.Ordinal) &&
                   string.Equals(LaunchRequireString(back, "endedUtc", false, label), endedUtc ?? "", StringComparison.Ordinal) &&
                   string.Equals(LaunchRequireString(back, "game", true, label), game ?? "", StringComparison.Ordinal) &&
                   string.Equals(LaunchRequireString(back, "exe", true, label), exe ?? "", StringComparison.Ordinal) &&
                   string.Equals(LaunchRequireString(back, "profile", true, label), profile ?? "", StringComparison.Ordinal) &&
                   string.Equals(LaunchRequireString(back, "snapshotId", true, label), snapshotId ?? "", StringComparison.Ordinal) &&
                   string.Equals(LaunchRequireString(back, "message", false, label), message ?? "", StringComparison.Ordinal) &&
                   string.Equals(LaunchRequireString(back, "detail", true, label), detail ?? "", StringComparison.Ordinal) &&
                   string.Equals(LaunchRequireString(back, "logPath", true, label), logPath ?? "", StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    private static string LaunchCombineCrashMessage(JsonObject crash)
    {
        string message = LaunchRequireString(crash, "message", false, "崩溃提示记录");
        string detail = LaunchRequireString(crash, "detail", true, "崩溃提示记录");
        if (detail.Length == 0) return message;
        return message + " " + detail;
    }

    private static bool LaunchIsCrashKind(string kind)
    {
        return string.Equals(kind, "nonzero-exit", StringComparison.Ordinal) ||
               string.Equals(kind, "process-lost", StringComparison.Ordinal) ||
               string.Equals(kind, "post-exit-sync", StringComparison.Ordinal) ||
               string.Equals(kind, "stale-session", StringComparison.Ordinal);
    }

    private static void LaunchRequireExactKeys(JsonObject obj, string[] required, string[] optional, string label)
    {
        var allowed = new HashSet<string>(StringComparer.Ordinal);
        foreach (string key in required) allowed.Add(key);
        foreach (string key in optional) allowed.Add(key);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, JsonNode?> pair in obj)
        {
            if (!allowed.Contains(pair.Key))
                throw new InvalidOperationException(label + "包含未知字段：" + pair.Key);
            if (!seen.Add(pair.Key))
                throw new InvalidOperationException(label + "包含重复字段：" + pair.Key);
        }
        foreach (string key in required)
        {
            if (!seen.Contains(key))
                throw new InvalidOperationException(label + "缺少字段：" + key);
        }
    }

    private static string LaunchRequireString(JsonObject obj, string key, bool allowEmpty, string label)
    {
        if (!obj.TryGetPropertyValue(key, out JsonNode? node) || node is null)
            throw new InvalidOperationException(label + "缺少字段或字段为空引用：" + key);
        if (!LaunchTryNodeString(node, out string value))
            throw new InvalidOperationException(label + "字段类型错误：" + key);
        if (!allowEmpty && value.Length == 0)
            throw new InvalidOperationException(label + "字段不能为空：" + key);
        return value;
    }

    private static long LaunchRequireInteger(JsonObject obj, string key, string label)
    {
        if (!obj.TryGetPropertyValue(key, out JsonNode? node) || node is null)
            throw new InvalidOperationException(label + "缺少字段或字段为空引用：" + key);
        if (!LaunchTryNodeLong(node, out long value))
            throw new InvalidOperationException(label + "字段类型错误：" + key);
        return value;
    }

    private static bool LaunchRequireBool(JsonObject obj, string key, string label)
    {
        if (!obj.TryGetPropertyValue(key, out JsonNode? node) || node is null)
            throw new InvalidOperationException(label + "缺少字段或字段为空引用：" + key);
        if (!LaunchTryNodeBool(node, out bool value))
            throw new InvalidOperationException(label + "字段类型错误：" + key);
        return value;
    }

    private static int? LaunchReadOptionalInt(JsonObject obj, string key, string label)
    {
        if (!obj.TryGetPropertyValue(key, out JsonNode? node) || node is null)
            return null;
        if (!LaunchTryNodeLong(node, out long value))
            throw new InvalidOperationException(label + "字段类型错误：" + key);
        if (value < int.MinValue || value > int.MaxValue)
            throw new InvalidOperationException(label + "字段超出范围：" + key);
        return (int)value;
    }

    private static bool LaunchTryNodeString(JsonNode? node, out string value)
    {
        value = "";
        if (node is not JsonValue jsonValue) return false;
        if (jsonValue.TryGetValue<string>(out string? s) && s is not null)
        {
            value = s;
            return true;
        }
        if (jsonValue.TryGetValue<JsonElement>(out JsonElement element) && element.ValueKind == JsonValueKind.String)
        {
            value = element.GetString() ?? "";
            return true;
        }
        return false;
    }

    private static bool LaunchTryNodeLong(JsonNode? node, out long value)
    {
        value = 0;
        if (node is not JsonValue jsonValue) return false;
        if (jsonValue.TryGetValue<long>(out long l))
        {
            value = l;
            return true;
        }
        if (jsonValue.TryGetValue<int>(out int i))
        {
            value = i;
            return true;
        }
        if (jsonValue.TryGetValue<JsonElement>(out JsonElement element) &&
            element.ValueKind == JsonValueKind.Number && element.TryGetInt64(out long el))
        {
            value = el;
            return true;
        }
        return false;
    }

    private static bool LaunchTryNodeBool(JsonNode? node, out bool value)
    {
        value = false;
        if (node is not JsonValue jsonValue) return false;
        if (jsonValue.TryGetValue<bool>(out bool b))
        {
            value = b;
            return true;
        }
        if (jsonValue.TryGetValue<JsonElement>(out JsonElement element))
        {
            if (element.ValueKind == JsonValueKind.True) { value = true; return true; }
            if (element.ValueKind == JsonValueKind.False) { value = false; return true; }
        }
        return false;
    }

    private static void LaunchDeleteOwnStateFile(string path)
    {
        Fs.Guard(path);
        if (!Fs.Exists(path)) return;
        if (Directory.Exists(path) || !File.Exists(path))
            throw new InvalidOperationException("拒绝删除非普通文件的状态路径：" + path);
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            throw new InvalidOperationException("删除状态文件失败：" + path + "：" + ex.Message, ex);
        }
    }

    private static string LaunchUtcNow()
    {
        return DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
    }

    private static void LaunchValidateUtcText(string value, string label)
    {
        if (string.IsNullOrWhiteSpace(value) ||
            !DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _))
            throw new InvalidOperationException(label + "时间字段无效：" + value);
    }

    private static bool LaunchIsAbsolutePath(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        try
        {
            return Path.IsPathFullyQualified(value);
        }
        catch
        {
            return false;
        }
    }

    private static string LaunchSha256Hex(string text)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(text ?? ""));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static bool LaunchIsSha256Hex(string? value)
    {
        if (value is null || value.Length != 64) return false;
        foreach (char c in value)
        {
            bool hex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f');
            if (!hex) return false;
        }
        return true;
    }
}
