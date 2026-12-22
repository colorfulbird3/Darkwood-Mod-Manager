using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Dmm;

// 中文安全中心与设置、存档快照、Doctor 安全诊断与运行日志页。
// 不直接写 settings.json，不修改游戏、存档、store 或 profile 文件。
public sealed partial class MainWindow
{
    private string? _safetyGamePath;
    private string? _safetySavesPath;
    private string? _safetyProfileName;
    private bool? _safetyForceCopyDraft;
    private bool _safetyAckChecked;
    private string? _safetyProbeNote;
    private string? _safetySettingsNotice;
    private string? _safetyTrustedRoot;
    private string? _safetyBaselineProbe;
    private bool? _safetyMultiplayerDraft;
    private string? _safetyPeerLock;
    private string? _safetySavesNotice;
    private string? _safetyDoctorNotice;
    private string? _safetyLogsNotice;

    // -----------------------------------------------------------------
    // 页面入口
    // -----------------------------------------------------------------

    private UIElement SavesPage()
    {
        var nodes = new List<UIElement>();
        nodes.Add(Txt(L("存档备份", "Save backups"), 26));
        nodes.Add(SafetyLabel(L("安装模组、启动游戏、切换或恢复整合包前都会自动备份存档，也可以在这里手动备份。恢复备份前会先备份当前存档；空备份不会覆盖现有存档。", "DMM backs up your saves before installing mods, launching, switching or restoring playsets."), 13, "#A9AFB8"));
        if (!string.IsNullOrWhiteSpace(_safetySavesNotice))
            nodes.Add(SafetyNoticeCard(_safetySavesNotice!, true));

        Settings s = M.S;
        string savesPath = (s.Saves ?? "").Trim();
        bool configured = savesPath.Length > 0;
        string savesStatus;
        if (!configured)
        {
            savesStatus = L("还没有设置存档文件夹。请先到“设置”完成首次设置并开始管理。", "Choose a save folder in Settings first.");
        }
        else
        {
            try
            {
                if (!Path.IsPathFullyQualified(savesPath))
                {
                    savesStatus = L("存档文件夹需要填写完整路径（例如 C:\\Users\\...）：", "Use an absolute path to the save folder.") + savesPath;
                }
                else
                {
                    string fullSaves = Path.GetFullPath(savesPath);
                    Fs.Guard(fullSaves);
                    if (Directory.Exists(fullSaves))
                    {
                        int count = 0;
                        long bytes = 0;
                        string[] files = Fs.Files(fullSaves);
                        count = files.Length;
                        foreach (string file in files)
                        {
                            try
                            {
                                FileInfo fi = new FileInfo(file);
                                if (fi.Exists) bytes += fi.Length;
                            }
                            catch
                            {
                                // 单文件大小读取失败不影响列表显示。
                            }
                        }
                        savesStatus = L("存档文件夹：", "Save folder: ") + fullSaves + L("（现有 ", " (") + count.ToString(CultureInfo.InvariantCulture) +
                            L(" 个文件，共 ", " files, ") + SafetyFormatBytes(bytes) + "）。";
                    }
                    else if (File.Exists(fullSaves) || Fs.Exists(fullSaves))
                    {
                        savesStatus = L("这个存档路径被一个文件占用了，暂时不能备份或恢复：", "A file occupies this path. Cannot back up.") + fullSaves;
                    }
                    else
                    {
                        savesStatus = L("存档文件夹目前不存在：", "Save folder not found: ") + fullSaves +
                            L("（不会擅自创建；空备份不会覆盖现有存档）。", " (will not be created automatically. Empty backups cannot overwrite saves.)");
                    }
                }
            }
            catch (Exception ex)
            {
                savesStatus = SafetyErrorText(L("检查存档文件夹 ", "Inspect save folder ") + savesPath, ex);
            }
        }

        var currentNodes = new List<UIElement>
        {
            SafetyLabel(L("存档位置与备份存放", "Backup locations"), 16),
            SafetyLabel(savesStatus, 13),
            SafetyLabel(L("备份保存在：", "Backups: ") + M.L.SavesDir, 12, "#8F96A3"),
            Row(
                SafetyBtn(L("立即备份", "Back up now"), SafetyOnSnapshotNow, true, configured),
                SafetyBtn(L("刷新", "Refresh"), SafetyOnRefreshSaves)
            )
        };
        nodes.Add(Card(Stack(currentNodes.ToArray())));

        List<Snapshot> snapshots = new List<Snapshot>();
        string? listError = null;
        try
        {
            List<Snapshot> loaded = Vault.List(M.L);
            if (loaded != null) snapshots = loaded;
        }
        catch (Exception ex)
        {
            listError = SafetyErrorText(L("读取存档备份列表", "List backups"), ex);
        }

        if (listError != null)
        {
            nodes.Add(SafetyNoticeCard(listError, true));
            return Stack(nodes.ToArray());
        }

        if (snapshots.Count == 0)
        {
            nodes.Add(Card(Stack(
                SafetyLabel(L("还没有存档备份", "No backups"), 15),
                SafetyLabel(L("点“立即备份”做第一个备份。", "Select Back up now to create your first backup."), 13, "#A9AFB8")
            )));
            return Stack(nodes.ToArray());
        }

        var rows = new List<UIElement>();
        rows.Add(SafetyLabel(L("共 ", "Total: ") + snapshots.Count.ToString(CultureInfo.InvariantCulture) + L(" 个备份（新的在前）", " backups (newest first)"), 13, "#A9AFB8"));
        foreach (Snapshot snap in snapshots)
        {
            if (snap is null) continue;
            string id = snap.Id ?? "";
            string reason = Diagnostic(snap.Reason);
            string localTime = SafetyFormatLocalTime(snap.CreatedUtc);
            string utcTime = SafetyFormatUtcTime(snap.CreatedUtc);
            string sizeText = SafetyFormatBytes(snap.Bytes);
            string countText = snap.Count.ToString(CultureInfo.InvariantCulture);
            string bytesText = snap.Bytes.ToString(CultureInfo.InvariantCulture);
            string reasonText = reason.Length > 0 ? reason : L("（未记录原因）", "(no reason recorded)");
            string capturedId = id;
            Button restore = Btn(L("恢复这个备份", "Restore backup"), () => SafetyOnRestoreSave(capturedId), false);
            if (!configured)
            {
                restore.IsEnabled = false;
                restore.Opacity = 0.5;
            }
            var cardBody = new List<UIElement>
            {
                Row(
                    SafetyBadge(localTime + L("（本地）", " (local)"), "ok"),
                    SafetyLabel(countText + L(" 个文件", " files"), 13),
                    SafetyLabel(L("大小：", "Size: ") + sizeText, 13),
                    SafetyLabel(L("原因：", "Reason: ") + reasonText, 13)
                ),
                Row(restore)
            };
            Border snapCard = SafetyPanel(Stack(cardBody.ToArray()));
            ToolTipService.SetToolTip(snapCard, L("备份 ID：", "Backup ID: ") + id + L(" · UTC 时间：", " · UTC: ") + utcTime + " · " + bytesText + L(" 字节", " bytes"));
            rows.Add(snapCard);
        }

        if (rows.Count > 1)
        {
            ScrollViewer scroll = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                MaxHeight = 560,
                Margin = new Thickness(0, 6, 0, 0),
                Content = Stack(rows.ToArray())
            };
            nodes.Add(scroll);
        }
        else
        {
            nodes.AddRange(rows);
        }
        return Stack(nodes.ToArray());
    }

    private UIElement SettingsPage()
    {
        Settings s = M.S;
        var nodes = new List<UIElement>();
        nodes.Add(Txt(L("安全体检与设置", "Settings"), 26));
        nodes.Add(LanguagePicker());
        nodes.Add(AccountCard());
        nodes.Add(SafetyLabel(L("在这里填写游戏和存档文件夹、开始管理游戏，也可以修复游戏组件或设置联机。会改动文件的操作都会先检查并备份，游戏运行时不能执行。", "Set up Darkwood, repair components or configure multiplayer. Exit the game before making file changes."), 13, "#A9AFB8"));
        if (!string.IsNullOrWhiteSpace(_safetySettingsNotice))
            nodes.Add(SafetyNoticeCard(_safetySettingsNotice!, true));

        if (!s.Managed)
        {
            if (SafetyConfigured(s))
            {
                nodes.Add(SafetyStatusSection(s));
                nodes.Add(SafetyGap());
            }
            nodes.Add(SafetyOnboardingSection(s));
            if (SafetyConfigured(s))
            {
                nodes.Add(SafetyGap());
                nodes.Add(SafetyBaselineSection(s));
                nodes.Add(SafetyGap());
                nodes.Add(SafetyRecoverySection());
            }
        }
        else
        {
            nodes.Add(SafetyStatusSection(s));
            nodes.Add(SafetyGap());
            nodes.Add(SafetyModeSection(s));
            nodes.Add(SafetyGap());
            nodes.Add(SafetyRepairSection(s));
            nodes.Add(SafetyGap());
            nodes.Add(SafetyBaselineSection(s));
            nodes.Add(SafetyGap());
            nodes.Add(SafetyNetworkSection(s));
        }
        return Stack(nodes.ToArray());
    }

    private UIElement DoctorPage()
    {
        var nodes = new List<UIElement>();
        nodes.Add(Txt(L("安全体检", "Health Check"), 26));
        nodes.Add(SafetyLabel(L("检查游戏环境、设置、模组文件夹和联机设置。这里只查看，不会改动任何文件；结果按“有问题 / 要留意 / 正常”显示。", "Review the game environment, settings, mods and multiplayer configuration."), 13, "#A9AFB8"));
        if (!string.IsNullOrWhiteSpace(_safetyDoctorNotice))
            nodes.Add(SafetyNoticeCard(_safetyDoctorNotice!, true));

        List<Finding> findings = new List<Finding>();
        string? inspectError = null;
        try
        {
            List<Finding> raw = M.Inspect();
            if (raw != null) findings = raw;
        }
        catch (Exception ex)
        {
            inspectError = SafetyErrorText(L("运行安全体检", "Run checks"), ex);
        }
        if (inspectError != null)
            nodes.Add(SafetyNoticeCard(inspectError, true));

        List<Finding> ordered = findings
            .Where(f => f != null)
            .OrderBy(f => SafetyLevelRank(f.Level ?? ""))
            .ToList();
        int errors = ordered.Count(f => SafetyLevelIs(f.Level, "error"));
        int warnings = ordered.Count(f => SafetyLevelIs(f.Level, "warning"));
        int oks = ordered.Count(f => SafetyLevelIs(f.Level, "ok"));
        int others = ordered.Count - errors - warnings - oks;

        var summaryBadges = new List<UIElement>
        {
            SafetyBadge(L("有问题 ", "Errors: ") + errors.ToString(CultureInfo.InvariantCulture), "error"),
            SafetyBadge(L("要留意 ", "Warnings: ") + warnings.ToString(CultureInfo.InvariantCulture), "warning"),
            SafetyBadge(L("正常 ", "Passed: ") + oks.ToString(CultureInfo.InvariantCulture), "ok")
        };
        if (others > 0)
            summaryBadges.Add(SafetyBadge(L("其他 ", "Other: ") + others.ToString(CultureInfo.InvariantCulture), "other"));
        summaryBadges.Add(SafetyBtn(L("重新体检", "Run again"), SafetyOnRefreshDoctor));
        var summaryNodes = new List<UIElement>
        {
            SafetyLabel(L("检查结果", "Results"), 16),
            Row(summaryBadges.ToArray()),
            SafetyLabel(L("有问题＝会影响启动或切换，或文件有异常，需要先处理；要留意＝可能影响使用，建议查看；正常＝检查通过。", "Resolve errors first. Review warnings before launching or switching playsets."), 12, "#8F96A3")
        };
        nodes.Add(Card(Stack(summaryNodes.ToArray())));

        bool pluginSevere = ordered.Any(f => SafetyLevelIs(f.Level, "error") &&
            (string.Equals(f.Code ?? "", "extra-dll", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(f.Code ?? "", "unknown-file", StringComparison.OrdinalIgnoreCase)));
        nodes.Add(SafetyRiskCard(L("模组写入提醒", "Mod file changes"), SafetyPluginWriteRiskText(ordered, M.S), pluginSevere));

        bool steamSevere;
        string steamText = SafetySteamLossText(M.S, out steamSevere);
        nodes.Add(SafetyRiskCard(L("Steam 校验可能移除游戏组件", "Steam verification may remove components"), steamText, steamSevere));

        var findingRows = new List<UIElement>();
        if (ordered.Count == 0)
        {
            findingRows.Add(SafetyLabel(L("没有检查结果。", "No results."), 13, "#A9AFB8"));
        }
        else
        {
            foreach (Finding item in ordered)
            {
                if (item is null) continue;
                string level = item.Level ?? "";
                string code = item.Code ?? "";
                string message = Diagnostic(item.Message);
                var head = new List<UIElement>
                {
                    SafetyBadge(SafetyLevelLabel(level), level)
                };
                TextBlock codeBlock = SafetyLabel(code.Length > 0 ? code : L("（无代码）", "(no code)"), 12, "#8F96A3", false);
                codeBlock.VerticalAlignment = VerticalAlignment.Center;
                head.Add(codeBlock);
                findingRows.Add(SafetyPanel(Stack(
                    Row(head.ToArray()),
                    SafetyLabel(message.Length > 0 ? message : L("（无消息）", "(no message)"), 13)
                )));
            }
        }
        var findingNodes = new List<UIElement>
        {
            SafetyLabel(L("检查结果（共 ", "Results (") + ordered.Count.ToString(CultureInfo.InvariantCulture) + L(" 项，先看有问题的）", ", errors first)"), 16)
        };
        if (ordered.Count > 8)
        {
            findingNodes.Add(new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                MaxHeight = 500,
                Margin = new Thickness(0, 4, 0, 0),
                Content = Stack(findingRows.ToArray())
            });
        }
        else
        {
            findingNodes.AddRange(findingRows);
        }
        nodes.Add(Card(Stack(findingNodes.ToArray())));

        string logPath = Path.Combine(M.L.Logs, "dmm.log");
        string logInfo;
        string logTail = SafetyReadLogTail(logPath, 12, 64 * 1024, out logInfo);
        nodes.Add(Card(Stack(
            SafetyLabel(L("最近的运行日志（12 行）", "Recent log (12 lines)"), 16),
            SafetyLabel(logInfo, 12, "#8F96A3"),
            SafetyPanel(Stack(SafetyMono(logTail.Length > 0 ? logTail : L("（无日志内容）", "(no entries)"), 12))),
            Row(
                SafetyBtn(L("查看完整日志", "Full log"), SafetyOnOpenLogsPage, true),
                SafetyBtn(L("刷新日志", "Refresh"), SafetyOnRefreshDoctor)
            )
        )));

        return Stack(nodes.ToArray());
    }

    private UIElement LogsPage()
    {
        var nodes = new List<UIElement>();
        nodes.Add(Txt(L("运行日志", "Logs"), 26));
        nodes.Add(SafetyLabel(L("显示最近的管理器运行记录，只供查看，不会改动日志。", "Recent activity. This view is read-only."), 13, "#A9AFB8"));
        if (!string.IsNullOrWhiteSpace(_safetyLogsNotice))
            nodes.Add(SafetyNoticeCard(_safetyLogsNotice!, true));

        string logPath = Path.Combine(M.L.Logs, "dmm.log");
        string logInfo;
        string logTail = SafetyReadLogTail(logPath, 200, 128 * 1024, out logInfo);
        string shown = logTail.Length > 0 ? logTail : (logInfo.StartsWith("【", StringComparison.Ordinal) ? logInfo : L("（无日志内容）", "(no entries)"));
        nodes.Add(Card(Stack(
            SafetyLabel(L("日志文件：", "Log file: ") + logPath, 12, "#8F96A3"),
            SafetyLabel(logInfo, 12, "#A9AFB8"),
            Row(
                SafetyBtn(L("刷新日志", "Refresh"), SafetyOnRefreshLogs, true),
                SafetyBtn(L("返回安全体检", "Health Check"), SafetyOnOpenDoctorPage)
            ),
            new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                MaxHeight = 560,
                Margin = new Thickness(0, 6, 0, 0),
                Content = SafetyPanel(Stack(SafetyMono(shown, 12)))
            }
        )));
        return Stack(nodes.ToArray());
    }

    // -----------------------------------------------------------------
    // 设置页各区块
    // -----------------------------------------------------------------

    private UIElement SafetyOnboardingSection(Settings s)
    {
        string gameInput = _safetyGamePath ?? s.Game ?? "";
        string savesInput = _safetySavesPath ?? s.Saves ?? "";
        string profileInput = _safetyProfileName ?? L("默认配置", "Default");
        bool forceCopy = _safetyForceCopyDraft ?? s.ForceCopy;

        var nodes = new List<UIElement>();
        nodes.Add(SafetyLabel(L("首次设置：选择文件夹，然后开始管理", "First setup"), 16));
        nodes.Add(SafetyLabel(L("先退出游戏。第一次点“开始管理”时，会备份并保留你已有的模组和设置。", "Exit Darkwood first. Existing mods and settings will be backed up and kept in your first playset."), 13, "#A9AFB8"));
        nodes.Add(SafetyGap(4));

        nodes.Add(SafetyLabel(L("1. 游戏文件夹（选包含 Darkwood.exe 的那个文件夹）", "1. Game folder containing Darkwood.exe"), 13));
        nodes.Add(SafetyInput(gameInput, v =>
        {
            _safetyGamePath = v;
            _safetyAckChecked = false;
        }));
        nodes.Add(Row(
            SafetyBtn(L("选择游戏文件夹…", "Browse…"), SafetyOnBrowseGame),
            SafetyBtn(L("选择 Darkwood.exe…", "Select Darkwood.exe…"), SafetyOnPickGameExe),
            SafetyBtn(L("自动查找", "Auto-detect"), SafetyOnProbe, true),
            SafetyBtn(L("刷新", "Refresh"), SafetyOnRefreshSettings)
        ));

        nodes.Add(SafetyLabel(L("2. 存档文件夹（默认在 LocalLow\\Acid Wizard Studio\\Darkwood\\1_4Save）", "2. Save folder (LocalLow)"), 13));
        nodes.Add(SafetyLabel(L("选里面有 prof1 等文件夹的 1_4Save，避免把上一级的旧备份也选进来。", "Select 1_4Save containing prof1, not its parent folder."), 12, "#A9AFB8"));
        nodes.Add(SafetyInput(savesInput, v =>
        {
            _safetySavesPath = v;
            _safetyAckChecked = false;
        }));
        nodes.Add(Row(SafetyBtn(L("选择存档文件夹…", "Browse saves…"), SafetyOnBrowseSaves)));

        nodes.Add(SafetyLabel(L("3. 整合包名称与保存方式", "3. Playset name and storage"), 13));
        nodes.Add(SafetyInput(profileInput, v => _safetyProfileName = v));
        nodes.Add(SafetyCheck(L("使用复制方式（不创建链接；兼容性更好，切换稍慢）", "Copy files (no links, slower switching)"), forceCopy, v => _safetyForceCopyDraft = v));
        nodes.Add(ShellFold(
            L("高级：复制方式和链接方式有什么区别", "Advanced: copies vs. links"),
            SafetyLabel(L("链接方式（默认）：游戏读取的模组和设置文件夹会指向管理器里的当前整合包，切换时不用重新复制文件（磁盘一般需要支持链接）。复制方式：启动前把模组和设置文件复制到游戏文件夹，兼容性更好，适合磁盘不支持链接、跨盘或链接方式出问题时使用。", "Links point to the active playset. Copies take longer to switch but work on more drives."), 12.5, "#A9AFB8")));

        if (!string.IsNullOrWhiteSpace(_safetyProbeNote))
            nodes.Add(SafetyNoticeCard(_safetyProbeNote!, false));
        nodes.Add(SafetyGap(4));

        nodes.Add(SafetyLabel(L("4. 开始前确认（只读检查，不会改动文件）", "4. Review (read-only)"), 13));
        string bep = "";
        try
        {
            string gameTrim = gameInput.Trim();
            if (gameTrim.Length > 0 && Path.IsPathFullyQualified(gameTrim))
                bep = Path.Combine(Path.GetFullPath(gameTrim), "BepInEx");
        }
        catch
        {
            bep = "";
        }
        string gameProbe = SafetyGameProbeText(gameInput);
        string pluginsState = bep.Length > 0 ? SafetyDirStateText(Path.Combine(bep, "plugins")) : L("请先填写完整的游戏文件夹路径。", "Enter the full game path.");
        string configState = bep.Length > 0 ? SafetyDirStateText(Path.Combine(bep, "config")) : L("请先填写完整的游戏文件夹路径。", "Enter the full game path.");
        string savesProbe = SafetySavesProbeText(savesInput);
        string savesShown = savesInput.Trim().Length > 0 ? savesInput.Trim() : L("（尚未填写）", "(empty)");
        string profileShown = profileInput.Trim().Length > 0 ? profileInput.Trim() : L("（尚未填写）", "(empty)");
        nodes.Add(SafetyPanel(Stack(
            SafetyLabel(L("游戏文件夹检查：", "Game check: ") + gameProbe, 13),
            SafetyLabel(L("现有模组文件：", "Current mod files: ") + pluginsState, 13),
            SafetyLabel(L("现有设置文件：", "Current config files: ") + configState, 13),
            SafetyLabel(L("存档文件夹情况：", "Save status: ") + savesProbe, 13),
            SafetyLabel(L("将使用的存档文件夹：", "Save folder: ") + savesShown + L("（请核对）", " (verify)"), 13, "#E5C07B"),
            SafetyLabel(L("保存方式：", "Storage: ") + (forceCopy ? L("复制方式（不创建链接）", "Copy files") : L("链接方式（磁盘支持时用链接，否则自动复制）", "Links (copy if unsupported)")), 13),
            SafetyLabel(L("整合包名称：", "Playset: ") + profileShown, 13)
        )));

        nodes.Add(SafetyCheck(L("我已核对游戏文件夹、存档文件夹和现有模组/设置情况", "I verified the folders and existing mods."), _safetyAckChecked, v => _safetyAckChecked = v));
        nodes.Add(Row(
            SafetyBtn(L("开始管理…", "Start managing…"), SafetyOnAdopt, true),
            SafetyBtn(L("只保存文件夹设置（稍后再管理）…", "Save paths only…"), SafetyOnConfigureOnly)
        ));
        nodes.Add(SafetyLabel(L("纯净游戏会安装随附 BepInEx 5，已有完整环境会复用，并列出文件夹和现有模组情况。默认存档位置不会自动生效，需要你核对。", "DMM installs bundled BepInEx 5 on clean installs and reuses complete setups. Verify the save path first."), 12, "#8F96A3"));
        return Card(Stack(nodes.ToArray()));
    }

    private UIElement SafetyStatusSection(Settings s)
    {
        string game = string.IsNullOrWhiteSpace(s.Game) ? L("（未设置）", "(not set)") : s.Game ?? "";
        string saves = string.IsNullOrWhiteSpace(s.Saves) ? L("（未设置）", "(not set)") : s.Saves ?? "";
        string active = string.IsNullOrWhiteSpace(s.Active) ? L("（无）", "(none)") : s.Active ?? "";
        string activePath = "";
        if (!string.IsNullOrWhiteSpace(s.Active))
        {
            try
            {
                activePath = M.L.ProfileDir(s.Active);
            }
            catch (Exception ex)
            {
                activePath = SafetyErrorText(L("查找当前整合包文件夹", "Find playset folder"), ex);
            }
        }
        string previous = string.IsNullOrWhiteSpace(s.Previous) ? L("（无）", "(none)") : s.Previous ?? "";
        string peerLock = string.IsNullOrWhiteSpace(s.PeerLock) ? L("（未设置）", "(not set)") : s.PeerLock ?? "";
        string lastError = string.IsNullOrWhiteSpace(s.LastError) ? L("（无）", "(none)") : s.LastError ?? "";

        var lines = new List<UIElement>
        {
            SafetyLabel(L("当前状态", "Status"), 16),
            SafetyLabel(L("管理器目录：", "Manager folder: ") + M.L.Root, 12, "#8F96A3"),
            SafetyLabel(L("管理状态：", "Management: ") + (s.Managed ? L("已开始管理", "Managed") : L("还未开始管理", "Not managed")), 13),
            SafetyLabel(L("游戏文件夹：", "Game: ") + game, 13),
            SafetyLabel(L("存档文件夹：", "Save folder: ") + saves, 13),
            SafetyLabel(L("保存方式：", "Storage: ") + SafetyModeLabel(s), 13),
            SafetyLabel(L("当前整合包：", "Active playset: ") + active + (activePath.Length > 0 ? L("  ·  位置：", " · Location: ") + activePath : ""), 13),
            SafetyLabel(L("上一整合包：", "Previous: ") + previous, 13),
            SafetyLabel(L("联机：", "Multiplayer: ") + (s.Multiplayer ? L("已开启", "On") : L("已关闭（单机）", "Off (solo)")) + L("  ·  对方校验文件：", " · Peer manifest: ") + peerLock, 13),
            SafetyLabel(L("最近一次错误：", "Last error: ") + lastError, 13, string.IsNullOrWhiteSpace(s.LastError) ? "#A9AFB8" : "#E06C75")
        };
        return Card(Stack(lines.ToArray()));
    }

    private UIElement SafetyModeSection(Settings s)
    {
        bool forceCopy = _safetyForceCopyDraft ?? s.ForceCopy;
        return Card(Stack(
            SafetyLabel(L("保存方式：复制 / 链接", "Storage mode"), 16),
            SafetyLabel(L("当前方式：", "Mode: ") + SafetyModeLabel(s) + "。", 13),
            SafetyLabel(L("链接方式切换整合包更快；复制方式兼容性更好。切换方式会重新生成当前整合包的文件，并先备份存档；游戏运行时不能切换。", "Links switch faster. Copies work on more drives."), 13, "#A9AFB8"),
            SafetyCheck(L("使用复制方式（不创建链接）", "Use copies (no links)"), forceCopy, v => _safetyForceCopyDraft = v),
            Row(SafetyBtn(L("切换保存方式…", "Change mode…"), SafetyOnApplyMode, true)),
            ShellFold(
                L("高级：两种方式具体做什么", "Advanced: storage modes"),
                SafetyLabel(L("链接方式：用系统目录链接把游戏里的模组和设置文件夹指向当前整合包（需要文件系统支持，一般 NTFS 可以）。复制方式：直接复制文件到游戏文件夹，适合文件系统不支持链接或你不想使用链接的情况。", "Links point game folders to the active playset. Copy mode stores copies in the game directory."), 12.5, "#A9AFB8"))
        ));
    }

    private UIElement SafetyRepairSection(Settings s)
    {
        string active = string.IsNullOrWhiteSpace(s.Active) ? L("（无）", "(none)") : s.Active ?? "";
        string game = string.IsNullOrWhiteSpace(s.Game) ? L("（未设置）", "(not set)") : s.Game ?? "";
        return Card(Stack(
            SafetyLabel(L("修复模组文件夹", "Repair mod folders"), 16),
            SafetyLabel(L("游戏文件夹：", "Game: ") + game + L("  ·  当前整合包：", " · Active playset: ") + active + L("  ·  保存方式：", " · Storage: ") + SafetyModeLabel(s), 13),
            SafetyLabel(L("当游戏文件夹里的模组或设置文件夹丢失、损坏，或和当前整合包对不上时，可以用它重建。只处理管理器自己创建的内容；不认识的或被改过的文件夹会被拒绝，不会覆盖或删除未知文件。修复前会先备份存档，中途失败会尝试恢复；游戏运行时不能修复。", "Repair missing or damaged mod and configuration folders. Unknown files will not be overwritten."), 13, "#A9AFB8"),
            Row(SafetyBtn(L("修复模组文件夹…", "Repair folders…"), SafetyOnRepairLinks, true))
        ));
    }

    private UIElement SafetyRecoverySection()
    {
        return Card(Stack(
            SafetyLabel(L("恢复中断的操作", "Recover interrupted operations"), 16),
            SafetyLabel(L("如果上次开始管理、切换整合包或恢复存档中途被关机或中断，可以用它检查并恢复。无法安全恢复时会停下并说明原因，不会删除未知数据；游戏运行时不能操作。", "Check for interrupted setup, playset switches or save restores."), 13, "#A9AFB8"),
            Row(SafetyBtn(L("恢复中断的操作…", "Recover…"), SafetyOnRecover))
        ));
    }

    private UIElement SafetyBaselineSection(Settings s)
    {
        bool configured = SafetyConfigured(s);
        string rootInput = _safetyTrustedRoot ?? "";
        var nodes = new List<UIElement>
        {
            SafetyLabel(L("BepInEx 5 · 共享组件", "BepInEx 5 · Shared components"), 16),
            Row(SafetyBtn(L("用随附版本修复…", "Repair from bundle…"), () =>
            {
                if (Confirm(L("备份后恢复 BepInEx 5.4.23.5 的 core 和启动文件？保留插件和配置。", "Back up and restore BepInEx 5.4.23.5 core and startup files? Plugins and settings will be kept.")))
                    Run(() => M.EnsureRuntime(true), L("组件修复完成", "Components repaired"));
            }, false, configured),
            SafetyBtn(L("导入共享补丁或翻译 ZIP…", "Import shared patch or language ZIP…"), InstallSharedPackage, false, s.Managed)),
            SafetyLabel(L("Steam 的“验证游戏文件完整性”或游戏更新可能移除或覆盖 winhttp.dll、doorstop_config.ini 和 BepInEx/core，导致模组不生效。体检发现缺失时，可用随附版本修复，也可自行选择可信的 BepInEx 5 文件夹（里面必须包含这三项）。修复只会替换这三项：会先备份存档，并把旧组件备份到管理器里，不会动你的模组和设置文件夹；游戏运行时不能修复。", "Steam verification or game updates can remove loader files. Use a trusted BepInEx source."), 13, "#A9AFB8"),
            SafetyLabel(L("可信的 BepInEx 文件夹（请确认来源可信）：", "Trusted BepInEx folder"), 13),
            SafetyInput(rootInput, v =>
            {
                _safetyTrustedRoot = v;
                _safetyBaselineProbe = null;
            }),
            Row(
                SafetyBtn(L("选择可信的 BepInEx 文件夹…", "Browse…"), SafetyOnBrowseTrusted),
                SafetyBtn(L("检查这个文件夹", "Check folder"), SafetyOnProbeTrusted),
                SafetyBtn(L("修复游戏组件…", "Repair loader…"), SafetyOnRepairBaseline, false, configured)
            )
        };
        if (!configured)
            nodes.Add(SafetyLabel(L("请先保存游戏文件夹和存档文件夹设置，之后才能修复游戏组件。", "Save the game and save paths first."), 12, "#E5C07B"));
        if (!string.IsNullOrWhiteSpace(_safetyBaselineProbe))
            nodes.Add(SafetyNoticeCard(_safetyBaselineProbe!, false));
        return Card(Stack(nodes.ToArray()));
    }

    private UIElement SafetyNetworkSection(Settings s)
    {
        if (!s.Managed)
        {
            return Card(Stack(
                SafetyLabel(L("联机设置", "Multiplayer"), 16),
                SafetyLabel(L("完成首次管理、有了当前整合包和校验文件后，才能开启联机。", "Complete setup and select a playset before configuring multiplayer."), 13, "#A9AFB8")
            ));
        }
        bool multiplayer = _safetyMultiplayerDraft ?? s.Multiplayer;
        string peerInput = _safetyPeerLock ?? s.PeerLock ?? "";
        string currentPeer = string.IsNullOrWhiteSpace(s.PeerLock) ? L("（未设置）", "(not set)") : s.PeerLock ?? "";
        return Card(Stack(
            SafetyLabel(L("联机设置", "Multiplayer"), 16),
            SafetyLabel(L("当前状态：", "Status: ") + (s.Multiplayer ? L("已开启", "On") : L("已关闭（单机）", "Off (solo)")) + L("  ·  对方校验文件：", " · Peer manifest: ") + currentPeer, 13),
            SafetyLabel(L("开启联机时，需要选择对方电脑上的校验文件（lock 文件），而且内容必须和当前整合包的一致，否则不能开启；启动前还会再核对一次。关闭联机时路径可以留空。", "Select your teammate’s manifest to compare mod setups."), 13, "#A9AFB8"),
            SafetyCheck(L("开启联机（需要和对方的校验文件一致）", "Enable multiplayer (matching manifests required)"), multiplayer, v => _safetyMultiplayerDraft = v),
            SafetyInput(peerInput, v => _safetyPeerLock = v),
            Row(
                SafetyBtn(L("选择对方的校验文件…", "Select peer manifest…"), SafetyOnPickPeer),
                SafetyBtn(L("保存联机设置…", "Save multiplayer settings…"), SafetyOnApplyNetwork, true)
            )
        ));
    }

    // -----------------------------------------------------------------
    // 事件处理（全部捕获异常并写入页面提示，避免 UI 线程未处理异常）
    // -----------------------------------------------------------------

    private void SafetyRefreshSettingsPage()
    {
        try { RefreshView(); }
        catch (Exception ex) { _safetySettingsNotice = ((_safetySettingsNotice ?? "") + "\n" + SafetyErrorText(L("刷新设置页", "Refresh settings"), ex)).Trim(); }
    }

    private void SafetyRefreshSavesPage()
    {
        try { RefreshView(); }
        catch (Exception ex) { _safetySavesNotice = ((_safetySavesNotice ?? "") + "\n" + SafetyErrorText(L("刷新存档页", "Refresh saves"), ex)).Trim(); }
    }

    private void SafetyRefreshDoctorPage()
    {
        try { RefreshView(); }
        catch (Exception ex) { _safetyDoctorNotice = ((_safetyDoctorNotice ?? "") + "\n" + SafetyErrorText(L("刷新安全体检页", "Refresh health check"), ex)).Trim(); }
    }

    private void SafetyRefreshLogsPage()
    {
        try { RefreshView(); }
        catch (Exception ex) { _safetyLogsNotice = ((_safetyLogsNotice ?? "") + "\n" + SafetyErrorText(L("刷新日志页", "Refresh logs"), ex)).Trim(); }
    }

    private void SafetyOnRefreshSettings()
    {
        _safetySettingsNotice = null;
        SafetyRefreshSettingsPage();
    }

    private void SafetyOnRefreshSaves()
    {
        _safetySavesNotice = null;
        SafetyRefreshSavesPage();
    }

    private void SafetyOnRefreshDoctor()
    {
        _safetyDoctorNotice = null;
        SafetyRefreshDoctorPage();
    }

    private void SafetyOnRefreshLogs()
    {
        _safetyLogsNotice = null;
        SafetyRefreshLogsPage();
    }

    private void SafetyOnOpenLogsPage()
    {
        _safetyDoctorNotice = null;
        try { ShowPage("logs"); }
        catch (Exception ex)
        {
            _safetyDoctorNotice = SafetyErrorText(L("打开日志页", "Open logs"), ex);
            SafetyRefreshDoctorPage();
        }
    }

    private void SafetyOnOpenDoctorPage()
    {
        _safetyLogsNotice = null;
        try { ShowPage("doctor"); }
        catch (Exception ex)
        {
            _safetyLogsNotice = SafetyErrorText(L("打开安全体检页", "Open health check"), ex);
            SafetyRefreshLogsPage();
        }
    }

    private void SafetyOnProbe()
    {
        _safetySettingsNotice = null;
        try
        {
            var notes = new List<string>();
            try
            {
                string detectedGame = Doctor.DetectGame();
                _safetyGamePath = detectedGame;
                notes.Add(L("已找到游戏文件夹：", "Game found: ") + detectedGame);
            }
            catch (Exception ex)
            {
                notes.Add(SafetyErrorText(L("自动查找游戏文件夹", "Detect game folder"), ex));
            }
            try
            {
                string defaultSaves = ShellResolveDefaultSaves();
                _safetySavesPath = defaultSaves;
                notes.Add(L("已填入默认存档位置：", "Default saves: ") + defaultSaves + L("（请核对是否为 1_4Save 文件夹；不会自动生效，目录不存在也不会擅自创建）", " (verify the 1_4Save folder)"));
            }
            catch (Exception ex)
            {
                notes.Add(SafetyErrorText(L("填入默认存档位置", "Use default save path"), ex));
            }
            _safetyAckChecked = false;
            _safetyProbeNote = string.Join("\n", notes.ToArray());
            SafetyRefreshSettingsPage();
        }
        catch (Exception ex)
        {
            _safetySettingsNotice = SafetyErrorText(L("自动查找文件夹", "Auto-detect folders"), ex);
            SafetyRefreshSettingsPage();
        }
    }

    private void SafetyOnBrowseGame()
    {
        _safetySettingsNotice = null;
        try
        {
            string? picked = Folder();
            if (!string.IsNullOrWhiteSpace(picked))
            {
                _safetyGamePath = picked;
                _safetyAckChecked = false;
                _safetyProbeNote = L("已选择游戏文件夹：", "Game selected: ") + picked;
                SafetyRefreshSettingsPage();
            }
        }
        catch (Exception ex)
        {
            _safetySettingsNotice = SafetyErrorText(L("选择游戏文件夹", "Select game folder"), ex);
            SafetyRefreshSettingsPage();
        }
    }

    private void SafetyOnPickGameExe()
    {
        _safetySettingsNotice = null;
        try
        {
            string? file = Pick(L("Darkwood 程序 (Darkwood.exe)|Darkwood.exe|可执行文件 (*.exe)|*.exe", "Darkwood (Darkwood.exe)|Darkwood.exe|Executables (*.exe)|*.exe"));
            if (!string.IsNullOrWhiteSpace(file))
            {
                string? dir = null;
                try { dir = Path.GetDirectoryName(file); }
                catch (Exception ex)
                {
                    throw new InvalidOperationException(L("无法从所选的 Darkwood.exe 取得所在文件夹：", "Cannot locate game folder from executable.") + file + "（" + ex.GetType().Name + "：" + ex.Message + "）", ex);
                }
                if (string.IsNullOrWhiteSpace(dir))
                    throw new InvalidOperationException(L("所选文件路径无效，无法取得所在文件夹：", "Invalid file path: ") + file);
                _safetyGamePath = dir;
                _safetyAckChecked = false;
                _safetyProbeNote = L("已根据 Darkwood.exe 设置游戏文件夹：", "Game folder set: ") + dir;
                SafetyRefreshSettingsPage();
            }
        }
        catch (Exception ex)
        {
            _safetySettingsNotice = SafetyErrorText(L("选择 Darkwood.exe", "Select Darkwood.exe"), ex);
            SafetyRefreshSettingsPage();
        }
    }

    private void SafetyOnBrowseSaves()
    {
        _safetySettingsNotice = null;
        try
        {
            string? picked = Folder();
            if (!string.IsNullOrWhiteSpace(picked))
            {
                _safetySavesPath = picked;
                _safetyAckChecked = false;
                _safetyProbeNote = L("已选择存档文件夹：", "Saves selected: ") + picked + L("（请确认选的是 1_4Save 这个专用文件夹，不是上一级或旧备份文件夹）", " (verify 1_4Save, not a parent folder or backup)");
                SafetyRefreshSettingsPage();
            }
        }
        catch (Exception ex)
        {
            _safetySettingsNotice = SafetyErrorText(L("选择存档文件夹", "Select save folder"), ex);
            SafetyRefreshSettingsPage();
        }
    }

    private void SafetyOnBrowseTrusted()
    {
        _safetySettingsNotice = null;
        try
        {
            string? picked = Folder();
            if (!string.IsNullOrWhiteSpace(picked))
            {
                _safetyTrustedRoot = picked;
                _safetyBaselineProbe = SafetyTrustedProbeText(picked);
                SafetyRefreshSettingsPage();
            }
        }
        catch (Exception ex)
        {
            _safetySettingsNotice = SafetyErrorText(L("选择可信的 BepInEx 文件夹", "Select trusted BepInEx folder"), ex);
            SafetyRefreshSettingsPage();
        }
    }

    private void SafetyOnProbeTrusted()
    {
        _safetySettingsNotice = null;
        try
        {
            string root = (_safetyTrustedRoot ?? "").Trim();
            _safetyBaselineProbe = SafetyTrustedProbeText(root);
            SafetyRefreshSettingsPage();
        }
        catch (Exception ex)
        {
            _safetySettingsNotice = SafetyErrorText(L("检查可信的 BepInEx 文件夹", "Check trusted folder"), ex);
            SafetyRefreshSettingsPage();
        }
    }

    private void InstallSharedPackage()
    {
        var zip = Pick("ZIP (*.zip)|*.zip");
        if (string.IsNullOrEmpty(zip)) return;
        Run(() =>
        {
            var hash = Fs.Hash(zip);
            if (!Confirm(L("安装共享组件？仅选择可信压缩包。启动补丁可执行代码，会随每个整合包加载。翻译和补丁不会随整合包切换而卸载。已有不同文件不会覆盖。\n", "Install shared components? Only use trusted archives. Startup patches can run code in every playset. Patches and translations persist across switches. Different existing files will not be overwritten.\n") + zip)) return;
            M.InstallShared(zip, hash);
        }, L("共享文件检查完成，请查看日志", "Shared files checked. See logs."));
    }

    private void SafetyOnAdopt()
    {
        _safetySettingsNotice = null;
        try
        {
            if (!_safetyAckChecked)
            {
                _safetySettingsNotice = L("还不能开始管理：请先勾选“我已核对游戏文件夹、存档文件夹和现有模组/设置情况”。", "Confirm the folder review first.");
                SafetyRefreshSettingsPage();
                return;
            }
            string game = (_safetyGamePath ?? M.S.Game ?? "").Trim();
            string saves = (_safetySavesPath ?? M.S.Saves ?? "").Trim();
            string profile = (_safetyProfileName ?? L("默认配置", "Default")).Trim();
            bool forceCopy = _safetyForceCopyDraft ?? M.S.ForceCopy;
            if (M.S.Managed)
                throw new InvalidOperationException(L("已经在管理游戏中，不能重复开始管理。", "Already managed."));
            if (game.Length == 0)
                throw new InvalidOperationException(L("还不能开始管理：请先填写或选择包含 Darkwood.exe 的游戏文件夹。", "Select the folder containing Darkwood.exe."));
            if (saves.Length == 0)
                throw new InvalidOperationException(L("还不能开始管理：请先填写或选择存档文件夹；默认位置也需要你核对。", "Select a save folder."));
            if (profile.Length == 0)
                throw new InvalidOperationException(L("还不能开始管理：整合包名称不能为空。", "Enter a playset name."));
            if (!Path.IsPathFullyQualified(game))
                throw new InvalidOperationException(L("还不能开始管理：游戏文件夹需要填写完整路径：", "Use an absolute game path: ") + game);
            if (!Path.IsPathFullyQualified(saves))
                throw new InvalidOperationException(L("还不能开始管理：存档文件夹需要填写完整路径：", "Use an absolute save path: ") + saves);
            if (!Directory.Exists(game))
                throw new InvalidOperationException(L("还不能开始管理：游戏文件夹不存在：", "Game folder missing: ") + game);
            string exe = Path.Combine(game, "Darkwood.exe");
            if (!File.Exists(exe))
                throw new InvalidOperationException(L("还不能开始管理：这个游戏文件夹里没有 Darkwood.exe，请选择包含 Darkwood.exe 的那个文件夹：", "Darkwood.exe missing: ") + exe);
            string bep = Path.Combine(game, "BepInEx");
            string loader = Manager.LoaderPlan(game);
            Fs.Name(profile);

            string pluginsState = SafetyDirStateText(Path.Combine(bep, "plugins"));
            string configState = SafetyDirStateText(Path.Combine(bep, "config"));
            string savesState = SafetySavesProbeText(saves);
            string confirmText = L("开始管理 Darkwood？\n\n", "Start managing Darkwood?\n\n") + loader + "\n" +
                L("游戏文件夹：", "Game: ") + game + "\n" +
                L("游戏文件夹检查：", "Game check: ") + SafetyGameProbeText(game) + "\n" +
                L("现有模组文件：", "Current mod files: ") + pluginsState + "\n" +
                L("现有设置文件：", "Current config files: ") + configState + "\n" +
                L("存档文件夹（请核对）：", "Verify save folder: ") + saves + "\n" +
                L("存档文件夹情况：", "Save status: ") + savesState + "\n" +
                L("保存方式：", "Storage: ") + (forceCopy ? L("复制方式（不创建链接）", "Copy files") : L("链接方式（磁盘支持时用链接，否则自动复制）", "Links (copy if unsupported)")) + "\n" +
                L("整合包名称：", "Playset: ") + profile + "\n\n" +
                L("会先备份并原样保留你现有的模组和设置，不会删除原模组；随后开始管理。请先完全退出 Darkwood。\n\n", "DMM backs up and keeps existing mods and settings. Exit Darkwood first.\n\n") +
                L("确认现在开始管理吗？", "Start now?");
            if (!Confirm(confirmText)) return;

            Run(() =>
            {
                M.Configure(game, saves, forceCopy);
                M.EnsureRuntime();
                M.Adopt(profile);
                _safetyGamePath = null;
                _safetySavesPath = null;
                _safetyProfileName = null;
                _safetyForceCopyDraft = null;
                _safetyAckChecked = false;
                _safetyProbeNote = null;
            }, L("已开始管理游戏，现有模组已备份并保留", "Management started. Existing mods backed up."));
        }
        catch (Exception ex)
        {
            _safetySettingsNotice = SafetyErrorText(L("开始管理", "Start managing"), ex);
            SafetyRefreshSettingsPage();
        }
    }

    private void SafetyOnConfigureOnly()
    {
        _safetySettingsNotice = null;
        try
        {
            if (M.S.Managed)
                throw new InvalidOperationException(L("已经在管理游戏，不需要只保存文件夹设置。", "Already managed."));
            string game = (_safetyGamePath ?? M.S.Game ?? "").Trim();
            string saves = (_safetySavesPath ?? M.S.Saves ?? "").Trim();
            bool forceCopy = _safetyForceCopyDraft ?? M.S.ForceCopy;
            if (game.Length == 0)
                throw new InvalidOperationException(L("保存失败：请先填写或选择包含 Darkwood.exe 的游戏文件夹。", "Select the folder containing Darkwood.exe."));
            if (saves.Length == 0)
                throw new InvalidOperationException(L("保存失败：请先填写或选择存档文件夹；默认位置也需要你核对。", "Choose the save folder."));
            if (!Path.IsPathFullyQualified(game))
                throw new InvalidOperationException(L("保存失败：游戏文件夹需要填写完整路径：", "Use an absolute game path: ") + game);
            if (!Path.IsPathFullyQualified(saves))
                throw new InvalidOperationException(L("保存失败：存档文件夹需要填写完整路径：", "Use an absolute save path: ") + saves);
            if (!Directory.Exists(game))
                throw new InvalidOperationException(L("保存失败：游戏文件夹不存在：", "Game folder missing: ") + game);
            string exe = Path.Combine(game, "Darkwood.exe");
            if (!File.Exists(exe))
                throw new InvalidOperationException(L("保存失败：这个游戏文件夹里没有 Darkwood.exe，请选择包含 Darkwood.exe 的那个文件夹：", "Darkwood.exe missing: ") + exe);

            string confirmText = L("只保存文件夹设置（稍后再开始管理）？\n\n", "Save paths only?\n\n") +
                L("游戏文件夹：", "Game: ") + game + "\n" +
                L("游戏文件夹检查：", "Game check: ") + SafetyGameProbeText(game) + "\n" +
                L("存档文件夹（请核对）：", "Verify save folder: ") + saves + "\n" +
                L("存档文件夹情况：", "Save status: ") + SafetySavesProbeText(saves) + "\n" +
                L("保存方式：", "Storage: ") + (forceCopy ? L("复制方式（不创建链接）", "Copy files") : L("链接方式（磁盘支持时用链接，否则自动复制）", "Links (copy if unsupported)")) + "\n\n" +
                L("这步只保存设置，不会开始管理、不会改动游戏或存档；之后可以先修复游戏组件，再回来开始管理。\n\n确认保存吗？", "This saves settings without managing or changing game files.");
            if (!Confirm(confirmText)) return;
            Run(() => M.Configure(game, saves, forceCopy), L("文件夹设置已保存（还没开始管理）", "Folders saved. Management has not started."));
        }
        catch (Exception ex)
        {
            _safetySettingsNotice = SafetyErrorText(L("只保存文件夹设置", "Save paths only"), ex);
            SafetyRefreshSettingsPage();
        }
    }

    private void SafetyOnApplyMode()
    {
        _safetySettingsNotice = null;
        try
        {
            if (!M.S.Managed)
                throw new InvalidOperationException(L("还不能切换保存方式：游戏还没开始管理，请在“开始管理”时选择。", "Start managing the game first."));
            bool forceCopy = _safetyForceCopyDraft ?? M.S.ForceCopy;
            if (forceCopy == M.S.ForceCopy)
            {
                _safetySettingsNotice = L("保存方式没有变化：当前已经是", "Already using ") + (forceCopy ? L("复制方式", "Copy") : L("链接方式", "Link")) + L("，没有执行切换。", ". No change.");
                SafetyRefreshSettingsPage();
                return;
            }
            string confirmText = L("切换保存方式？\n\n", "Change storage mode?\n\n") +
                L("从", "From ") + (M.S.ForceCopy ? L("复制方式", "Copy") : L("链接方式", "Link")) + L("改为", " to ") + (forceCopy ? L("复制方式", "Copy") : L("链接方式", "Link")) + "\n" +
                L("游戏文件夹：", "Game: ") + (M.S.Game ?? "") + "\n" +
                L("存档文件夹：", "Save folder: ") + (M.S.Saves ?? "") + "\n" +
                L("当前整合包：", "Active playset: ") + (M.S.Active ?? "") + "\n\n" +
                L("会重新生成当前整合包的链接或副本，并先备份存档；游戏运行时不能切换，中途失败会尝试恢复到操作前。\n\n确认切换吗？", "DMM will back up saves and rebuild links or copies. Exit the game first. Continue?");
            if (!Confirm(confirmText)) return;
            string game = M.S.Game ?? "";
            string saves = M.S.Saves ?? "";
            Run(() =>
            {
                M.Configure(game, saves, forceCopy);
                _safetyForceCopyDraft = null;
            }, L("保存方式已切换", "Storage mode changed"));
        }
        catch (Exception ex)
        {
            _safetySettingsNotice = SafetyErrorText(L("切换保存方式", "Change storage mode"), ex);
            SafetyRefreshSettingsPage();
        }
    }

    private void SafetyOnRepairLinks()
    {
        _safetySettingsNotice = null;
        try
        {
            if (!M.S.Managed)
                throw new InvalidOperationException(L("还不能修复：游戏还没开始管理。", "Start managing the game first."));
            string confirmText = L("修复游戏里的模组文件夹？\n\n", "Repair mod folders?\n\n") +
                L("游戏文件夹：", "Game: ") + (M.S.Game ?? "") + "\n" +
                L("当前整合包：", "Active playset: ") + (M.S.Active ?? "") + "\n" +
                L("保存方式：", "Storage: ") + SafetyModeLabel(M.S) + "\n\n" +
                L("只重建缺失的、由管理器创建的模组和设置文件夹，或把内容与当前整合包完全一致的文件夹转为链接；不认识的或被改过的文件夹会被拒绝，不会覆盖未知内容。修复前会先备份存档，中途失败会尝试恢复；游戏运行时不能修复。\n\n确认修复吗？", "DMM rebuilds missing managed folders or links identical folders. Unknown or modified folders are rejected. Saves are backed up first. Recovery is attempted on failure. Exit the game first.\n\nRepair now?");
            if (!Confirm(confirmText)) return;
            Run(() => M.RepairLinks(), L("模组文件夹已修复", "Folders repaired"));
        }
        catch (Exception ex)
        {
            _safetySettingsNotice = SafetyErrorText(L("修复模组文件夹", "Repair mod folders"), ex);
            SafetyRefreshSettingsPage();
        }
    }

    private void SafetyOnRecover()
    {
        _safetySettingsNotice = null;
        try
        {
            string confirmText = L("恢复中断的操作？\n\n将检查并恢复上次没有完成的整合包切换或存档恢复；无法安全恢复时会停下并说明原因，不会删除未知数据；游戏运行时不能操作。\n\n确认继续吗？", "Recover interrupted operations? DMM will check and restore unfinished changes. Exit Darkwood first.");
            if (!Confirm(confirmText)) return;
            Run(() => M.Recover(), L("中断操作的恢复检查已完成", "Recovery check complete"));
        }
        catch (Exception ex)
        {
            _safetySettingsNotice = SafetyErrorText(L("恢复中断的操作", "Recover interrupted operations"), ex);
            SafetyRefreshSettingsPage();
        }
    }

    private void SafetyOnRepairBaseline()
    {
        _safetySettingsNotice = null;
        try
        {
            string root = (_safetyTrustedRoot ?? "").Trim();
            if (root.Length == 0)
                throw new InvalidOperationException(L("还不能修复：请先选择或填写可信的 BepInEx 文件夹。", "Select a trusted BepInEx folder."));
            if (!SafetyConfigured(M.S))
                throw new InvalidOperationException(L("还不能修复：请先保存游戏文件夹和存档文件夹设置。", "Save both paths first."));
            if (!Path.IsPathFullyQualified(root))
                throw new InvalidOperationException(L("还不能修复：可信的 BepInEx 文件夹需要填写完整路径：", "Use an absolute BepInEx path: ") + root);
            string probe = SafetyTrustedProbeText(root);
            _safetyBaselineProbe = probe;
            string confirmText = L("修复游戏运行组件（BepInEx）？\n\n", "Repair BepInEx?\n\n") +
                L("游戏文件夹：", "Game: ") + (M.S.Game ?? "") + "\n" +
                L("可信的 BepInEx 文件夹（由你确认）：", "Trusted BepInEx folder: ") + root + "\n" +
                L("文件夹检查：\n", "Folder check:\n") + probe + "\n\n" +
                L("修复只会替换 winhttp.dll、doorstop_config.ini 和 BepInEx/core：会先备份存档，并把旧组件备份到管理器里，不会动你的模组和设置文件夹；游戏运行时不能修复。请确认这个文件夹来自你信任的 BepInEx 5。\n\n确认修复吗？", "Only winhttp.dll, doorstop_config.ini and BepInEx/core will be replaced. Saves and old components are backed up. Mods and config are kept. Exit the game and verify the BepInEx 5 source.\n\nRepair now?");
            if (!Confirm(confirmText)) return;
            Run(() => M.RepairBase(root), L("游戏运行组件已修复", "Loader repaired"));
        }
        catch (Exception ex)
        {
            _safetySettingsNotice = SafetyErrorText(L("修复游戏运行组件", "Repair loader"), ex);
            SafetyRefreshSettingsPage();
        }
    }

    private void SafetyOnPickPeer()
    {
        _safetySettingsNotice = null;
        try
        {
            string? file = Pick(L("校验文件 (*.json)|*.json|所有文件 (*.*)|*.*", "Manifest (*.json)|*.json|All files (*.*)|*.*"));
            if (!string.IsNullOrWhiteSpace(file))
            {
                _safetyPeerLock = file;
                SafetyRefreshSettingsPage();
            }
        }
        catch (Exception ex)
        {
            _safetySettingsNotice = SafetyErrorText(L("选择对方的校验文件", "Select peer manifest"), ex);
            SafetyRefreshSettingsPage();
        }
    }

    private void SafetyOnApplyNetwork()
    {
        _safetySettingsNotice = null;
        try
        {
            if (!M.S.Managed)
                throw new InvalidOperationException(L("还不能设置联机：请先开始管理游戏（需要当前整合包和校验文件）。", "Start managing the game first."));
            bool multiplayer = _safetyMultiplayerDraft ?? M.S.Multiplayer;
            string peer = (_safetyPeerLock ?? M.S.PeerLock ?? "").Trim();
            if (multiplayer && peer.Length == 0)
                throw new InvalidOperationException(L("联机设置没有保存：开启联机需要先选择或填写对方的校验文件。", "Select a peer manifest."));
            if (multiplayer && !Path.IsPathFullyQualified(peer))
                throw new InvalidOperationException(L("联机设置没有保存：对方的校验文件需要填写完整路径：", "Use an absolute manifest path: ") + peer);
            string confirmText = multiplayer
                ? L("开启联机？\n\n对方校验文件：", "Enable multiplayer?\n\nPeer manifest: ") + peer + L("\n当前整合包：", "\nActive playset: ") + (M.S.Active ?? "") + L("\n\n管理器会检查这个文件存在，并且内容和当前整合包的校验文件完全一致，否则不能开启；启动前还会再核对一次。\n\n确认保存联机设置吗？", "\n\nManifests must match now and at launch. Save multiplayer settings?")
                : L("关闭联机？\n\n对方校验文件（可留空）：", "Disable multiplayer?\n\nOptional peer manifest: ") + (peer.Length > 0 ? peer : L("（空）", "(empty)")) + L("\n\n确认保存联机设置吗？", "\n\nSave multiplayer settings?");
            if (!Confirm(confirmText)) return;
            Run(() =>
            {
                M.SetNetwork(multiplayer, peer);
                _safetyMultiplayerDraft = null;
                _safetyPeerLock = null;
            }, L("联机设置已更新", "Multiplayer settings updated"));
        }
        catch (Exception ex)
        {
            _safetySettingsNotice = SafetyErrorText(L("保存联机设置", "Save multiplayer settings"), ex);
            SafetyRefreshSettingsPage();
        }
    }

    private void SafetyOnSnapshotNow()
    {
        _safetySavesNotice = null;
        try
        {
            if (string.IsNullOrWhiteSpace(M.S.Saves))
                throw new InvalidOperationException(L("还没有设置存档文件夹，无法备份。请先到“设置”完成首次设置。", "Choose a save folder in Settings first."));
            Run(() => M.SnapshotNow(), L("已备份当前存档", "Saves backed up"));
        }
        catch (Exception ex)
        {
            _safetySavesNotice = SafetyErrorText(L("备份存档", "Back up saves"), ex);
            SafetyRefreshSavesPage();
        }
    }

    private void SafetyOnRestoreSave(string id)
    {
        _safetySavesNotice = null;
        try
        {
            if (string.IsNullOrWhiteSpace(M.S.Saves))
                throw new InvalidOperationException(L("还没有设置存档文件夹，无法恢复存档备份。", "Select a save folder before restoring."));
            string detail = L("备份 ID：", "Backup ID: ") + id;
            try
            {
                List<Snapshot> list = Vault.List(M.L);
                if (list != null)
                {
                    Snapshot? found = list.FirstOrDefault(x => x != null && string.Equals(x.Id, id, StringComparison.Ordinal));
                    if (found != null)
                    {
                        detail = L("备份时间：", "Backup time: ") + SafetyFormatLocalTime(found.CreatedUtc) +
                            L("\n文件数量：", "\nFiles: ") + found.Count.ToString(CultureInfo.InvariantCulture) +
                            L("\n大小：", "\nSize: ") + SafetyFormatBytes(found.Bytes) +
                            L("\n原因：", "\nReason: ") + (string.IsNullOrWhiteSpace(found.Reason) ? L("（未记录原因）", "(no reason recorded)") : Diagnostic(found.Reason)) +
                            L("\n备份 ID：", "\nBackup ID: ") + (found.Id ?? id);
                    }
                }
            }
            catch
            {
                // 细节读取失败时仍使用 ID 作为确认信息，恢复操作自身会再次完整校验快照。
            }
            string confirmText = L("恢复这个存档备份？\n\n", "Restore this backup?\n\n") +
                detail + "\n" +
                L("目标存档文件夹：", "Destination: ") + (M.S.Saves ?? "") + "\n\n" +
                L("恢复前会先备份你当前的存档，然后用这个备份里的全部内容替换存档文件夹，并逐个文件核对。空备份不能覆盖已有存档；游戏运行时不能恢复；中途失败会尝试恢复到操作前。\n\n确认恢复吗？", "Current saves will be backed up. DMM then replaces the entire save folder and verifies each file. Empty backups cannot overwrite saves. Exit the game first. DMM will attempt rollback on failure.\n\nRestore now?");
            if (!Confirm(confirmText)) return;
            Run(() => M.RestoreSave(id), L("已恢复存档备份", "Backup restored"));
        }
        catch (Exception ex)
        {
            _safetySavesNotice = SafetyErrorText(L("恢复存档备份 ", "Restore saves ") + id, ex);
            SafetyRefreshSavesPage();
        }
    }

    // -----------------------------------------------------------------
    // 只读探测与文案辅助（不写任何文件，不抛给 UI 线程）
    // -----------------------------------------------------------------

    private static string SafetyErrorText(string action, Exception ex)
    {
        string text = "【" + action + "】" + ex.GetType().Name + "：" + ex.Message;
        if (ex.InnerException != null)
            text += L("（内部原因：", " (internal reason: ") + ex.InnerException.GetType().Name + "：" + ex.InnerException.Message + "）";
        return text;
    }

    private static bool SafetyConfigured(Settings s)
    {
        return !string.IsNullOrWhiteSpace(s.Game) && !string.IsNullOrWhiteSpace(s.Saves);
    }

    private static bool SafetyLevelIs(string? level, string expected)
    {
        return string.Equals(level ?? "", expected, StringComparison.OrdinalIgnoreCase);
    }

    private static int SafetyLevelRank(string level)
    {
        if (SafetyLevelIs(level, "error")) return 0;
        if (SafetyLevelIs(level, "warning")) return 1;
        if (SafetyLevelIs(level, "ok")) return 2;
        return 3;
    }

    private static string SafetyLevelLabel(string level)
    {
        if (SafetyLevelIs(level, "error")) return L("有问题", "Error");
        if (SafetyLevelIs(level, "warning")) return L("要留意", "Warning");
        if (SafetyLevelIs(level, "ok")) return L("正常", "OK");
        return string.IsNullOrWhiteSpace(level) ? L("未知", "Unknown") : level;
    }

    private static string SafetyLevelColor(string level)
    {
        if (SafetyLevelIs(level, "error")) return "#E06C75";
        if (SafetyLevelIs(level, "warning")) return "#E5C07B";
        if (SafetyLevelIs(level, "ok")) return "#98C379";
        return "#A9AFB8";
    }

    private static string SafetyLevelSoft(string level)
    {
        if (SafetyLevelIs(level, "error")) return "#3A1F22";
        if (SafetyLevelIs(level, "warning")) return "#3A3320";
        if (SafetyLevelIs(level, "ok")) return "#1F3324";
        return "#2A2C30";
    }

    private static string SafetyModeLabel(Settings s)
    {
        if (!s.Managed) return L("还没开始管理（只保存了文件夹设置）", "Paths saved, not managed");
        if (string.Equals(s.Mode ?? "", "copy", StringComparison.OrdinalIgnoreCase)) return L("复制方式", "Copy");
        if (string.Equals(s.Mode ?? "", "link", StringComparison.OrdinalIgnoreCase)) return L("链接方式", "Link");
        return s.ForceCopy ? L("复制方式（还未生效）", "Copy (pending)") : L("链接方式（磁盘支持时生效）", "Link if supported");
    }

    private static string SafetyFormatBytes(long bytes)
    {
        if (bytes < 0) return bytes.ToString(CultureInfo.InvariantCulture) + " B";
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double value = bytes;
        int index = 0;
        while (value >= 1024d && index < units.Length - 1)
        {
            value /= 1024d;
            index++;
        }
        if (index == 0) return bytes.ToString(CultureInfo.InvariantCulture) + " " + units[index];
        return value.ToString("0.##", CultureInfo.InvariantCulture) + " " + units[index];
    }

    private static string SafetyFormatLocalTime(DateTime value)
    {
        DateTime local;
        if (value.Kind == DateTimeKind.Utc) local = value.ToLocalTime();
        else if (value.Kind == DateTimeKind.Unspecified) local = DateTime.SpecifyKind(value, DateTimeKind.Utc).ToLocalTime();
        else local = value;
        return local.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
    }

    private static string SafetyFormatUtcTime(DateTime value)
    {
        DateTime utc = value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : value;
        if (utc.Kind == DateTimeKind.Unspecified) utc = DateTime.SpecifyKind(utc, DateTimeKind.Utc);
        return utc.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);
    }

    private static string SafetyGameProbeText(string? game)
    {
        if (string.IsNullOrWhiteSpace(game)) return L("游戏文件夹未填写。", "No game path.");
        string g = game!.Trim();
        try
        {
            if (!Path.IsPathFullyQualified(g)) return L("不是完整路径：", "Not an absolute path: ") + g;
            string full = Path.GetFullPath(g);
            Fs.Guard(full);
            if (!Directory.Exists(full)) return L("文件夹不存在：", "Missing folder: ") + full;
            string exe = Path.Combine(full, "Darkwood.exe");
            string bep = Path.Combine(full, "BepInEx");
            return "Darkwood.exe：" + (File.Exists(exe) ? L("已找到", "Found") : L("没有找到", "Missing")) +
                L("；BepInEx 文件夹：", " · BepInEx: ") + (Directory.Exists(bep) ? L("存在", "Present") : L("未发现（纯净游戏确认开始管理时会安装）", "Missing (installed during clean setup)"));
        }
        catch (Exception ex)
        {
            return SafetyErrorText(L("检查游戏文件夹 ", "Check game path ") + g, ex);
        }
    }

    private static string SafetyDirStateText(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return L("未填写路径。", "Path missing.");
        string raw = path!.Trim();
        try
        {
            if (!Path.IsPathFullyQualified(raw)) return L("不是完整路径：", "Not an absolute path: ") + raw;
            string full;
            try { full = Path.GetFullPath(raw); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return SafetyErrorText(L("整理文件夹路径 ", "Normalize path ") + raw, ex);
            }
            string? linkTarget = null;
            try { linkTarget = Links.Target(full); }
            catch (Exception ex)
            {
                return L("无法识别这个路径（可能是特殊链接或无法访问）：", "Unrecognized or inaccessible path: ") + full + "；" + SafetyErrorText(L("检查链接去向", "Check link target"), ex);
            }
            if (linkTarget != null)
                return L("这是链接，指向 ", "Link to ") + linkTarget + L("（首次管理只接受普通文件夹）", " (first setup requires a regular folder)");
            Fs.Guard(full);
            if (Directory.Exists(full))
            {
                string[] files = Fs.Files(full);
                long bytes = 0;
                foreach (string file in files)
                {
                    try
                    {
                        FileInfo fi = new FileInfo(file);
                        if (fi.Exists) bytes += fi.Length;
                    }
                    catch
                    {
                        // 单文件大小读取失败不影响数量统计。
                    }
                }
                var samples = new List<string>();
                try
                {
                    foreach (string entry in Directory.GetFileSystemEntries(full))
                    {
                        if (samples.Count >= 4) break;
                        samples.Add(Path.GetFileName(entry));
                    }
                }
                catch
                {
                    // 示例条目读取失败不影响主要统计。
                }
                string text = L("普通文件夹，共 ", "Folder: ") + files.Length.ToString(CultureInfo.InvariantCulture) + L(" 个文件，大小 ", " files, ") +
                    SafetyFormatBytes(bytes);
                if (samples.Count > 0)
                    text += L("；里面能看到：", " · Contents: ") + string.Join("、", samples.ToArray()) + (samples.Count >= 4 ? "…" : "");
                return text;
            }
            if (Fs.Exists(full) || File.Exists(full))
                return L("不是文件夹（可能是一个文件或异常条目）：", "Not a folder: ") + full;
            return L("不存在（首次管理时会按空文件夹处理）", "Missing (treated as empty at setup)");
        }
        catch (Exception ex)
        {
            return SafetyErrorText(L("检查文件夹情况 ", "Inspect folder ") + raw, ex);
        }
    }

    private static string SafetySavesProbeText(string? saves)
    {
        if (string.IsNullOrWhiteSpace(saves)) return L("还没填写存档文件夹。", "No save folder.");
        string raw = saves!.Trim();
        try
        {
            if (!Path.IsPathFullyQualified(raw)) return L("不是完整路径：", "Not an absolute path: ") + raw;
            string full;
            try { full = Path.GetFullPath(raw); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return SafetyErrorText(L("整理存档路径 ", "Normalize save path ") + raw, ex);
            }
            Fs.Guard(full);
            if (Directory.Exists(full))
            {
                string[] files = Fs.Files(full);
                long bytes = 0;
                foreach (string file in files)
                {
                    try
                    {
                        FileInfo fi = new FileInfo(file);
                        if (fi.Exists) bytes += fi.Length;
                    }
                    catch
                    {
                        // 单文件大小读取失败不影响汇总。
                    }
                }
                string leaf = "";
                try { leaf = Path.GetFileName(full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)); } catch { leaf = ""; }
                string text = L("现有 ", "Current: ") + files.Length.ToString(CultureInfo.InvariantCulture) + L(" 个文件，大小 ", " files, ") +
                    SafetyFormatBytes(bytes) + "：" + full;
                if (string.Equals(leaf, "DARKWOOD", StringComparison.OrdinalIgnoreCase))
                    text += L("；注意：这看起来是上一级文件夹（可能包含旧备份），请选择里面的 1_4Save 文件夹。", " · Warning: this may be the parent folder. Verify 1_4Save.");
                return text;
            }
            if (Fs.Exists(full) || File.Exists(full))
                return L("路径被文件占用了，不能作为存档文件夹：", "File occupies save path: ") + full;
            return L("尚不存在：", "Missing: ") + full + L("（不会擅自创建；空备份不会覆盖现有存档）", " (will not be created. Empty backups cannot overwrite saves.)");
        }
        catch (Exception ex)
        {
            return SafetyErrorText(L("检查存档文件夹 ", "Inspect save folder ") + raw, ex);
        }
    }

    private static string SafetyTrustedProbeText(string? trustedRoot)
    {
        if (string.IsNullOrWhiteSpace(trustedRoot)) return L("还没选择可信的 BepInEx 文件夹。", "Choose a trusted BepInEx folder.");
        string raw = trustedRoot!.Trim();
        try
        {
            if (!Path.IsPathFullyQualified(raw)) return L("可信的 BepInEx 文件夹需要填写完整路径：", "Use an absolute BepInEx path.") + raw;
            string full;
            try { full = Path.GetFullPath(raw); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return SafetyErrorText(L("整理可信的 BepInEx 文件夹路径 ", "Normalize BepInEx path ") + raw, ex);
            }
            Fs.Guard(full);
            if (!Directory.Exists(full)) return L("可信的 BepInEx 文件夹不存在：", "Missing BepInEx folder: ") + full;
            string winhttp = Path.Combine(full, "winhttp.dll");
            string doorstop = Path.Combine(full, "doorstop_config.ini");
            string core = Path.Combine(full, "BepInEx", "core");
            string coreText;
            if (Directory.Exists(core))
            {
                try
                {
                    string[] coreFiles = Fs.Files(core);
                    coreText = L("存在（", "Present (") + coreFiles.Length.ToString(CultureInfo.InvariantCulture) + L(" 个文件）", " files)");
                }
                catch (Exception ex)
                {
                    coreText = L("存在但无法读取：", "Cannot read: ") + SafetyErrorText(L("枚举 BepInEx/core", "List BepInEx/core"), ex);
                }
            }
            else
            {
                coreText = L("缺失", "Missing");
            }
            string bepDll = Path.Combine(core, "BepInEx.dll");
            string preloader = Path.Combine(core, "BepInEx.Preloader.dll");
            string harmony = Path.Combine(core, "0Harmony.dll");
            return L("文件夹：", "Folder: ") + full +
                "\nwinhttp.dll：" + (File.Exists(winhttp) ? L("存在", "Present") : L("缺失", "Missing")) +
                "\ndoorstop_config.ini：" + (File.Exists(doorstop) ? L("存在", "Present") : L("缺失", "Missing")) +
                "\nBepInEx/core：" + coreText +
                L("\n关键文件：BepInEx.dll=", "\nRequired: BepInEx.dll=") + (File.Exists(bepDll) ? L("存在", "Present") : L("缺失", "Missing")) +
                "，BepInEx.Preloader.dll=" + (File.Exists(preloader) ? L("存在", "Present") : L("缺失", "Missing")) +
                "，0Harmony.dll=" + (File.Exists(harmony) ? L("存在", "Present") : L("缺失", "Missing"));
        }
        catch (Exception ex)
        {
            return SafetyErrorText(L("检查可信的 BepInEx 文件夹 ", "Inspect BepInEx ") + raw, ex);
        }
    }

    private static string SafetyPluginWriteRiskText(List<Finding> findings, Settings s)
    {
        var suspicious = new List<string>();
        foreach (Finding f in findings)
        {
            if (f is null) continue;
            string level = f.Level ?? "";
            string code = f.Code ?? "";
            if (!SafetyLevelIs(level, "error") && !SafetyLevelIs(level, "warning")) continue;
            if (string.Equals(code, "unknown-file", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(code, "extra-dll", StringComparison.OrdinalIgnoreCase))
            {
                suspicious.Add((string.Equals(code, "extra-dll", StringComparison.OrdinalIgnoreCase) ? L("额外程序文件", "Extra executables") : L("未登记文件", "Unregistered files")) + "：" + Diagnostic(f.Message));
            }
        }
        bool copyMode = s.ForceCopy || string.Equals(s.Mode ?? "", "copy", StringComparison.OrdinalIgnoreCase);
        string modeNote;
        if (!s.Managed)
        {
            modeNote = L("游戏还没开始管理，暂时无法检查模组文件夹；模组运行时可能向游戏目录写入文件。", "Start managing Darkwood to check mod folders.");
        }
        else if (copyMode)
        {
            modeNote = L("当前是复制方式：游戏里的模组文件夹是当前整合包的副本。退出游戏同步时，管理器会备份新增数据，并把新增的程序文件单独隔离，不会自动并入可信模组；游戏根目录里的写入不会被跟踪。", "Copy mode: the game uses a copy of the active playset.");
        }
        else
        {
            modeNote = L("当前是链接方式：游戏里的模组文件夹直接指向当前整合包，模组写入会直接改动当前整合包内容；发现未登记的新增文件会提醒。游戏根目录里的写入不会被跟踪。", "Link mode: the game uses the active playset directly.");
        }
        if (suspicious.Count > 0)
        {
            return L("检测到模组文件夹里多了未登记的文件或额外程序（", "Unregistered files or extra executables found (") + suspicious.Count.ToString(CultureInfo.InvariantCulture) +
                L(" 项）：", "): ") + string.Join("；", suspicious.ToArray()) + "。" + modeNote +
                L(" 请先确认来源，再决定清理或重新导入，不要直接忽略；管理器无法阻止模组自己写文件。", " Verify their source before removing or importing them.");
        }
        return L("没有在模组文件夹里发现未登记的文件或额外程序。", "No extra files detected.") + modeNote + L(" 管理器无法阻止模组自己写文件，请谨慎使用会写入游戏目录的模组。", " DMM cannot prevent mods from writing files.");
    }

    private string SafetySteamLossText(Settings s, out bool severe)
    {
        severe = false;
        string game = (s.Game ?? "").Trim();
        if (game.Length == 0)
            return L("还没有设置游戏文件夹，无法检查游戏运行组件是否被 Steam 校验或游戏更新清除。请先在“设置”里填写游戏文件夹，再回来体检。", "Set the game folder first.");
        List<Finding> baseline;
        try
        {
            List<Finding> loaded = Doctor.Baseline(game);
            baseline = loaded ?? new List<Finding>();
        }
        catch (Exception ex)
        {
            return SafetyErrorText(L("检查游戏运行组件", "Check loader"), ex);
        }
        var critical = new List<string>();
        var other = new List<string>();
        foreach (Finding f in baseline)
        {
            if (f is null) continue;
            if (!SafetyLevelIs(f.Level ?? "", "error")) continue;
            string code = f.Code ?? "";
            string item = (code.Length > 0 ? code + "：" : "") + Diagnostic(f.Message);
            if (string.Equals(code, "base.winhttp", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(code, "base.doorstop", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(code, "base.bepinex", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(code, "base.bepinex.version", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(code, "base.preloader", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(code, "base.harmony", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(code, "base.doorstop.enabled", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(code, "base.doorstop.target", StringComparison.OrdinalIgnoreCase))
            {
                critical.Add(item);
            }
            else
            {
                other.Add(item);
            }
        }
        if (critical.Count > 0)
        {
            severe = true;
            return L("发现游戏运行组件缺失或被改动：", "Missing or modified loader files: ") + string.Join("；", critical.ToArray()) +
                L("。这通常是 Steam 的“验证游戏文件完整性”或游戏更新清除/覆盖了 winhttp.dll、doorstop_config.ini、BepInEx/core。请先在“设置”里选择可信的 BepInEx 5 文件夹执行“修复游戏组件”，修好前不要启动游戏。", ". Steam verification can remove these files. Repair in Settings.");
        }
        if (other.Count > 0)
        {
            return L("检查发现错误：", "Check failed: ") + string.Join("；", other.ToArray()) +
                L("。请确认游戏文件夹和 BepInEx 是否正常；Steam 校验或游戏更新可能已经改动了游戏文件。", ". Check the game folder and BepInEx.");
        }
        return L("游戏运行组件目前完整。注意：在 Steam 里执行“验证游戏文件完整性”或游戏更新，仍可能移除或覆盖 winhttp.dll、doorstop_config.ini 和 BepInEx/core，导致模组失效；每次校验后请回来复查，若丢失请用可信的 BepInEx 5 文件夹修复。", "Loader intact. Steam verification may remove loader files.");
    }

    private static string SafetyReadLogTail(string path, int maxLines, int maxBytes, out string info)
    {
        info = "";
        if (string.IsNullOrWhiteSpace(path))
        {
            info = L("日志路径为空。", "No log path.");
            return "";
        }
        if (maxLines <= 0) maxLines = 1;
        if (maxBytes <= 0) maxBytes = 4096;
        try
        {
            string full = Path.GetFullPath(path);
            Fs.Guard(full);
            if (Directory.Exists(full))
            {
                info = L("日志路径是目录：", "Log path is a folder: ") + full;
                return "";
            }
            if (!File.Exists(full))
            {
                if (Fs.Exists(full))
                {
                    info = L("日志路径异常（存在但不是普通文件）：", "Invalid log path: ") + full;
                    return "";
                }
                info = L("日志文件尚不存在：", "No log file yet: ") + full;
                return L("（暂无日志文件）", "(no log)");
            }
            long total;
            string text;
            bool truncated;
            DateTime lastWrite;
            using (FileStream stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                total = stream.Length;
                long start = Math.Max(0L, total - maxBytes);
                truncated = start > 0;
                stream.Seek(start, SeekOrigin.Begin);
                int want = (int)Math.Min(total - start, (long)maxBytes);
                byte[] buffer = new byte[want];
                int read = 0;
                while (read < want)
                {
                    int got = stream.Read(buffer, read, want - read);
                    if (got <= 0) break;
                    read += got;
                }
                text = Encoding.UTF8.GetString(buffer, 0, read);
            }
            lastWrite = File.GetLastWriteTime(full);
            if (truncated)
            {
                int firstBreak = text.IndexOf('\n');
                if (firstBreak >= 0) text = text.Substring(firstBreak + 1);
            }
            text = text.Replace("\r\n", "\n").Replace('\r', '\n');
            string[] allLines = text.Split('\n');
            int from = Math.Max(0, allLines.Length - maxLines);
            var tail = new List<string>();
            for (int i = from; i < allLines.Length; i++) tail.Add(allLines[i]);
            string joined = string.Join("\n", tail.ToArray());
            info = L("大小：", "Size: ") + SafetyFormatBytes(total) + L("；最后修改：", " · Modified: ") +
                lastWrite.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + L("；显示末尾 ", " · Last ") +
                tail.Count.ToString(CultureInfo.InvariantCulture) + L(" 行", " lines") +
                (truncated ? L("（只显示最近 ", "(last ") + SafetyFormatBytes(maxBytes) + L("，更早内容已省略）", " only)") : L("（完整内容）", "(full)")) +
                L("；路径：", " · Path: ") + full;
            return joined.Length > 0 ? joined : L("（日志为空）", "(empty log)");
        }
        catch (Exception ex)
        {
            info = SafetyErrorText(L("读取日志尾部 ", "Read log tail ") + path, ex);
            return "";
        }
    }

    // -----------------------------------------------------------------
    // 设置和诊断页的界面组件
    // -----------------------------------------------------------------

    private static Brush SafetyBrush(string hex)
    {
        try
        {
            object? converted = new BrushConverter().ConvertFromString(hex);
            if (converted is SolidColorBrush brush) return brush;
        }
        catch
        {
            // 颜色解析失败时退回中性深色。
        }
        return new SolidColorBrush(Color.FromRgb(0x2A, 0x2C, 0x30));
    }

    private static Border SafetyGap(double height = 8)
    {
        return new Border { Height = height };
    }

    private static TextBlock SafetyLabel(string? text, double size = 13, string color = "#ECEAE3", bool wrap = true)
    {
        return new TextBlock
        {
            Text = text ?? "",
            FontSize = size,
            Foreground = SafetyBrush(color),
            TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
            Margin = new Thickness(0, 2, 0, 2)
        };
    }

    private static TextBlock SafetyMono(string? text, double size = 12, string color = "#C9D1D9")
    {
        return new TextBlock
        {
            Text = text ?? "",
            FontSize = size,
            FontFamily = new FontFamily("Consolas"),
            Foreground = SafetyBrush(color),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 2, 0, 2)
        };
    }

    private static Border SafetyPanel(UIElement child)
    {
        return new Border
        {
            Background = SafetyBrush("#16171A"),
            BorderBrush = SafetyBrush("#2E3138"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(0, 6, 0, 6),
            Child = child
        };
    }

    private TextBox SafetyInput(string? value, Action<string> onChanged)
    {
        var box = new TextBox
        {
            Text = value ?? "",
            FontSize = 13,
            MinWidth = 320,
            Width = 520,
            Padding = new Thickness(6, 4, 6, 4),
            Background = SafetyBrush("#16171A"),
            Foreground = SafetyBrush("#ECEAE3"),
            BorderBrush = SafetyBrush("#3A3D44"),
            CaretBrush = SafetyBrush("#ECEAE3"),
            Margin = new Thickness(0, 4, 8, 4),
            VerticalAlignment = VerticalAlignment.Center
        };
        box.TextChanged += (_, _) =>
        {
            try { onChanged(box.Text ?? ""); }
            catch
            {
                // 输入回调只保存草稿字段，失败时不打断输入。
            }
        };
        return box;
    }

    private CheckBox SafetyCheck(string label, bool isChecked, Action<bool> onChanged)
    {
        var box = new CheckBox
        {
            Content = label,
            Foreground = SafetyBrush("#ECEAE3"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 4, 12, 4),
            IsChecked = isChecked
        };
        box.Checked += (_, _) =>
        {
            try { onChanged(true); }
            catch { }
        };
        box.Unchecked += (_, _) =>
        {
            try { onChanged(false); }
            catch { }
        };
        return box;
    }

    private Button SafetyBtn(string text, Action click, bool primary = false, bool enabled = true)
    {
        Button button = Btn(text, click, primary);
        if (!enabled)
        {
            button.IsEnabled = false;
            button.Opacity = 0.5;
        }
        return button;
    }

    private Border SafetyBadge(string text, string level)
    {
        string color = SafetyLevelColor(level);
        return new Border
        {
            Background = SafetyBrush(SafetyLevelSoft(level)),
            BorderBrush = SafetyBrush(color),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(7, 2, 7, 2),
            Margin = new Thickness(0, 2, 8, 2),
            VerticalAlignment = VerticalAlignment.Center,
            Child = Txt(text, 12, color)
        };
    }

    private Border SafetyNoticeCard(string text, bool isError)
    {
        string color = isError ? "#E06C75" : "#E5C07B";
        string background = isError ? "#3A1F22" : "#3A3320";
        return new Border
        {
            Background = SafetyBrush(background),
            BorderBrush = SafetyBrush(color),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(12, 8, 12, 8),
            Margin = new Thickness(0, 6, 0, 6),
            Child = SafetyLabel(text, 13, color)
        };
    }

    private Border SafetyRiskCard(string title, string body, bool severe)
    {
        string color = severe ? "#E06C75" : "#E5C07B";
        string background = severe ? "#3A1F22" : "#3A3320";
        return new Border
        {
            Background = SafetyBrush(background),
            BorderBrush = SafetyBrush(color),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(12, 8, 12, 8),
            Margin = new Thickness(0, 6, 0, 6),
            Child = Stack(
                SafetyLabel(title + (severe ? L("（需要先处理）", " (action needed)") : ""), 15, color),
                SafetyLabel(body, 13, "#ECEAE3")
            )
        };
    }
}
