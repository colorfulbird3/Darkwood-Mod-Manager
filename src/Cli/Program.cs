#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dmm;

namespace Dmm.Cli;

// DMM 只读控制台诊断工具。
// 仅调用 Core 的只读接口（Guard/Read/List/Load/Validate/Inspect/基线检查），
// 不执行安装、切换、启动游戏、修复、快照写入、恢复，也不写游戏目录与存档目录。
internal static class Program
{
    private const int ExitOk = 0;
    private const int ExitError = 1;
    private const int ExitUsage = 2;
    private const int DefaultLogTail = 100;
    private const long MaxSmallTextBytes = 1024 * 1024;

    private static readonly JsonSerializerOptions JsonOutOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static int Main(string[] args)
    {
        try { Console.OutputEncoding = new UTF8Encoding(false); } catch { }

        string? activeCommand = null;
        try
        {
            CliArgs parsed = ParseArgs(args ?? Array.Empty<string>());
            activeCommand = parsed.Command;

            if (parsed.Help)
            {
                if (parsed.Command != null && !IsKnownCommand(parsed.Command))
                    throw new UsageException("未知命令：" + parsed.Command + "。");
                string? topic = parsed.Command != null && string.Equals(parsed.Command, "help", StringComparison.OrdinalIgnoreCase)
                    ? parsed.HelpTopic
                    : parsed.Command;
                PrintHelp(topic);
                return ExitOk;
            }

            if (parsed.VersionFlag)
                return RunVersion(parsed);

            if (parsed.Command == null)
                throw new UsageException("缺少命令。");

            string command = parsed.Command.ToLowerInvariant();
            switch (command)
            {
                case "help":
                    RejectUnsupported(parsed, "help", false, false, false);
                    if (parsed.HelpTopic != null && !IsKnownCommand(parsed.HelpTopic))
                        throw new UsageException("未知帮助主题：" + parsed.HelpTopic + "。");
                    PrintHelp(parsed.HelpTopic);
                    return ExitOk;
                case "version":
                    RejectUnsupported(parsed, "version", false, false, false);
                    return RunVersion(parsed);
                case "doctor":
                    RejectUnsupported(parsed, "doctor", true, false, false);
                    return RunDoctor(parsed);
                case "logs":
                    RejectUnsupported(parsed, "logs", false, false, true);
                    return RunLogs(parsed);
                case "list":
                    RejectUnsupported(parsed, "list", false, false, false);
                    return RunList(parsed);
                case "snapshots":
                    RejectUnsupported(parsed, "snapshots", false, false, false);
                    return RunSnapshots(parsed);
                case "lock-check":
                    RejectUnsupported(parsed, "lock-check", false, true, false);
                    if (!parsed.HasPeer)
                        throw new UsageException("命令 lock-check 缺少必需选项 --peer <绝对路径>。");
                    return RunLockCheck(parsed);
                default:
                    throw new UsageException("未知命令：" + parsed.Command + "。");
            }
        }
        catch (UsageException ex)
        {
            Err("错误：" + ex.Message);
            Err("使用 dmm help 查看用法。");
            return ExitUsage;
        }
        catch (Exception ex)
        {
            string suffix = ex is InvalidOperationException ? "" : "（" + ex.GetType().Name + "）";
            string prefix = string.IsNullOrEmpty(activeCommand) ? "" : "dmm " + activeCommand + " 执行失败：";
            Err("错误：" + prefix + DescribeException(ex) + suffix);
            return ExitError;
        }
    }

    // ------------------------------------------------------------------
    // 参数解析
    // ------------------------------------------------------------------

    private sealed class CliArgs
    {
        public string? Command;
        public string? HelpTopic;
        public string? Home;
        public string? Game;
        public string? Peer;
        public int? Tail;
        public bool Json;
        public bool Help;
        public bool VersionFlag;
        public bool HasHome;
        public bool HasGame;
        public bool HasPeer;
        public bool HasTail;
    }

    private sealed class UsageException : Exception
    {
        public UsageException(string message) : base(message) { }
    }

    private static CliArgs ParseArgs(string[] args)
    {
        var result = new CliArgs();
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i] ?? "";
            if (arg.Length == 0)
                throw new UsageException("参数不能为空字符串。");

            if (arg.Equals("--help", StringComparison.OrdinalIgnoreCase) || arg.Equals("-h", StringComparison.OrdinalIgnoreCase))
            {
                result.Help = true;
                continue;
            }
            if (arg.Equals("--version", StringComparison.OrdinalIgnoreCase) || arg.Equals("-v", StringComparison.OrdinalIgnoreCase))
            {
                result.VersionFlag = true;
                continue;
            }
            if (arg.Equals("--json", StringComparison.OrdinalIgnoreCase))
            {
                result.Json = true;
                continue;
            }
            if (arg.StartsWith("--home=", StringComparison.OrdinalIgnoreCase))
            {
                SetOption(ref result.Home, ref result.HasHome, arg.Substring("--home=".Length), "--home");
                continue;
            }
            if (arg.Equals("--home", StringComparison.OrdinalIgnoreCase))
            {
                SetOption(ref result.Home, ref result.HasHome, TakeValue(args, ref i, "--home"), "--home");
                continue;
            }
            if (arg.StartsWith("--game=", StringComparison.OrdinalIgnoreCase))
            {
                SetOption(ref result.Game, ref result.HasGame, arg.Substring("--game=".Length), "--game");
                continue;
            }
            if (arg.Equals("--game", StringComparison.OrdinalIgnoreCase))
            {
                SetOption(ref result.Game, ref result.HasGame, TakeValue(args, ref i, "--game"), "--game");
                continue;
            }
            if (arg.StartsWith("--peer=", StringComparison.OrdinalIgnoreCase))
            {
                SetOption(ref result.Peer, ref result.HasPeer, arg.Substring("--peer=".Length), "--peer");
                continue;
            }
            if (arg.Equals("--peer", StringComparison.OrdinalIgnoreCase))
            {
                SetOption(ref result.Peer, ref result.HasPeer, TakeValue(args, ref i, "--peer"), "--peer");
                continue;
            }
            if (arg.StartsWith("--tail=", StringComparison.OrdinalIgnoreCase))
            {
                SetTail(result, arg.Substring("--tail=".Length));
                continue;
            }
            if (arg.Equals("--tail", StringComparison.OrdinalIgnoreCase))
            {
                SetTail(result, TakeValue(args, ref i, "--tail"));
                continue;
            }
            if (arg.StartsWith("-", StringComparison.Ordinal))
                throw new UsageException("未知选项：" + arg + "。");

            if (result.Command == null)
            {
                result.Command = arg;
            }
            else if (string.Equals(result.Command, "help", StringComparison.OrdinalIgnoreCase) && result.HelpTopic == null)
            {
                result.HelpTopic = arg;
            }
            else
            {
                throw new UsageException("多余的位置参数：" + arg + "。");
            }
        }
        return result;
    }

    private static void SetOption(ref string? field, ref bool has, string value, string name)
    {
        if (has) throw new UsageException("选项 " + name + " 重复指定。");
        if (string.IsNullOrWhiteSpace(value)) throw new UsageException("选项 " + name + " 缺少参数值。");
        has = true;
        field = value;
    }

    private static string TakeValue(string[] args, ref int index, string name)
    {
        if (index + 1 >= args.Length)
            throw new UsageException("选项 " + name + " 缺少参数值。");
        string next = args[index + 1] ?? "";
        if (next.Length == 0 || next.StartsWith("-", StringComparison.Ordinal))
            throw new UsageException("选项 " + name + " 缺少参数值。");
        index++;
        return next;
    }

    private static void SetTail(CliArgs result, string raw)
    {
        if (result.HasTail) throw new UsageException("选项 --tail 重复指定。");
        if (string.IsNullOrWhiteSpace(raw)) throw new UsageException("选项 --tail 缺少参数值。");
        if (!int.TryParse(raw.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int value) || value < 1 || value > 10000)
            throw new UsageException("选项 --tail 必须是 1 到 10000 之间的整数：" + raw);
        result.Tail = value;
        result.HasTail = true;
    }

    private static void RejectUnsupported(CliArgs a, string command, bool allowGame, bool allowPeer, bool allowTail)
    {
        if (!allowGame && a.HasGame)
            throw new UsageException("命令 " + command + " 不支持选项 --game。");
        if (!allowPeer && a.HasPeer)
            throw new UsageException("命令 " + command + " 不支持选项 --peer。");
        if (!allowTail && a.HasTail)
            throw new UsageException("命令 " + command + " 不支持选项 --tail。");
    }

    private static bool IsKnownCommand(string command)
    {
        return string.Equals(command, "doctor", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(command, "help", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(command, "version", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(command, "logs", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(command, "list", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(command, "snapshots", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(command, "lock-check", StringComparison.OrdinalIgnoreCase);
    }

    // ------------------------------------------------------------------
    // 路径与设置读取（只读）
    // ------------------------------------------------------------------

    private static string ResolveHome(string? rawHome)
    {
        if (rawHome == null)
        {
            try
            {
                string defaultHome = Manager.DefaultHome();
                Fs.Guard(defaultHome);
                return TrimPath(Path.GetFullPath(defaultHome));
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(
                    "无法确定默认管理器目录：" + DescribeException(ex) + "。请使用 --home <绝对路径> 指定管理器目录。", ex);
            }
        }
        return NormalizeOptionPath(rawHome, "--home");
    }

    private static string NormalizeOptionPath(string? raw, string optionName)
    {
        if (string.IsNullOrWhiteSpace(raw))
            throw new UsageException("选项 " + optionName + " 缺少路径值。");
        if (raw!.IndexOf('\0') >= 0)
            throw new UsageException("选项 " + optionName + " 包含非法空字符。");
        if (!Path.IsPathFullyQualified(raw))
            throw new UsageException("选项 " + optionName + " 必须是绝对路径：" + raw);

        string full;
        try
        {
            full = TrimPath(Path.GetFullPath(raw));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new UsageException("选项 " + optionName + " 路径无效：" + raw + "（" + ex.Message + "）");
        }

        if (optionName == "--home" && IsDriveRoot(full))
            throw new UsageException("选项 --home 不能是卷根目录：" + full);

        try
        {
            Fs.Guard(full);
        }
        catch (InvalidOperationException ex)
        {
            throw new UsageException("选项 " + optionName + " 路径无效：" + full + "（" + ex.Message + "）");
        }

        if (optionName == "--home" && Fs.Exists(full) && !Directory.Exists(full))
            throw new UsageException("选项 --home 指定的路径不是目录：" + full);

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

    private static bool IsDriveRoot(string fullPath)
    {
        string root = Path.GetPathRoot(fullPath) ?? "";
        if (root.Length == 0) return false;
        string rootTrimmed = root.Length > 3
            ? root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            : root;
        return string.Equals(fullPath, rootTrimmed, StringComparison.OrdinalIgnoreCase);
    }

    private static Settings LoadSettingsReadOnly(Layout l, out bool exists)
    {
        string path = l.Config;
        Fs.Guard(path);
        bool any = Fs.Exists(path);
        if (!any)
        {
            exists = false;
            return new Settings();
        }
        if (!File.Exists(path))
            throw new InvalidOperationException("设置路径不是普通文件（可能是目录或异常链接）：" + path);

        Settings loaded;
        try
        {
            loaded = Fs.Read<Settings>(path);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("读取设置失败（" + path + "）：" + DescribeException(ex), ex);
        }
        if (loaded is null)
            throw new InvalidOperationException("设置文件内容为空：" + path);
        NormalizeSettings(loaded);
        exists = true;
        return loaded;
    }

    private static void NormalizeSettings(Settings s)
    {
        s.Game = s.Game ?? "";
        s.Saves = s.Saves ?? "";
        s.Active = s.Active ?? "";
        s.Previous = s.Previous ?? "";
        s.PeerLock = s.PeerLock ?? "";
        s.Mode = s.Mode ?? "";
        s.Session = s.Session ?? "";
        s.LastError = s.LastError ?? "";
    }

    private static bool IsEffectivelyConfigured(bool settingsExists, Settings s)
    {
        if (!settingsExists) return false;
        return !string.IsNullOrWhiteSpace(s.Game) ||
               !string.IsNullOrWhiteSpace(s.Saves) ||
               !string.IsNullOrWhiteSpace(s.Active) ||
               !string.IsNullOrWhiteSpace(s.Previous) ||
               !string.IsNullOrWhiteSpace(s.PeerLock) ||
               s.Managed ||
               s.Multiplayer;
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

    private static string ReadSmallTextFile(string path, string label, long maxBytes)
    {
        Fs.Guard(path);
        if (Directory.Exists(path))
            throw new InvalidOperationException(label + "路径是目录：" + path);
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
        if (length > maxBytes)
            throw new InvalidOperationException(label + "过大（超过 " + (maxBytes / (1024 * 1024)).ToString(CultureInfo.InvariantCulture) + "MB）：" + path);

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096, FileOptions.SequentialScan);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            return reader.ReadToEnd();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            throw new InvalidOperationException("读取" + label + "失败：" + path + "：" + ex.Message, ex);
        }
    }

    // ------------------------------------------------------------------
    // doctor（只读）
    // ------------------------------------------------------------------

    private sealed class DoctorReport
    {
        public string Home = "";
        public string Config = "";
        public bool ConfigExists;
        public bool Configured;
        public bool Managed;
        public string Active = "";
        public string Game = "";
        public string GameSource = "none";
        public string Saves = "";
        public string DetectedGame = "";
        public string DetectedGameNote = "";
        public string DetectedSaves = "";
        public string DetectedSavesNote = "";
        public List<Finding> Findings = new();
        public List<string> Hints = new();
    }

    private static int RunDoctor(CliArgs a)
    {
        string home = ResolveHome(a.Home);
        string? gameOpt = a.HasGame ? NormalizeOptionPath(a.Game, "--game") : null;
        Layout l = new Layout(home);

        var report = new DoctorReport
        {
            Home = l.Root,
            Config = l.Config
        };

        bool settingsExists = false;
        Settings? settings = null;
        string settingsError = "";
        try
        {
            settings = LoadSettingsReadOnly(l, out settingsExists);
        }
        catch (Exception ex)
        {
            settingsError = DescribeException(ex);
            settingsExists = SafeExists(l.Config);
        }
        report.ConfigExists = settingsExists;

        if (settingsError.Length > 0)
        {
            report.Configured = true;
            report.Managed = false;
            report.Active = "";
            report.Game = gameOpt ?? "";
            report.GameSource = gameOpt != null ? "option" : "none";
            report.Saves = "";
            report.Findings.Add(new Finding("error", "settings.invalid", "无法读取设置文件（" + l.Config + "）：" + settingsError));
            return EmitDoctorReport(report, a.Json);
        }

        Settings s = settings!;
        bool configured = IsEffectivelyConfigured(settingsExists, s);
        report.Configured = configured;

        if (!configured)
        {
            report.DetectedSaves = TryDetectSaves(out string savesNote);
            report.DetectedSavesNote = savesNote;
            if (gameOpt == null)
            {
                report.DetectedGame = TryDetectGame(out string gameNote);
                report.DetectedGameNote = gameNote;
                report.Game = "";
                report.GameSource = "none";
                report.Active = "";
                report.Saves = "";
            }
            else
            {
                report.Game = gameOpt;
                report.GameSource = "option";
                report.Managed = false;
                report.Active = s.Active ?? "";
                report.Saves = s.Saves ?? "";
                var findings = new List<Finding>();
                AddGameBaselineFindings(findings, gameOpt);
                AddRunningFinding(findings, gameOpt);
                report.Findings = DedupeFindings(findings);
            }

            report.Hints.Add("在 DMM 桌面程序中完成首次配置与接管（设置将保存到 " + l.Config + "）。");
            if (gameOpt == null)
                report.Hints.Add("运行 dmm doctor --game <Darkwood 游戏目录绝对路径> 可只读检查指定游戏目录的基线。");
            else
                report.Hints.Add("本次仅按 --game 覆盖诊断游戏目录，不写入设置文件。");
            report.Hints.Add("游戏目录应是包含 Darkwood.exe 的本地绝对路径；存档目录应是 Darkwood 专属存档目录。");
            report.Hints.Add("本命令只读，不会创建或修改游戏目录、存档目录与配置文件。");
            return EmitDoctorReport(report, a.Json);
        }

        Settings eff = CloneSettings(s);
        report.Managed = eff.Managed;
        report.Active = eff.Active ?? "";
        report.Saves = eff.Saves ?? "";
        if (gameOpt != null)
        {
            eff.Game = gameOpt;
            report.Game = gameOpt;
            report.GameSource = "option";
        }
        else
        {
            report.Game = eff.Game ?? "";
            report.GameSource = string.IsNullOrWhiteSpace(eff.Game) ? "none" : "settings";
        }

        var results = new List<Finding>();

        Profile? profile = null;
        if (eff.Managed && !string.IsNullOrWhiteSpace(eff.Active))
        {
            try
            {
                profile = Profiles.Load(l, eff.Active);
            }
            catch (Exception ex)
            {
                profile = null;
                results.Add(new Finding("error", "profile.load", "读取活动配置失败（" + eff.Active + "）：" + DescribeException(ex)));
            }
        }

        bool savesValid = ValidateSavesReadOnly(eff.Saves ?? "", results, out string savesFull);

        bool gameValid = TryGetGameFull(eff.Game, out string gameFull);
        if (gameValid && savesValid)
        {
            try
            {
                Fs.Separate(l.Root, gameFull, savesFull);
            }
            catch (Exception ex)
            {
                results.Add(new Finding("error", "paths.overlap", "管理器目录、游戏目录与存档目录不能相同或互相嵌套：" + DescribeException(ex)));
            }
        }

        if (!string.IsNullOrWhiteSpace(eff.Game) && Path.IsPathFullyQualified(eff.Game))
        {
            try
            {
                string g = TrimPath(Path.GetFullPath(eff.Game));
                Fs.Guard(g);
                List<Finding> baseline = Doctor.Baseline(g);
                if (baseline != null)
                {
                    foreach (Finding item in baseline)
                    {
                        if (item != null) results.Add(item);
                    }
                }
            }
            catch (Exception ex)
            {
                results.Add(new Finding("error", "baseline.check", "游戏基线检查失败：" + DescribeException(ex)));
            }
        }

        try
        {
            List<Finding> inspect = Doctor.Inspect(l, eff, profile);
            if (inspect != null)
            {
                foreach (Finding item in inspect)
                {
                    if (item != null) results.Add(item);
                }
            }
        }
        catch (Exception ex)
        {
            results.Add(new Finding("error", "inspect.failed", "只读诊断失败：" + DescribeException(ex)));
        }

        if (profile != null && eff.Managed)
            CheckProfileLock(l, profile, results);

        CheckPendingTransactions(l, results);

        report.Findings = DedupeFindings(results);
        return EmitDoctorReport(report, a.Json);
    }

    private static void AddGameBaselineFindings(List<Finding> findings, string game)
    {
        try
        {
            List<Finding> baseline = Doctor.Baseline(game);
            if (baseline != null)
            {
                foreach (Finding item in baseline)
                {
                    if (item != null) findings.Add(item);
                }
            }
        }
        catch (Exception ex)
        {
            findings.Add(new Finding("error", "baseline.check", "游戏基线检查失败：" + DescribeException(ex)));
        }
    }

    private static void AddRunningFinding(List<Finding> findings, string game)
    {
        try
        {
            if (Doctor.Running(game))
                findings.Add(new Finding("error", "game.running", "Darkwood 进程正在运行（保守锁），请先关闭游戏。"));
            else
                findings.Add(new Finding("ok", "game.running", "Darkwood 进程未运行。"));
        }
        catch (Exception ex)
        {
            findings.Add(new Finding("error", "game.running", "无法检测游戏进程状态：" + DescribeException(ex)));
        }
    }

    private static bool ValidateSavesReadOnly(string? raw, List<Finding> findings, out string full)
    {
        full = "";
        if (string.IsNullOrWhiteSpace(raw))
        {
            findings.Add(new Finding("error", "saves.path", "未设置存档目录。"));
            return false;
        }
        if (!Path.IsPathFullyQualified(raw))
        {
            findings.Add(new Finding("error", "saves.path", "存档目录必须是绝对路径：" + raw));
            return false;
        }
        try
        {
            string norm = TrimPath(Path.GetFullPath(raw!));
            Fs.Guard(norm);
            if (IsDriveRoot(norm))
            {
                findings.Add(new Finding("error", "saves.invalid", "存档目录不能是卷根目录：" + norm));
                return false;
            }
            full = norm;
            if (Fs.Exists(norm) && !Directory.Exists(norm))
            {
                findings.Add(new Finding("error", "saves.invalid", "存档路径不是目录：" + norm));
                return false;
            }
            if (!Directory.Exists(norm))
                findings.Add(new Finding("warning", "saves.missing", "存档目录尚不存在（首次快照将为零文件快照，不会覆盖现有存档）：" + norm));
            else
                findings.Add(new Finding("ok", "saves.path", "存档目录存在：" + norm));
            return true;
        }
        catch (Exception ex)
        {
            findings.Add(new Finding("error", "saves.invalid", "存档目录无效：" + raw + "（" + DescribeException(ex) + "）"));
            return false;
        }
    }

    private static bool TryGetGameFull(string? raw, out string full)
    {
        full = "";
        if (string.IsNullOrWhiteSpace(raw) || !Path.IsPathFullyQualified(raw))
            return false;
        try
        {
            string g = TrimPath(Path.GetFullPath(raw!));
            Fs.Guard(g);
            full = g;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void CheckProfileLock(Layout l, Profile profile, List<Finding> findings)
    {
        string name = string.IsNullOrWhiteSpace(profile.Name) ? "?" : profile.Name;
        try
        {
            string dir = l.ProfileDir(profile.Name);
            Fs.Guard(dir);
            if (!Directory.Exists(dir))
            {
                findings.Add(new Finding("error", "profile.lock", "活动配置目录不存在，无法检查 lock.json：" + dir));
                return;
            }
            string lockPath = Path.Combine(dir, "lock.json");
            Fs.Guard(lockPath);
            if (Directory.Exists(lockPath) || (Fs.Exists(lockPath) && !File.Exists(lockPath)))
            {
                findings.Add(new Finding("error", "profile.lock", "活动配置 lock.json 不是普通文件：" + lockPath));
                return;
            }
            if (!Fs.Exists(lockPath) || !File.Exists(lockPath))
            {
                findings.Add(new Finding("error", "profile.lock", "活动配置缺少落盘 lock.json：" + lockPath));
                return;
            }
            string disk = ReadSmallTextFile(lockPath, "活动配置 lock.json", MaxSmallTextBytes);
            string ours = Checks.Lock(profile);
            if (Checks.SameLock(ours, disk))
                findings.Add(new Finding("ok", "profile.lock", "活动配置落盘 lock.json 与当前配置一致（SameLock=true）。"));
            else
                findings.Add(new Finding("error", "profile.lock", "活动配置落盘 lock.json 与当前配置不一致（SameLock=false）：" + lockPath + "。请重新激活或修复活动配置。"));
        }
        catch (Exception ex)
        {
            findings.Add(new Finding("error", "profile.lock", "检查活动配置 lock.json 失败（" + name + "）：" + DescribeException(ex)));
        }
    }

    private static void CheckPendingTransactions(Layout l, List<Finding> findings)
    {
        try
        {
            string logPath = Path.Combine(l.Backups, "activation.txn.json");
            Fs.Guard(l.Backups);
            Fs.Guard(logPath);
            if (Directory.Exists(logPath))
                findings.Add(new Finding("error", "activation.pending.check", "激活事务日志路径是目录：" + logPath));
            else if (Fs.Exists(logPath))
                findings.Add(new Finding("error", "activation.pending", "检测到未完成的激活事务日志：" + logPath + "。请先在桌面程序中完成恢复流程再操作。"));
        }
        catch (Exception ex)
        {
            findings.Add(new Finding("warning", "activation.pending.check", "无法检查未完成的激活事务日志：" + DescribeException(ex)));
        }

        try
        {
            string savesDir = l.SavesDir;
            Fs.Guard(savesDir);
            if (Fs.Exists(savesDir) && !Directory.Exists(savesDir))
            {
                findings.Add(new Finding("error", "vault.pending.check", "快照存储路径被文件或异常链接占用：" + savesDir));
            }
            else if (Directory.Exists(savesDir))
            {
                string txnPath = Path.Combine(savesDir, "restore.txn.json");
                Fs.Guard(txnPath);
                if (Fs.Exists(txnPath) && Directory.Exists(txnPath))
                {
                    findings.Add(new Finding("error", "vault.pending.check", "存档恢复事务日志路径异常：" + txnPath));
                }
                else if (Fs.Exists(txnPath))
                {
                    if (!File.Exists(txnPath))
                    {
                        findings.Add(new Finding("error", "vault.pending", "检测到未完成的存档恢复事务：" + txnPath + "。请先在桌面程序中完成恢复流程再操作。"));
                    }
                    else
                    {
                        string text = ReadSmallTextFile(txnPath, "存档恢复事务日志", MaxSmallTextBytes);
                        bool pending = true;
                        using (JsonDocument doc = JsonDocument.Parse(text))
                        {
                            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                                doc.RootElement.TryGetProperty("phase", out JsonElement phase) &&
                                phase.ValueKind == JsonValueKind.String)
                            {
                                string value = phase.GetString() ?? "";
                                pending = !(string.Equals(value, "completed", StringComparison.Ordinal) ||
                                            string.Equals(value, "aborted", StringComparison.Ordinal));
                            }
                        }
                        if (pending)
                            findings.Add(new Finding("error", "vault.pending", "检测到未完成的存档恢复事务：" + txnPath + "。请先在桌面程序中完成恢复流程再操作。"));
                    }
                }
            }
        }
        catch (Exception ex)
        {
            findings.Add(new Finding("warning", "vault.pending.check", "无法检查未完成的存档恢复事务：" + DescribeException(ex)));
        }
    }

    private static List<Finding> DedupeFindings(List<Finding> items)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<Finding>();
        foreach (Finding item in items)
        {
            if (item is null) continue;
            string level = item.Level ?? "";
            string code = item.Code ?? "";
            string message = item.Message ?? "";
            if (!seen.Add(level + "\u0000" + code + "\u0000" + message)) continue;
            result.Add(new Finding(level, code, message));
        }
        return result;
    }

    private static string TryDetectGame(out string note)
    {
        note = "";
        try
        {
            return Doctor.DetectGame() ?? "";
        }
        catch (Exception ex)
        {
            note = DescribeException(ex);
            return "";
        }
    }

    private static string TryDetectSaves(out string note)
    {
        note = "";
        try
        {
            return Doctor.DetectSaves() ?? "";
        }
        catch (Exception ex)
        {
            note = DescribeException(ex);
            return "";
        }
    }

    private static bool SafeExists(string path)
    {
        try { return Fs.Exists(path); }
        catch { return false; }
    }

    private static int EmitDoctorReport(DoctorReport report, bool json)
    {
        int errors = 0, warnings = 0, oks = 0;
        foreach (Finding f in report.Findings)
        {
            if (string.Equals(f.Level, "error", StringComparison.OrdinalIgnoreCase)) errors++;
            else if (string.Equals(f.Level, "warning", StringComparison.OrdinalIgnoreCase)) warnings++;
            else if (string.Equals(f.Level, "ok", StringComparison.OrdinalIgnoreCase)) oks++;
        }
        int exitCode = errors > 0 ? ExitError : ExitOk;

        if (json)
        {
            var root = new JsonObject
            {
                ["command"] = "doctor",
                ["version"] = GetVersion(),
                ["home"] = report.Home,
                ["config"] = report.Config,
                ["configExists"] = report.ConfigExists,
                ["configured"] = report.Configured,
                ["managed"] = report.Managed,
                ["active"] = report.Active ?? "",
                ["game"] = report.Game ?? "",
                ["gameSource"] = report.GameSource,
                ["saves"] = report.Saves ?? "",
                ["findings"] = FindingsToJson(report.Findings),
                ["summary"] = new JsonObject
                {
                    ["error"] = errors,
                    ["warning"] = warnings,
                    ["ok"] = oks
                },
                ["exitCode"] = exitCode,
                ["ok"] = exitCode == ExitOk
            };
            if (!report.Configured)
            {
                root["detectedGame"] = report.DetectedGame ?? "";
                if (!string.IsNullOrEmpty(report.DetectedGameNote))
                    root["detectedGameNote"] = report.DetectedGameNote;
                root["detectedSaves"] = report.DetectedSaves ?? "";
                if (!string.IsNullOrEmpty(report.DetectedSavesNote))
                    root["detectedSavesNote"] = report.DetectedSavesNote;
                var hints = new JsonArray();
                foreach (string hint in report.Hints) hints.Add(hint);
                root["hints"] = hints;
            }
            WriteJson(root);
            return exitCode;
        }

        Out("DMM doctor（只读诊断）");
        Out("管理器目录：" + report.Home);
        Out("配置文件：" + report.Config + "（" + (report.ConfigExists ? "存在" : "不存在") + "）");

        if (!report.Configured)
        {
            Out("状态：尚未配置");
            if (report.GameSource == "option")
            {
                Out("游戏目录（--game 覆盖）：" + report.Game);
            }
            else
            {
                string detected = string.IsNullOrEmpty(report.DetectedGame)
                    ? ("未检测到" + (report.DetectedGameNote.Length > 0 ? "（" + report.DetectedGameNote + "）" : ""))
                    : report.DetectedGame;
                Out("建议游戏目录（自动检测）：" + detected);
            }
            string savesDetected = string.IsNullOrEmpty(report.DetectedSaves)
                ? ("无法推测" + (report.DetectedSavesNote.Length > 0 ? "（" + report.DetectedSavesNote + "）" : ""))
                : report.DetectedSaves;
            Out("建议存档目录（自动检测）：" + savesDetected);
            OutHints(report.Hints);
            if (report.Findings.Count > 0)
            {
                OutFindings(report.Findings);
                Out("统计：error " + errors.ToString(CultureInfo.InvariantCulture) +
                    "，warning " + warnings.ToString(CultureInfo.InvariantCulture) +
                    "，ok " + oks.ToString(CultureInfo.InvariantCulture));
                Out(exitCode == ExitOk
                    ? "结论：未配置管理器，但指定游戏目录未发现 error（exit 0）。"
                    : "结论：尚未配置管理器，且指定游戏目录发现 " + errors.ToString(CultureInfo.InvariantCulture) + " 个 error（exit 1）。");
            }
            else
            {
                Out("统计：error 0，warning 0，ok 0");
                Out("结论：尚未配置管理器（正常，exit 0）。");
            }
            return exitCode;
        }

        Out("已配置：是");
        Out("已接管：" + (report.Managed ? "是" : "否"));
        Out("活动配置：" + (string.IsNullOrWhiteSpace(report.Active) ? "未设置" : report.Active));
        string gameSourceLabel = report.GameSource == "option"
            ? "--game 覆盖"
            : (report.GameSource == "settings" ? "settings.json" : "未设置");
        Out("游戏目录：" + (string.IsNullOrWhiteSpace(report.Game) ? "未设置" : report.Game) + "（来源：" + gameSourceLabel + "）");
        Out("存档目录：" + (string.IsNullOrWhiteSpace(report.Saves) ? "未设置" : report.Saves));
        OutFindings(report.Findings);
        Out("统计：error " + errors.ToString(CultureInfo.InvariantCulture) +
            "，warning " + warnings.ToString(CultureInfo.InvariantCulture) +
            "，ok " + oks.ToString(CultureInfo.InvariantCulture));
        Out(exitCode == ExitOk
            ? "结论：未发现 error（exit 0）。"
            : "结论：发现 " + errors.ToString(CultureInfo.InvariantCulture) + " 个 error，请按以上提示处理（exit 1）。");
        return exitCode;
    }

    private static JsonArray FindingsToJson(List<Finding> findings)
    {
        var arr = new JsonArray();
        foreach (Finding f in findings)
        {
            if (f is null) continue;
            arr.Add(new JsonObject
            {
                ["level"] = f.Level ?? "",
                ["code"] = f.Code ?? "",
                ["message"] = f.Message ?? ""
            });
        }
        return arr;
    }

    private static void OutFindings(List<Finding> findings)
    {
        Out("检查结果（" + findings.Count.ToString(CultureInfo.InvariantCulture) + "）：");
        if (findings.Count == 0)
        {
            Out("  （无）");
            return;
        }
        foreach (Finding f in findings)
        {
            string code = f.Code ?? "";
            string message = f.Message ?? "";
            Out("  [" + (f.Level ?? "") + "] " + (code.Length > 0 ? code + "：" : "") + message);
        }
    }

    private static void OutHints(List<string> hints)
    {
        if (hints == null || hints.Count == 0) return;
        Out("可操作提示：");
        for (int i = 0; i < hints.Count; i++)
            Out("  " + (i + 1).ToString(CultureInfo.InvariantCulture) + ". " + hints[i]);
    }

    // ------------------------------------------------------------------
    // list（只读）
    // ------------------------------------------------------------------

    private static int RunList(CliArgs a)
    {
        string home = ResolveHome(a.Home);
        Layout l = new Layout(home);

        Settings s;
        bool settingsExists;
        try
        {
            s = LoadSettingsReadOnly(l, out settingsExists);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("读取管理器设置失败（" + l.Config + "）：" + DescribeException(ex), ex);
        }

        List<Profile> profiles;
        try
        {
            profiles = Profiles.List(l) ?? new List<Profile>();
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("读取配置档案失败（" + l.Profiles + "）：" + DescribeException(ex), ex);
        }

        List<Mod> store;
        try
        {
            store = Packages.List(l) ?? new List<Mod>();
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("读取已安装模组包失败（" + l.Store + "）：" + DescribeException(ex), ex);
        }

        bool configured = IsEffectivelyConfigured(settingsExists, s);

        if (a.Json)
        {
            var profilesJson = new JsonArray();
            foreach (Profile p in profiles)
            {
                if (p == null) continue;
                bool active = settingsExists && !string.IsNullOrWhiteSpace(s.Active) &&
                              string.Equals(s.Active, p.Name, StringComparison.OrdinalIgnoreCase);
                var modsJson = new JsonArray();
                if (p.Mods != null)
                {
                    foreach (Mod m in p.Mods)
                    {
                        if (m == null) continue;
                        modsJson.Add(new JsonObject
                        {
                            ["id"] = m.Id ?? "",
                            ["name"] = m.Name ?? "",
                            ["version"] = m.Version ?? "",
                            ["author"] = m.Author ?? "",
                            ["enabled"] = m.Enabled,
                            ["sha256"] = m.Sha256 ?? ""
                        });
                    }
                }
                profilesJson.Add(new JsonObject
                {
                    ["name"] = p.Name ?? "",
                    ["active"] = active,
                    ["mods"] = modsJson
                });
            }

            var storeJson = new JsonArray();
            foreach (Mod m in store)
            {
                if (m == null) continue;
                storeJson.Add(new JsonObject
                {
                    ["id"] = m.Id ?? "",
                    ["name"] = m.Name ?? "",
                    ["version"] = m.Version ?? "",
                    ["author"] = m.Author ?? "",
                    ["sha256"] = m.Sha256 ?? ""
                });
            }

            var root = new JsonObject
            {
                ["command"] = "list",
                ["home"] = l.Root,
                ["config"] = l.Config,
                ["configExists"] = settingsExists,
                ["configured"] = configured,
                ["managed"] = settingsExists && s.Managed,
                ["active"] = settingsExists ? (s.Active ?? "") : "",
                ["previous"] = settingsExists ? (s.Previous ?? "") : "",
                ["profiles"] = profilesJson,
                ["store"] = storeJson
            };
            WriteJson(root);
            return ExitOk;
        }

        Out("管理器目录：" + l.Root);
        Out("配置文件：" + l.Config + "（" + (settingsExists ? "存在" : "不存在") + "）");
        if (!settingsExists)
            Out("提示：尚未配置管理器（settings.json 不存在）。可在桌面程序中完成首次配置，或确认 --home 是否正确。");
        Out("已接管：" + (settingsExists && s.Managed ? "是" : "否"));
        Out("活动配置：" + (settingsExists && !string.IsNullOrWhiteSpace(s.Active) ? s.Active : "未设置"));
        Out("上一配置：" + (settingsExists && !string.IsNullOrWhiteSpace(s.Previous) ? s.Previous : "未设置"));

        Out("配置档案（" + profiles.Count.ToString(CultureInfo.InvariantCulture) + "）：");
        if (profiles.Count == 0)
        {
            Out("  无。提示：可在桌面程序中创建、接管或从备份恢复配置档案。");
        }
        else
        {
            foreach (Profile p in profiles)
            {
                if (p == null) continue;
                var mods = p.Mods ?? new List<Mod>();
                int total = 0, enabled = 0;
                foreach (Mod m in mods)
                {
                    if (m == null) continue;
                    total++;
                    if (m.Enabled) enabled++;
                }
                bool active = settingsExists && !string.IsNullOrWhiteSpace(s.Active) &&
                              string.Equals(s.Active, p.Name, StringComparison.OrdinalIgnoreCase);
                Out("  " + (active ? "*" : " ") + " " + (p.Name ?? "") +
                    "（启用 " + enabled.ToString(CultureInfo.InvariantCulture) + "/" + total.ToString(CultureInfo.InvariantCulture) + "）" +
                    (active ? " [活动]" : ""));
                if (total == 0)
                {
                    Out("      （无模组）");
                }
                else
                {
                    foreach (Mod m in mods)
                    {
                        if (m == null) continue;
                        string idPart = (m.Id ?? "") + "@" + (m.Version ?? "");
                        string namePart = string.IsNullOrWhiteSpace(m.Name) ? "" : " " + m.Name;
                        Out("      - [" + (m.Enabled ? "启用" : "禁用") + "] " + idPart + namePart);
                    }
                }
            }
        }

        Out("已安装模组包（" + store.Count.ToString(CultureInfo.InvariantCulture) + "）：");
        if (store.Count == 0)
        {
            Out("  无。提示：可在桌面程序中导入 ZIP 或文件夹模组包。");
        }
        else
        {
            foreach (Mod m in store)
            {
                if (m == null) continue;
                string authorPart = string.IsNullOrWhiteSpace(m.Author) ? "" : "（作者：" + m.Author + "）";
                Out("  - " + (m.Id ?? "") + "@" + (m.Version ?? "") + " " + (m.Name ?? "") + authorPart);
            }
        }
        return ExitOk;
    }

    // ------------------------------------------------------------------
    // snapshots（只读）
    // ------------------------------------------------------------------

    private static int RunSnapshots(CliArgs a)
    {
        string home = ResolveHome(a.Home);
        Layout l = new Layout(home);

        List<Snapshot> snapshots;
        try
        {
            snapshots = Vault.List(l) ?? new List<Snapshot>();
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("读取存档快照失败（" + l.SavesDir + "）：" + DescribeException(ex), ex);
        }

        if (a.Json)
        {
            var arr = new JsonArray();
            foreach (Snapshot snap in snapshots)
            {
                if (snap == null) continue;
                arr.Add(new JsonObject
                {
                    ["id"] = snap.Id ?? "",
                    ["reason"] = snap.Reason ?? "",
                    ["createdUtc"] = FormatUtc(snap.CreatedUtc),
                    ["count"] = snap.Count,
                    ["bytes"] = snap.Bytes
                });
            }
            var root = new JsonObject
            {
                ["command"] = "snapshots",
                ["home"] = l.Root,
                ["savesDir"] = l.SavesDir,
                ["count"] = snapshots.Count,
                ["snapshots"] = arr
            };
            WriteJson(root);
            return ExitOk;
        }

        Out("管理器目录：" + l.Root);
        Out("快照目录：" + l.SavesDir);
        Out("快照数：" + snapshots.Count.ToString(CultureInfo.InvariantCulture));
        if (snapshots.Count == 0)
        {
            Out("尚无存档快照。");
            Out("提示：启动游戏、修复基线或恢复存档前会自动创建快照；快照保存在 " + l.SavesDir + "。");
            return ExitOk;
        }
        foreach (Snapshot snap in snapshots)
        {
            if (snap == null) continue;
            Out("  " + (snap.Id ?? "") + "  " + FormatUtc(snap.CreatedUtc) +
                "  文件 " + snap.Count.ToString(CultureInfo.InvariantCulture) +
                "  字节 " + snap.Bytes.ToString(CultureInfo.InvariantCulture) +
                "  原因：" + (snap.Reason ?? ""));
        }
        return ExitOk;
    }

    private static string FormatUtc(DateTime value)
    {
        DateTime utc = value.Kind == DateTimeKind.Utc ? value : value.ToUniversalTime();
        return utc.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
    }

    // ------------------------------------------------------------------
    // logs（只读）
    // ------------------------------------------------------------------

    private static int RunLogs(CliArgs a)
    {
        string home = ResolveHome(a.Home);
        Layout l = new Layout(home);
        int tail = a.Tail ?? DefaultLogTail;
        string logPath = Path.Combine(l.Logs, "dmm.log");

        try
        {
            Fs.Guard(l.Logs);
            Fs.Guard(logPath);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("日志路径无效（" + logPath + "）：" + DescribeException(ex), ex);
        }

        bool any = Fs.Exists(logPath);
        if (any && !File.Exists(logPath))
            throw new InvalidOperationException("日志路径不是普通文件：" + logPath);

        if (!File.Exists(logPath))
        {
            if (a.Json)
            {
                var root = new JsonObject
                {
                    ["command"] = "logs",
                    ["home"] = l.Root,
                    ["path"] = logPath,
                    ["exists"] = false,
                    ["tail"] = tail,
                    ["totalLines"] = 0,
                    ["lines"] = new JsonArray(),
                    ["message"] = "尚无日志（文件不存在）。"
                };
                WriteJson(root);
            }
            else
            {
                Out("日志文件：" + logPath);
                Out("尚无日志（文件不存在）。");
                Out("提示：日志会在桌面程序执行操作或启动游戏后生成；本命令只读，不会创建或修改日志文件。");
            }
            return ExitOk;
        }

        var lines = new Queue<string>();
        int totalLines = 0;
        try
        {
            using var stream = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.SequentialScan);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                totalLines++;
                lines.Enqueue(line);
                while (lines.Count > tail) lines.Dequeue();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            throw new InvalidOperationException("读取日志失败（" + logPath + "）：" + DescribeException(ex), ex);
        }

        if (a.Json)
        {
            var arr = new JsonArray();
            foreach (string line in lines) arr.Add(line);
            var root = new JsonObject
            {
                ["command"] = "logs",
                ["home"] = l.Root,
                ["path"] = logPath,
                ["exists"] = true,
                ["tail"] = tail,
                ["totalLines"] = totalLines,
                ["lines"] = arr
            };
            WriteJson(root);
            return ExitOk;
        }

        Out("日志文件：" + logPath);
        if (totalLines == 0)
        {
            Out("日志文件为空。");
            return ExitOk;
        }
        Out("显示最后 " + lines.Count.ToString(CultureInfo.InvariantCulture) + " 行（共 " + totalLines.ToString(CultureInfo.InvariantCulture) + " 行）：");
        foreach (string line in lines) Out(line);
        return ExitOk;
    }

    // ------------------------------------------------------------------
    // lock-check（只读）
    // ------------------------------------------------------------------

    private static int RunLockCheck(CliArgs a)
    {
        string home = ResolveHome(a.Home);
        string peer = NormalizeOptionPath(a.Peer, "--peer");
        Layout l = new Layout(home);

        Settings s;
        bool settingsExists;
        try
        {
            s = LoadSettingsReadOnly(l, out settingsExists);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("读取管理器设置失败（" + l.Config + "）：" + DescribeException(ex), ex);
        }
        if (!settingsExists)
            throw new InvalidOperationException("尚未配置管理器（settings.json 不存在：" + l.Config + "）。请先完成配置与接管，或检查 --home 参数。");
        if (!s.Managed)
            throw new InvalidOperationException("游戏尚未接管（Managed=false），没有活动配置可用于 lock-check。");
        if (string.IsNullOrWhiteSpace(s.Active))
            throw new InvalidOperationException("已接管但未设置活动配置（Active 为空），无法执行 lock-check。");

        Profile profile;
        try
        {
            profile = Profiles.Load(l, s.Active);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("读取活动配置失败（" + s.Active + "）：" + DescribeException(ex), ex);
        }

        string peerText = ReadSmallTextFile(peer, "对端 lock 文件", MaxSmallTextBytes);
        string ours = Checks.Lock(profile);
        bool same = Checks.SameLock(ours, peerText);
        int exitCode = same ? ExitOk : ExitError;

        if (a.Json)
        {
            var root = new JsonObject
            {
                ["command"] = "lock-check",
                ["home"] = l.Root,
                ["active"] = profile.Name ?? s.Active,
                ["peer"] = peer,
                ["same"] = same,
                ["exitCode"] = exitCode,
                ["ok"] = same
            };
            JsonNode? localLock = null;
            try { localLock = JsonNode.Parse(ours); } catch { localLock = null; }
            if (localLock != null) root["localLock"] = localLock;
            else root["localLockText"] = ours;
            WriteJson(root);
            return exitCode;
        }

        Out("管理器目录：" + l.Root);
        Out("活动配置：" + (profile.Name ?? s.Active));
        Out("本机锁：" + ours);
        Out("对端文件：" + peer);
        if (same)
            Out("比对结果：一致（SameLock=true）。");
        else
            Out("比对结果：不一致（SameLock=false）。请确认对端 lock 文件来自相同模组 id、版本与 SHA256 的活动配置。");
        return exitCode;
    }

    // ------------------------------------------------------------------
    // version / help / 输出辅助
    // ------------------------------------------------------------------

    private static int RunVersion(CliArgs a)
    {
        string version = GetVersion();
        if (a.Json)
        {
            var root = new JsonObject
            {
                ["command"] = "version",
                ["name"] = "dmm",
                ["version"] = version
            };
            WriteJson(root);
        }
        else
        {
            Out("dmm " + version);
        }
        return ExitOk;
    }

    private static string GetVersion()
    {
        Assembly assembly = typeof(Program).Assembly;
        string? info = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info))
        {
            string value = info.Trim();
            int plus = value.IndexOf('+');
            if (plus >= 0) value = value.Substring(0, plus);
            if (value.Length > 0) return value;
        }
        Version? ver = assembly.GetName().Version;
        if (ver == null) return "0.1.0";
        if (ver.Revision > 0) return ver.ToString(4);
        if (ver.Build >= 0) return ver.ToString(3);
        return ver.ToString(2);
    }

    private static void PrintHelp(string? topic)
    {
        if (topic != null)
            Out("帮助主题：" + topic.ToLowerInvariant());
        Out("DMM — Darkwood Mod Manager 只读命令行");
        Out("");
        Out("用法：");
        Out("  dmm <命令> [选项]");
        Out("  dmm --help | -h");
        Out("  dmm --version | -v");
        Out("");
        Out("命令：");
        Out("  doctor [--home <路径>] [--game <路径>] [--json]");
        Out("      只读诊断管理器、游戏基线、活动配置、存档与联机锁状态。");
        Out("      --game 仅在本次诊断中覆盖游戏目录，不写入设置文件。");
        Out("      未配置时输出管理器/游戏/存档路径与可操作提示，并以 0 退出。");
        Out("  list [--home <路径>] [--json]");
        Out("      列出配置档案、活动配置及其模组，以及 store 中已安装的模组包。");
        Out("  snapshots [--home <路径>] [--json]");
        Out("      列出存档快照（时间、文件数、字节数、原因）。");
        Out("  logs [--home <路径>] [--tail <行数>] [--json]");
        Out("      显示 logs/dmm.log 的最后若干行（默认 100 行，--tail 范围 1-10000）。");
        Out("  lock-check --peer <文件> [--home <路径>] [--json]");
        Out("      将当前活动配置的规范 lock 与对端 lock 文件比对（SameLock）。");
        Out("  version");
        Out("      显示版本。");
        Out("  help [命令]");
        Out("      显示本帮助。");
        Out("");
        Out("全局选项：");
        Out("  --home <绝对路径>   指定管理器数据目录；默认 %LOCALAPPDATA%\\DarkwoodModManager。");
        Out("  --json              以 JSON 输出（version/doctor/list/snapshots/logs/lock-check）。");
        Out("  --help, -h          显示帮助。");
        Out("  --version, -v       显示版本。");
        Out("");
        Out("退出码：");
        Out("  0  正常（doctor 未发现 error；未配置时也会给出路径与可操作提示）");
        Out("  1  异常（doctor 发现 error，或其他命令执行/校验失败，含 lock-check 不一致）");
        Out("  2  使用错误（未知命令/选项、缺少参数值、路径非绝对路径等）");
        Out("");
        Out("说明：本 CLI 只读，不执行安装、切换、启动游戏、修复、快照写入或恢复，");
        Out("      也不会修改游戏目录、存档目录与 settings.json。");
    }

    private static void WriteJson(JsonNode node)
    {
        Out(node.ToJsonString(JsonOutOptions));
    }

    private static void Out(string text)
    {
        Console.Out.WriteLine(text);
    }

    private static void Err(string text)
    {
        Console.Error.WriteLine(text);
    }

    private static string DescribeException(Exception ex)
    {
        var parts = new List<string>();
        Exception? current = ex;
        while (current != null && parts.Count < 4)
        {
            string message = (current.Message ?? "").Trim();
            if (message.Length > 0 && !parts.Contains(message))
                parts.Add(message);
            current = current.InnerException;
        }
        if (parts.Count == 0)
            return ex.GetType().Name;
        return string.Join(" → ", parts);
    }
}
