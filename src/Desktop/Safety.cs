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
        nodes.Add(Txt("存档备份", 26));
        nodes.Add(SafetyLabel("安装模组、启动游戏、切换或恢复整合包前都会自动备份存档，也可以在这里手动备份。恢复备份前会先备份当前存档；空备份不会覆盖现有存档。", 13, "#A9AFB8"));
        if (!string.IsNullOrWhiteSpace(_safetySavesNotice))
            nodes.Add(SafetyNoticeCard(_safetySavesNotice!, true));

        Settings s = M.S;
        string savesPath = (s.Saves ?? "").Trim();
        bool configured = savesPath.Length > 0;
        string savesStatus;
        if (!configured)
        {
            savesStatus = "还没有设置存档文件夹。请先到“设置”完成首次设置并开始管理。";
        }
        else
        {
            try
            {
                if (!Path.IsPathFullyQualified(savesPath))
                {
                    savesStatus = "存档文件夹需要填写完整路径（例如 C:\\Users\\...）：" + savesPath;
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
                        savesStatus = "存档文件夹：" + fullSaves + "（现有 " + count.ToString(CultureInfo.InvariantCulture) +
                            " 个文件，共 " + SafetyFormatBytes(bytes) + "）。";
                    }
                    else if (File.Exists(fullSaves) || Fs.Exists(fullSaves))
                    {
                        savesStatus = "这个存档路径被一个文件占用了，暂时不能备份或恢复：" + fullSaves;
                    }
                    else
                    {
                        savesStatus = "存档文件夹目前不存在：" + fullSaves +
                            "（不会擅自创建；空备份不会覆盖现有存档）。";
                    }
                }
            }
            catch (Exception ex)
            {
                savesStatus = SafetyErrorText("检查存档文件夹 " + savesPath, ex);
            }
        }

        var currentNodes = new List<UIElement>
        {
            SafetyLabel("存档位置与备份存放", 16),
            SafetyLabel(savesStatus, 13),
            SafetyLabel("备份保存在：" + M.L.SavesDir, 12, "#8F96A3"),
            Row(
                SafetyBtn("立即备份", SafetyOnSnapshotNow, true, configured),
                SafetyBtn("刷新", SafetyOnRefreshSaves)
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
            listError = SafetyErrorText("读取存档备份列表", ex);
        }

        if (listError != null)
        {
            nodes.Add(SafetyNoticeCard(listError, true));
            return Stack(nodes.ToArray());
        }

        if (snapshots.Count == 0)
        {
            nodes.Add(Card(Stack(
                SafetyLabel("还没有存档备份", 15),
                SafetyLabel("点“立即备份”做第一个备份。", 13, "#A9AFB8")
            )));
            return Stack(nodes.ToArray());
        }

        var rows = new List<UIElement>();
        rows.Add(SafetyLabel("共 " + snapshots.Count.ToString(CultureInfo.InvariantCulture) + " 个备份（新的在前）", 13, "#A9AFB8"));
        foreach (Snapshot snap in snapshots)
        {
            if (snap is null) continue;
            string id = snap.Id ?? "";
            string reason = snap.Reason ?? "";
            string localTime = SafetyFormatLocalTime(snap.CreatedUtc);
            string utcTime = SafetyFormatUtcTime(snap.CreatedUtc);
            string sizeText = SafetyFormatBytes(snap.Bytes);
            string countText = snap.Count.ToString(CultureInfo.InvariantCulture);
            string bytesText = snap.Bytes.ToString(CultureInfo.InvariantCulture);
            string reasonText = reason.Length > 0 ? reason : "（未记录原因）";
            string capturedId = id;
            Button restore = Btn("恢复这个备份", () => SafetyOnRestoreSave(capturedId), false);
            if (!configured)
            {
                restore.IsEnabled = false;
                restore.Opacity = 0.5;
            }
            var cardBody = new List<UIElement>
            {
                Row(
                    SafetyBadge(localTime + "（本地）", "ok"),
                    SafetyLabel(countText + " 个文件", 13),
                    SafetyLabel("大小：" + sizeText, 13),
                    SafetyLabel("原因：" + reasonText, 13)
                ),
                Row(restore)
            };
            Border snapCard = SafetyPanel(Stack(cardBody.ToArray()));
            ToolTipService.SetToolTip(snapCard, "备份 ID：" + id + " · UTC 时间：" + utcTime + " · " + bytesText + " 字节");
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
        nodes.Add(Txt("安全体检与设置", 26));
        nodes.Add(SafetyLabel("在这里填写游戏和存档文件夹、开始管理游戏，也可以修复游戏组件或设置联机。会改动文件的操作都会先检查并备份，游戏运行时不能执行。", 13, "#A9AFB8"));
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
        nodes.Add(Txt("安全体检", 26));
        nodes.Add(SafetyLabel("检查游戏环境、设置、模组文件夹和联机设置。这里只查看，不会改动任何文件；结果按“有问题 / 要留意 / 正常”显示。", 13, "#A9AFB8"));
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
            inspectError = SafetyErrorText("运行安全体检", ex);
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
            SafetyBadge("有问题 " + errors.ToString(CultureInfo.InvariantCulture), "error"),
            SafetyBadge("要留意 " + warnings.ToString(CultureInfo.InvariantCulture), "warning"),
            SafetyBadge("正常 " + oks.ToString(CultureInfo.InvariantCulture), "ok")
        };
        if (others > 0)
            summaryBadges.Add(SafetyBadge("其他 " + others.ToString(CultureInfo.InvariantCulture), "other"));
        summaryBadges.Add(SafetyBtn("重新体检", SafetyOnRefreshDoctor));
        var summaryNodes = new List<UIElement>
        {
            SafetyLabel("检查结果", 16),
            Row(summaryBadges.ToArray()),
            SafetyLabel("有问题＝会影响启动或切换，或文件有异常，需要先处理；要留意＝可能影响使用，建议查看；正常＝检查通过。", 12, "#8F96A3")
        };
        nodes.Add(Card(Stack(summaryNodes.ToArray())));

        bool pluginSevere = ordered.Any(f => SafetyLevelIs(f.Level, "error") &&
            (string.Equals(f.Code ?? "", "extra-dll", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(f.Code ?? "", "unknown-file", StringComparison.OrdinalIgnoreCase)));
        nodes.Add(SafetyRiskCard("模组写入提醒", SafetyPluginWriteRiskText(ordered, M.S), pluginSevere));

        bool steamSevere;
        string steamText = SafetySteamLossText(M.S, out steamSevere);
        nodes.Add(SafetyRiskCard("Steam 校验可能移除游戏组件", steamText, steamSevere));

        var findingRows = new List<UIElement>();
        if (ordered.Count == 0)
        {
            findingRows.Add(SafetyLabel("没有检查结果。", 13, "#A9AFB8"));
        }
        else
        {
            foreach (Finding item in ordered)
            {
                if (item is null) continue;
                string level = item.Level ?? "";
                string code = item.Code ?? "";
                string message = item.Message ?? "";
                var head = new List<UIElement>
                {
                    SafetyBadge(SafetyLevelLabel(level), level)
                };
                TextBlock codeBlock = SafetyLabel(code.Length > 0 ? code : "（无代码）", 12, "#8F96A3", false);
                codeBlock.VerticalAlignment = VerticalAlignment.Center;
                head.Add(codeBlock);
                findingRows.Add(SafetyPanel(Stack(
                    Row(head.ToArray()),
                    SafetyLabel(message.Length > 0 ? message : "（无消息）", 13)
                )));
            }
        }
        var findingNodes = new List<UIElement>
        {
            SafetyLabel("检查结果（共 " + ordered.Count.ToString(CultureInfo.InvariantCulture) + " 项，先看有问题的）", 16)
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
            SafetyLabel("最近的运行日志（12 行）", 16),
            SafetyLabel(logInfo, 12, "#8F96A3"),
            SafetyPanel(Stack(SafetyMono(logTail.Length > 0 ? logTail : "（无日志内容）", 12))),
            Row(
                SafetyBtn("查看完整日志", SafetyOnOpenLogsPage, true),
                SafetyBtn("刷新日志", SafetyOnRefreshDoctor)
            )
        )));

        return Stack(nodes.ToArray());
    }

    private UIElement LogsPage()
    {
        var nodes = new List<UIElement>();
        nodes.Add(Txt("运行日志", 26));
        nodes.Add(SafetyLabel("显示最近的管理器运行记录，只供查看，不会改动日志。", 13, "#A9AFB8"));
        if (!string.IsNullOrWhiteSpace(_safetyLogsNotice))
            nodes.Add(SafetyNoticeCard(_safetyLogsNotice!, true));

        string logPath = Path.Combine(M.L.Logs, "dmm.log");
        string logInfo;
        string logTail = SafetyReadLogTail(logPath, 200, 128 * 1024, out logInfo);
        string shown = logTail.Length > 0 ? logTail : (logInfo.StartsWith("【", StringComparison.Ordinal) ? logInfo : "（无日志内容）");
        nodes.Add(Card(Stack(
            SafetyLabel("日志文件：" + logPath, 12, "#8F96A3"),
            SafetyLabel(logInfo, 12, "#A9AFB8"),
            Row(
                SafetyBtn("刷新日志", SafetyOnRefreshLogs, true),
                SafetyBtn("返回安全体检", SafetyOnOpenDoctorPage)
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
        string profileInput = _safetyProfileName ?? "默认配置";
        bool forceCopy = _safetyForceCopyDraft ?? s.ForceCopy;

        var nodes = new List<UIElement>();
        nodes.Add(SafetyLabel("首次设置：选择文件夹，然后开始管理", 16));
        nodes.Add(SafetyLabel("先退出游戏。第一次点“开始管理”时，会备份并保留你已有的模组和设置。", 13, "#A9AFB8"));
        nodes.Add(SafetyGap(4));

        nodes.Add(SafetyLabel("1. 游戏文件夹（选包含 Darkwood.exe 的那个文件夹）", 13));
        nodes.Add(SafetyInput(gameInput, v =>
        {
            _safetyGamePath = v;
            _safetyAckChecked = false;
        }));
        nodes.Add(Row(
            SafetyBtn("选择游戏文件夹…", SafetyOnBrowseGame),
            SafetyBtn("选择 Darkwood.exe…", SafetyOnPickGameExe),
            SafetyBtn("自动查找", SafetyOnProbe, true),
            SafetyBtn("刷新", SafetyOnRefreshSettings)
        ));

        nodes.Add(SafetyLabel("2. 存档文件夹（默认在 LocalLow\\Acid Wizard Studio\\Darkwood\\1_4Save）", 13));
        nodes.Add(SafetyLabel("选里面有 prof1 等文件夹的 1_4Save，避免把上一级的旧备份也选进来。", 12, "#A9AFB8"));
        nodes.Add(SafetyInput(savesInput, v =>
        {
            _safetySavesPath = v;
            _safetyAckChecked = false;
        }));
        nodes.Add(Row(SafetyBtn("选择存档文件夹…", SafetyOnBrowseSaves)));

        nodes.Add(SafetyLabel("3. 整合包名称与保存方式", 13));
        nodes.Add(SafetyInput(profileInput, v => _safetyProfileName = v));
        nodes.Add(SafetyCheck("使用复制方式（不创建链接；兼容性更好，切换稍慢）", forceCopy, v => _safetyForceCopyDraft = v));
        nodes.Add(ShellFold(
            "高级：复制方式和链接方式有什么区别",
            SafetyLabel("链接方式（默认）：游戏读取的模组和设置文件夹会指向管理器里的当前整合包，切换时不用重新复制文件（磁盘一般需要支持链接）。复制方式：启动前把模组和设置文件复制到游戏文件夹，兼容性更好，适合磁盘不支持链接、跨盘或链接方式出问题时使用。", 12.5, "#A9AFB8")));

        if (!string.IsNullOrWhiteSpace(_safetyProbeNote))
            nodes.Add(SafetyNoticeCard(_safetyProbeNote!, false));
        nodes.Add(SafetyGap(4));

        nodes.Add(SafetyLabel("4. 开始前确认（只读检查，不会改动文件）", 13));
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
        string pluginsState = bep.Length > 0 ? SafetyDirStateText(Path.Combine(bep, "plugins")) : "请先填写完整的游戏文件夹路径。";
        string configState = bep.Length > 0 ? SafetyDirStateText(Path.Combine(bep, "config")) : "请先填写完整的游戏文件夹路径。";
        string savesProbe = SafetySavesProbeText(savesInput);
        string savesShown = savesInput.Trim().Length > 0 ? savesInput.Trim() : "（尚未填写）";
        string profileShown = profileInput.Trim().Length > 0 ? profileInput.Trim() : "（尚未填写）";
        nodes.Add(SafetyPanel(Stack(
            SafetyLabel("游戏文件夹检查：" + gameProbe, 13),
            SafetyLabel("现有模组文件：" + pluginsState, 13),
            SafetyLabel("现有设置文件：" + configState, 13),
            SafetyLabel("存档文件夹情况：" + savesProbe, 13),
            SafetyLabel("将使用的存档文件夹：" + savesShown + "（请核对）", 13, "#E5C07B"),
            SafetyLabel("保存方式：" + (forceCopy ? "复制方式（不创建链接）" : "链接方式（磁盘支持时用链接，否则自动复制）"), 13),
            SafetyLabel("整合包名称：" + profileShown, 13)
        )));

        nodes.Add(SafetyCheck("我已核对游戏文件夹、存档文件夹和现有模组/设置情况", _safetyAckChecked, v => _safetyAckChecked = v));
        nodes.Add(Row(
            SafetyBtn("开始管理…", SafetyOnAdopt, true),
            SafetyBtn("只保存文件夹设置（稍后再管理）…", SafetyOnConfigureOnly)
        ));
        nodes.Add(SafetyLabel("纯净游戏会安装随附 BepInEx 5，已有完整环境会复用，并列出文件夹和现有模组情况。默认存档位置不会自动生效，需要你核对。", 12, "#8F96A3"));
        return Card(Stack(nodes.ToArray()));
    }

    private UIElement SafetyStatusSection(Settings s)
    {
        string game = string.IsNullOrWhiteSpace(s.Game) ? "（未设置）" : s.Game ?? "";
        string saves = string.IsNullOrWhiteSpace(s.Saves) ? "（未设置）" : s.Saves ?? "";
        string active = string.IsNullOrWhiteSpace(s.Active) ? "（无）" : s.Active ?? "";
        string activePath = "";
        if (!string.IsNullOrWhiteSpace(s.Active))
        {
            try
            {
                activePath = M.L.ProfileDir(s.Active);
            }
            catch (Exception ex)
            {
                activePath = SafetyErrorText("查找当前整合包文件夹", ex);
            }
        }
        string previous = string.IsNullOrWhiteSpace(s.Previous) ? "（无）" : s.Previous ?? "";
        string peerLock = string.IsNullOrWhiteSpace(s.PeerLock) ? "（未设置）" : s.PeerLock ?? "";
        string lastError = string.IsNullOrWhiteSpace(s.LastError) ? "（无）" : s.LastError ?? "";

        var lines = new List<UIElement>
        {
            SafetyLabel("当前状态", 16),
            SafetyLabel("管理器目录：" + M.L.Root, 12, "#8F96A3"),
            SafetyLabel("管理状态：" + (s.Managed ? "已开始管理" : "还未开始管理"), 13),
            SafetyLabel("游戏文件夹：" + game, 13),
            SafetyLabel("存档文件夹：" + saves, 13),
            SafetyLabel("保存方式：" + SafetyModeLabel(s), 13),
            SafetyLabel("当前整合包：" + active + (activePath.Length > 0 ? "  ·  位置：" + activePath : ""), 13),
            SafetyLabel("上一整合包：" + previous, 13),
            SafetyLabel("联机：" + (s.Multiplayer ? "已开启" : "已关闭（单机）") + "  ·  对方校验文件：" + peerLock, 13),
            SafetyLabel("最近一次错误：" + lastError, 13, string.IsNullOrWhiteSpace(s.LastError) ? "#A9AFB8" : "#E06C75")
        };
        return Card(Stack(lines.ToArray()));
    }

    private UIElement SafetyModeSection(Settings s)
    {
        bool forceCopy = _safetyForceCopyDraft ?? s.ForceCopy;
        return Card(Stack(
            SafetyLabel("保存方式：复制 / 链接", 16),
            SafetyLabel("当前方式：" + SafetyModeLabel(s) + "。", 13),
            SafetyLabel("链接方式切换整合包更快；复制方式兼容性更好。切换方式会重新生成当前整合包的文件，并先备份存档；游戏运行时不能切换。", 13, "#A9AFB8"),
            SafetyCheck("使用复制方式（不创建链接）", forceCopy, v => _safetyForceCopyDraft = v),
            Row(SafetyBtn("切换保存方式…", SafetyOnApplyMode, true)),
            ShellFold(
                "高级：两种方式具体做什么",
                SafetyLabel("链接方式：用系统目录链接把游戏里的模组和设置文件夹指向当前整合包（需要文件系统支持，一般 NTFS 可以）。复制方式：直接复制文件到游戏文件夹，适合文件系统不支持链接或你不想使用链接的情况。", 12.5, "#A9AFB8"))
        ));
    }

    private UIElement SafetyRepairSection(Settings s)
    {
        string active = string.IsNullOrWhiteSpace(s.Active) ? "（无）" : s.Active ?? "";
        string game = string.IsNullOrWhiteSpace(s.Game) ? "（未设置）" : s.Game ?? "";
        return Card(Stack(
            SafetyLabel("修复模组文件夹", 16),
            SafetyLabel("游戏文件夹：" + game + "  ·  当前整合包：" + active + "  ·  保存方式：" + SafetyModeLabel(s), 13),
            SafetyLabel("当游戏文件夹里的模组或设置文件夹丢失、损坏，或和当前整合包对不上时，可以用它重建。只处理管理器自己创建的内容；不认识的或被改过的文件夹会被拒绝，不会覆盖或删除未知文件。修复前会先备份存档，中途失败会尝试恢复；游戏运行时不能修复。", 13, "#A9AFB8"),
            Row(SafetyBtn("修复模组文件夹…", SafetyOnRepairLinks, true))
        ));
    }

    private UIElement SafetyRecoverySection()
    {
        return Card(Stack(
            SafetyLabel("恢复中断的操作", 16),
            SafetyLabel("如果上次开始管理、切换整合包或恢复存档中途被关机或中断，可以用它检查并恢复。无法安全恢复时会停下并说明原因，不会删除未知数据；游戏运行时不能操作。", 13, "#A9AFB8"),
            Row(SafetyBtn("恢复中断的操作…", SafetyOnRecover))
        ));
    }

    private UIElement SafetyBaselineSection(Settings s)
    {
        bool configured = SafetyConfigured(s);
        string rootInput = _safetyTrustedRoot ?? "";
        var nodes = new List<UIElement>
        {
            SafetyLabel("BepInEx 5 · 共享组件", 16),
            Row(SafetyBtn("用随附版本修复…", () =>
            {
                if (Confirm("备份后恢复 BepInEx 5.4.23.5 的 core 和启动文件？保留插件和配置。"))
                    Run(() => M.EnsureRuntime(true), "组件修复完成");
            }, false, configured),
            SafetyBtn("导入共享补丁或翻译 ZIP…", InstallSharedPackage, false, s.Managed)),
            SafetyLabel("Steam 的“验证游戏文件完整性”或游戏更新可能移除或覆盖 winhttp.dll、doorstop_config.ini 和 BepInEx/core，导致模组不生效。体检发现缺失时，可用随附版本修复，也可自行选择可信的 BepInEx 5 文件夹（里面必须包含这三项）。修复只会替换这三项：会先备份存档，并把旧组件备份到管理器里，不会动你的模组和设置文件夹；游戏运行时不能修复。", 13, "#A9AFB8"),
            SafetyLabel("可信的 BepInEx 文件夹（请确认来源可信）：", 13),
            SafetyInput(rootInput, v =>
            {
                _safetyTrustedRoot = v;
                _safetyBaselineProbe = null;
            }),
            Row(
                SafetyBtn("选择可信的 BepInEx 文件夹…", SafetyOnBrowseTrusted),
                SafetyBtn("检查这个文件夹", SafetyOnProbeTrusted),
                SafetyBtn("修复游戏组件…", SafetyOnRepairBaseline, false, configured)
            )
        };
        if (!configured)
            nodes.Add(SafetyLabel("请先保存游戏文件夹和存档文件夹设置，之后才能修复游戏组件。", 12, "#E5C07B"));
        if (!string.IsNullOrWhiteSpace(_safetyBaselineProbe))
            nodes.Add(SafetyNoticeCard(_safetyBaselineProbe!, false));
        return Card(Stack(nodes.ToArray()));
    }

    private UIElement SafetyNetworkSection(Settings s)
    {
        if (!s.Managed)
        {
            return Card(Stack(
                SafetyLabel("联机设置", 16),
                SafetyLabel("完成首次管理、有了当前整合包和校验文件后，才能开启联机。", 13, "#A9AFB8")
            ));
        }
        bool multiplayer = _safetyMultiplayerDraft ?? s.Multiplayer;
        string peerInput = _safetyPeerLock ?? s.PeerLock ?? "";
        string currentPeer = string.IsNullOrWhiteSpace(s.PeerLock) ? "（未设置）" : s.PeerLock ?? "";
        return Card(Stack(
            SafetyLabel("联机设置", 16),
            SafetyLabel("当前状态：" + (s.Multiplayer ? "已开启" : "已关闭（单机）") + "  ·  对方校验文件：" + currentPeer, 13),
            SafetyLabel("开启联机时，需要选择对方电脑上的校验文件（lock 文件），而且内容必须和当前整合包的一致，否则不能开启；启动前还会再核对一次。关闭联机时路径可以留空。", 13, "#A9AFB8"),
            SafetyCheck("开启联机（需要和对方的校验文件一致）", multiplayer, v => _safetyMultiplayerDraft = v),
            SafetyInput(peerInput, v => _safetyPeerLock = v),
            Row(
                SafetyBtn("选择对方的校验文件…", SafetyOnPickPeer),
                SafetyBtn("保存联机设置…", SafetyOnApplyNetwork, true)
            )
        ));
    }

    // -----------------------------------------------------------------
    // 事件处理（全部捕获异常并写入页面提示，避免 UI 线程未处理异常）
    // -----------------------------------------------------------------

    private void SafetyRefreshSettingsPage()
    {
        try { RefreshView(); }
        catch (Exception ex) { _safetySettingsNotice = ((_safetySettingsNotice ?? "") + "\n" + SafetyErrorText("刷新设置页", ex)).Trim(); }
    }

    private void SafetyRefreshSavesPage()
    {
        try { RefreshView(); }
        catch (Exception ex) { _safetySavesNotice = ((_safetySavesNotice ?? "") + "\n" + SafetyErrorText("刷新存档页", ex)).Trim(); }
    }

    private void SafetyRefreshDoctorPage()
    {
        try { RefreshView(); }
        catch (Exception ex) { _safetyDoctorNotice = ((_safetyDoctorNotice ?? "") + "\n" + SafetyErrorText("刷新安全体检页", ex)).Trim(); }
    }

    private void SafetyRefreshLogsPage()
    {
        try { RefreshView(); }
        catch (Exception ex) { _safetyLogsNotice = ((_safetyLogsNotice ?? "") + "\n" + SafetyErrorText("刷新日志页", ex)).Trim(); }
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
            _safetyDoctorNotice = SafetyErrorText("打开日志页", ex);
            SafetyRefreshDoctorPage();
        }
    }

    private void SafetyOnOpenDoctorPage()
    {
        _safetyLogsNotice = null;
        try { ShowPage("doctor"); }
        catch (Exception ex)
        {
            _safetyLogsNotice = SafetyErrorText("打开安全体检页", ex);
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
                notes.Add("已找到游戏文件夹：" + detectedGame);
            }
            catch (Exception ex)
            {
                notes.Add(SafetyErrorText("自动查找游戏文件夹", ex));
            }
            try
            {
                string defaultSaves = ShellResolveDefaultSaves();
                _safetySavesPath = defaultSaves;
                notes.Add("已填入默认存档位置：" + defaultSaves + "（请核对是否为 1_4Save 文件夹；不会自动生效，目录不存在也不会擅自创建）");
            }
            catch (Exception ex)
            {
                notes.Add(SafetyErrorText("填入默认存档位置", ex));
            }
            _safetyAckChecked = false;
            _safetyProbeNote = string.Join("\n", notes.ToArray());
            SafetyRefreshSettingsPage();
        }
        catch (Exception ex)
        {
            _safetySettingsNotice = SafetyErrorText("自动查找文件夹", ex);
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
                _safetyProbeNote = "已选择游戏文件夹：" + picked;
                SafetyRefreshSettingsPage();
            }
        }
        catch (Exception ex)
        {
            _safetySettingsNotice = SafetyErrorText("选择游戏文件夹", ex);
            SafetyRefreshSettingsPage();
        }
    }

    private void SafetyOnPickGameExe()
    {
        _safetySettingsNotice = null;
        try
        {
            string? file = Pick("Darkwood 程序 (Darkwood.exe)|Darkwood.exe|可执行文件 (*.exe)|*.exe");
            if (!string.IsNullOrWhiteSpace(file))
            {
                string? dir = null;
                try { dir = Path.GetDirectoryName(file); }
                catch (Exception ex)
                {
                    throw new InvalidOperationException("无法从所选的 Darkwood.exe 取得所在文件夹：" + file + "（" + ex.GetType().Name + "：" + ex.Message + "）", ex);
                }
                if (string.IsNullOrWhiteSpace(dir))
                    throw new InvalidOperationException("所选文件路径无效，无法取得所在文件夹：" + file);
                _safetyGamePath = dir;
                _safetyAckChecked = false;
                _safetyProbeNote = "已根据 Darkwood.exe 设置游戏文件夹：" + dir;
                SafetyRefreshSettingsPage();
            }
        }
        catch (Exception ex)
        {
            _safetySettingsNotice = SafetyErrorText("选择 Darkwood.exe", ex);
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
                _safetyProbeNote = "已选择存档文件夹：" + picked + "（请确认选的是 1_4Save 这个专用文件夹，不是上一级或旧备份文件夹）";
                SafetyRefreshSettingsPage();
            }
        }
        catch (Exception ex)
        {
            _safetySettingsNotice = SafetyErrorText("选择存档文件夹", ex);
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
            _safetySettingsNotice = SafetyErrorText("选择可信的 BepInEx 文件夹", ex);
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
            _safetySettingsNotice = SafetyErrorText("检查可信的 BepInEx 文件夹", ex);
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
            if (!Confirm("安装共享组件？仅选择可信压缩包。启动补丁可执行代码，会随每个整合包加载。翻译和补丁不会随整合包切换而卸载。已有不同文件不会覆盖。\n" + zip)) return;
            M.InstallShared(zip, hash);
        }, "共享文件检查完成，请查看日志");
    }

    private void SafetyOnAdopt()
    {
        _safetySettingsNotice = null;
        try
        {
            if (!_safetyAckChecked)
            {
                _safetySettingsNotice = "还不能开始管理：请先勾选“我已核对游戏文件夹、存档文件夹和现有模组/设置情况”。";
                SafetyRefreshSettingsPage();
                return;
            }
            string game = (_safetyGamePath ?? M.S.Game ?? "").Trim();
            string saves = (_safetySavesPath ?? M.S.Saves ?? "").Trim();
            string profile = (_safetyProfileName ?? "默认配置").Trim();
            bool forceCopy = _safetyForceCopyDraft ?? M.S.ForceCopy;
            if (M.S.Managed)
                throw new InvalidOperationException("已经在管理游戏中，不能重复开始管理。");
            if (game.Length == 0)
                throw new InvalidOperationException("还不能开始管理：请先填写或选择包含 Darkwood.exe 的游戏文件夹。");
            if (saves.Length == 0)
                throw new InvalidOperationException("还不能开始管理：请先填写或选择存档文件夹；默认位置也需要你核对。");
            if (profile.Length == 0)
                throw new InvalidOperationException("还不能开始管理：整合包名称不能为空。");
            if (!Path.IsPathFullyQualified(game))
                throw new InvalidOperationException("还不能开始管理：游戏文件夹需要填写完整路径：" + game);
            if (!Path.IsPathFullyQualified(saves))
                throw new InvalidOperationException("还不能开始管理：存档文件夹需要填写完整路径：" + saves);
            if (!Directory.Exists(game))
                throw new InvalidOperationException("还不能开始管理：游戏文件夹不存在：" + game);
            string exe = Path.Combine(game, "Darkwood.exe");
            if (!File.Exists(exe))
                throw new InvalidOperationException("还不能开始管理：这个游戏文件夹里没有 Darkwood.exe，请选择包含 Darkwood.exe 的那个文件夹：" + exe);
            string bep = Path.Combine(game, "BepInEx");
            string loader = Manager.LoaderPlan(game);
            Fs.Name(profile);

            string pluginsState = SafetyDirStateText(Path.Combine(bep, "plugins"));
            string configState = SafetyDirStateText(Path.Combine(bep, "config"));
            string savesState = SafetySavesProbeText(saves);
            string confirmText = "开始管理 Darkwood？\n\n" + loader + "\n" +
                "游戏文件夹：" + game + "\n" +
                "游戏文件夹检查：" + SafetyGameProbeText(game) + "\n" +
                "现有模组文件：" + pluginsState + "\n" +
                "现有设置文件：" + configState + "\n" +
                "存档文件夹（请核对）：" + saves + "\n" +
                "存档文件夹情况：" + savesState + "\n" +
                "保存方式：" + (forceCopy ? "复制方式（不创建链接）" : "链接方式（磁盘支持时用链接，否则自动复制）") + "\n" +
                "整合包名称：" + profile + "\n\n" +
                "会先备份并原样保留你现有的模组和设置，不会删除原模组；随后开始管理。请先完全退出 Darkwood。\n\n" +
                "确认现在开始管理吗？";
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
            }, "已开始管理游戏，现有模组已备份并保留");
        }
        catch (Exception ex)
        {
            _safetySettingsNotice = SafetyErrorText("开始管理", ex);
            SafetyRefreshSettingsPage();
        }
    }

    private void SafetyOnConfigureOnly()
    {
        _safetySettingsNotice = null;
        try
        {
            if (M.S.Managed)
                throw new InvalidOperationException("已经在管理游戏，不需要只保存文件夹设置。");
            string game = (_safetyGamePath ?? M.S.Game ?? "").Trim();
            string saves = (_safetySavesPath ?? M.S.Saves ?? "").Trim();
            bool forceCopy = _safetyForceCopyDraft ?? M.S.ForceCopy;
            if (game.Length == 0)
                throw new InvalidOperationException("保存失败：请先填写或选择包含 Darkwood.exe 的游戏文件夹。");
            if (saves.Length == 0)
                throw new InvalidOperationException("保存失败：请先填写或选择存档文件夹；默认位置也需要你核对。");
            if (!Path.IsPathFullyQualified(game))
                throw new InvalidOperationException("保存失败：游戏文件夹需要填写完整路径：" + game);
            if (!Path.IsPathFullyQualified(saves))
                throw new InvalidOperationException("保存失败：存档文件夹需要填写完整路径：" + saves);
            if (!Directory.Exists(game))
                throw new InvalidOperationException("保存失败：游戏文件夹不存在：" + game);
            string exe = Path.Combine(game, "Darkwood.exe");
            if (!File.Exists(exe))
                throw new InvalidOperationException("保存失败：这个游戏文件夹里没有 Darkwood.exe，请选择包含 Darkwood.exe 的那个文件夹：" + exe);

            string confirmText = "只保存文件夹设置（稍后再开始管理）？\n\n" +
                "游戏文件夹：" + game + "\n" +
                "游戏文件夹检查：" + SafetyGameProbeText(game) + "\n" +
                "存档文件夹（请核对）：" + saves + "\n" +
                "存档文件夹情况：" + SafetySavesProbeText(saves) + "\n" +
                "保存方式：" + (forceCopy ? "复制方式（不创建链接）" : "链接方式（磁盘支持时用链接，否则自动复制）") + "\n\n" +
                "这步只保存设置，不会开始管理、不会改动游戏或存档；之后可以先修复游戏组件，再回来开始管理。\n\n确认保存吗？";
            if (!Confirm(confirmText)) return;
            Run(() => M.Configure(game, saves, forceCopy), "文件夹设置已保存（还没开始管理）");
        }
        catch (Exception ex)
        {
            _safetySettingsNotice = SafetyErrorText("只保存文件夹设置", ex);
            SafetyRefreshSettingsPage();
        }
    }

    private void SafetyOnApplyMode()
    {
        _safetySettingsNotice = null;
        try
        {
            if (!M.S.Managed)
                throw new InvalidOperationException("还不能切换保存方式：游戏还没开始管理，请在“开始管理”时选择。");
            bool forceCopy = _safetyForceCopyDraft ?? M.S.ForceCopy;
            if (forceCopy == M.S.ForceCopy)
            {
                _safetySettingsNotice = "保存方式没有变化：当前已经是" + (forceCopy ? "复制方式" : "链接方式") + "，没有执行切换。";
                SafetyRefreshSettingsPage();
                return;
            }
            string confirmText = "切换保存方式？\n\n" +
                "从" + (M.S.ForceCopy ? "复制方式" : "链接方式") + "改为" + (forceCopy ? "复制方式" : "链接方式") + "\n" +
                "游戏文件夹：" + (M.S.Game ?? "") + "\n" +
                "存档文件夹：" + (M.S.Saves ?? "") + "\n" +
                "当前整合包：" + (M.S.Active ?? "") + "\n\n" +
                "会重新生成当前整合包的链接或副本，并先备份存档；游戏运行时不能切换，中途失败会尝试恢复到操作前。\n\n确认切换吗？";
            if (!Confirm(confirmText)) return;
            string game = M.S.Game ?? "";
            string saves = M.S.Saves ?? "";
            Run(() =>
            {
                M.Configure(game, saves, forceCopy);
                _safetyForceCopyDraft = null;
            }, "保存方式已切换");
        }
        catch (Exception ex)
        {
            _safetySettingsNotice = SafetyErrorText("切换保存方式", ex);
            SafetyRefreshSettingsPage();
        }
    }

    private void SafetyOnRepairLinks()
    {
        _safetySettingsNotice = null;
        try
        {
            if (!M.S.Managed)
                throw new InvalidOperationException("还不能修复：游戏还没开始管理。");
            string confirmText = "修复游戏里的模组文件夹？\n\n" +
                "游戏文件夹：" + (M.S.Game ?? "") + "\n" +
                "当前整合包：" + (M.S.Active ?? "") + "\n" +
                "保存方式：" + SafetyModeLabel(M.S) + "\n\n" +
                "只重建缺失的、由管理器创建的模组和设置文件夹，或把内容与当前整合包完全一致的文件夹转为链接；不认识的或被改过的文件夹会被拒绝，不会覆盖未知内容。修复前会先备份存档，中途失败会尝试恢复；游戏运行时不能修复。\n\n确认修复吗？";
            if (!Confirm(confirmText)) return;
            Run(() => M.RepairLinks(), "模组文件夹已修复");
        }
        catch (Exception ex)
        {
            _safetySettingsNotice = SafetyErrorText("修复模组文件夹", ex);
            SafetyRefreshSettingsPage();
        }
    }

    private void SafetyOnRecover()
    {
        _safetySettingsNotice = null;
        try
        {
            string confirmText = "恢复中断的操作？\n\n将检查并恢复上次没有完成的整合包切换或存档恢复；无法安全恢复时会停下并说明原因，不会删除未知数据；游戏运行时不能操作。\n\n确认继续吗？";
            if (!Confirm(confirmText)) return;
            Run(() => M.Recover(), "中断操作的恢复检查已完成");
        }
        catch (Exception ex)
        {
            _safetySettingsNotice = SafetyErrorText("恢复中断的操作", ex);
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
                throw new InvalidOperationException("还不能修复：请先选择或填写可信的 BepInEx 文件夹。");
            if (!SafetyConfigured(M.S))
                throw new InvalidOperationException("还不能修复：请先保存游戏文件夹和存档文件夹设置。");
            if (!Path.IsPathFullyQualified(root))
                throw new InvalidOperationException("还不能修复：可信的 BepInEx 文件夹需要填写完整路径：" + root);
            string probe = SafetyTrustedProbeText(root);
            _safetyBaselineProbe = probe;
            string confirmText = "修复游戏运行组件（BepInEx）？\n\n" +
                "游戏文件夹：" + (M.S.Game ?? "") + "\n" +
                "可信的 BepInEx 文件夹（由你确认）：" + root + "\n" +
                "文件夹检查：\n" + probe + "\n\n" +
                "修复只会替换 winhttp.dll、doorstop_config.ini 和 BepInEx/core：会先备份存档，并把旧组件备份到管理器里，不会动你的模组和设置文件夹；游戏运行时不能修复。请确认这个文件夹来自你信任的 BepInEx 5。\n\n确认修复吗？";
            if (!Confirm(confirmText)) return;
            Run(() => M.RepairBase(root), "游戏运行组件已修复");
        }
        catch (Exception ex)
        {
            _safetySettingsNotice = SafetyErrorText("修复游戏运行组件", ex);
            SafetyRefreshSettingsPage();
        }
    }

    private void SafetyOnPickPeer()
    {
        _safetySettingsNotice = null;
        try
        {
            string? file = Pick("校验文件 (*.json)|*.json|所有文件 (*.*)|*.*");
            if (!string.IsNullOrWhiteSpace(file))
            {
                _safetyPeerLock = file;
                SafetyRefreshSettingsPage();
            }
        }
        catch (Exception ex)
        {
            _safetySettingsNotice = SafetyErrorText("选择对方的校验文件", ex);
            SafetyRefreshSettingsPage();
        }
    }

    private void SafetyOnApplyNetwork()
    {
        _safetySettingsNotice = null;
        try
        {
            if (!M.S.Managed)
                throw new InvalidOperationException("还不能设置联机：请先开始管理游戏（需要当前整合包和校验文件）。");
            bool multiplayer = _safetyMultiplayerDraft ?? M.S.Multiplayer;
            string peer = (_safetyPeerLock ?? M.S.PeerLock ?? "").Trim();
            if (multiplayer && peer.Length == 0)
                throw new InvalidOperationException("联机设置没有保存：开启联机需要先选择或填写对方的校验文件。");
            if (multiplayer && !Path.IsPathFullyQualified(peer))
                throw new InvalidOperationException("联机设置没有保存：对方的校验文件需要填写完整路径：" + peer);
            string confirmText = multiplayer
                ? "开启联机？\n\n对方校验文件：" + peer + "\n当前整合包：" + (M.S.Active ?? "") + "\n\n管理器会检查这个文件存在，并且内容和当前整合包的校验文件完全一致，否则不能开启；启动前还会再核对一次。\n\n确认保存联机设置吗？"
                : "关闭联机？\n\n对方校验文件（可留空）：" + (peer.Length > 0 ? peer : "（空）") + "\n\n确认保存联机设置吗？";
            if (!Confirm(confirmText)) return;
            Run(() =>
            {
                M.SetNetwork(multiplayer, peer);
                _safetyMultiplayerDraft = null;
                _safetyPeerLock = null;
            }, "联机设置已更新");
        }
        catch (Exception ex)
        {
            _safetySettingsNotice = SafetyErrorText("保存联机设置", ex);
            SafetyRefreshSettingsPage();
        }
    }

    private void SafetyOnSnapshotNow()
    {
        _safetySavesNotice = null;
        try
        {
            if (string.IsNullOrWhiteSpace(M.S.Saves))
                throw new InvalidOperationException("还没有设置存档文件夹，无法备份。请先到“设置”完成首次设置。");
            Run(() => M.SnapshotNow(), "已备份当前存档");
        }
        catch (Exception ex)
        {
            _safetySavesNotice = SafetyErrorText("备份存档", ex);
            SafetyRefreshSavesPage();
        }
    }

    private void SafetyOnRestoreSave(string id)
    {
        _safetySavesNotice = null;
        try
        {
            if (string.IsNullOrWhiteSpace(M.S.Saves))
                throw new InvalidOperationException("还没有设置存档文件夹，无法恢复存档备份。");
            string detail = "备份 ID：" + id;
            try
            {
                List<Snapshot> list = Vault.List(M.L);
                if (list != null)
                {
                    Snapshot? found = list.FirstOrDefault(x => x != null && string.Equals(x.Id, id, StringComparison.Ordinal));
                    if (found != null)
                    {
                        detail = "备份时间：" + SafetyFormatLocalTime(found.CreatedUtc) +
                            "\n文件数量：" + found.Count.ToString(CultureInfo.InvariantCulture) +
                            "\n大小：" + SafetyFormatBytes(found.Bytes) +
                            "\n原因：" + (string.IsNullOrWhiteSpace(found.Reason) ? "（未记录原因）" : found.Reason ?? "") +
                            "\n备份 ID：" + (found.Id ?? id);
                    }
                }
            }
            catch
            {
                // 细节读取失败时仍使用 ID 作为确认信息，恢复操作自身会再次完整校验快照。
            }
            string confirmText = "恢复这个存档备份？\n\n" +
                detail + "\n" +
                "目标存档文件夹：" + (M.S.Saves ?? "") + "\n\n" +
                "恢复前会先备份你当前的存档，然后用这个备份里的全部内容替换存档文件夹，并逐个文件核对。空备份不能覆盖已有存档；游戏运行时不能恢复；中途失败会尝试恢复到操作前。\n\n确认恢复吗？";
            if (!Confirm(confirmText)) return;
            Run(() => M.RestoreSave(id), "已恢复存档备份");
        }
        catch (Exception ex)
        {
            _safetySavesNotice = SafetyErrorText("恢复存档备份 " + id, ex);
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
            text += "（内部原因：" + ex.InnerException.GetType().Name + "：" + ex.InnerException.Message + "）";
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
        if (SafetyLevelIs(level, "error")) return "有问题";
        if (SafetyLevelIs(level, "warning")) return "要留意";
        if (SafetyLevelIs(level, "ok")) return "正常";
        return string.IsNullOrWhiteSpace(level) ? "未知" : level;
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
        if (!s.Managed) return "还没开始管理（只保存了文件夹设置）";
        if (string.Equals(s.Mode ?? "", "copy", StringComparison.OrdinalIgnoreCase)) return "复制方式";
        if (string.Equals(s.Mode ?? "", "link", StringComparison.OrdinalIgnoreCase)) return "链接方式";
        return s.ForceCopy ? "复制方式（还未生效）" : "链接方式（磁盘支持时生效）";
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
        if (string.IsNullOrWhiteSpace(game)) return "游戏文件夹未填写。";
        string g = game!.Trim();
        try
        {
            if (!Path.IsPathFullyQualified(g)) return "不是完整路径：" + g;
            string full = Path.GetFullPath(g);
            Fs.Guard(full);
            if (!Directory.Exists(full)) return "文件夹不存在：" + full;
            string exe = Path.Combine(full, "Darkwood.exe");
            string bep = Path.Combine(full, "BepInEx");
            return "Darkwood.exe：" + (File.Exists(exe) ? "已找到" : "没有找到") +
                "；BepInEx 文件夹：" + (Directory.Exists(bep) ? "存在" : "未发现（纯净游戏确认开始管理时会安装）");
        }
        catch (Exception ex)
        {
            return SafetyErrorText("检查游戏文件夹 " + g, ex);
        }
    }

    private static string SafetyDirStateText(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "未填写路径。";
        string raw = path!.Trim();
        try
        {
            if (!Path.IsPathFullyQualified(raw)) return "不是完整路径：" + raw;
            string full;
            try { full = Path.GetFullPath(raw); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return SafetyErrorText("整理文件夹路径 " + raw, ex);
            }
            string? linkTarget = null;
            try { linkTarget = Links.Target(full); }
            catch (Exception ex)
            {
                return "无法识别这个路径（可能是特殊链接或无法访问）：" + full + "；" + SafetyErrorText("检查链接去向", ex);
            }
            if (linkTarget != null)
                return "这是链接，指向 " + linkTarget + "（首次管理只接受普通文件夹）";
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
                string text = "普通文件夹，共 " + files.Length.ToString(CultureInfo.InvariantCulture) + " 个文件，大小 " +
                    SafetyFormatBytes(bytes);
                if (samples.Count > 0)
                    text += "；里面能看到：" + string.Join("、", samples.ToArray()) + (samples.Count >= 4 ? "…" : "");
                return text;
            }
            if (Fs.Exists(full) || File.Exists(full))
                return "不是文件夹（可能是一个文件或异常条目）：" + full;
            return "不存在（首次管理时会按空文件夹处理）";
        }
        catch (Exception ex)
        {
            return SafetyErrorText("检查文件夹情况 " + raw, ex);
        }
    }

    private static string SafetySavesProbeText(string? saves)
    {
        if (string.IsNullOrWhiteSpace(saves)) return "还没填写存档文件夹。";
        string raw = saves!.Trim();
        try
        {
            if (!Path.IsPathFullyQualified(raw)) return "不是完整路径：" + raw;
            string full;
            try { full = Path.GetFullPath(raw); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return SafetyErrorText("整理存档路径 " + raw, ex);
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
                string text = "现有 " + files.Length.ToString(CultureInfo.InvariantCulture) + " 个文件，大小 " +
                    SafetyFormatBytes(bytes) + "：" + full;
                if (string.Equals(leaf, "DARKWOOD", StringComparison.OrdinalIgnoreCase))
                    text += "；注意：这看起来是上一级文件夹（可能包含旧备份），请选择里面的 1_4Save 文件夹。";
                return text;
            }
            if (Fs.Exists(full) || File.Exists(full))
                return "路径被文件占用了，不能作为存档文件夹：" + full;
            return "尚不存在：" + full + "（不会擅自创建；空备份不会覆盖现有存档）";
        }
        catch (Exception ex)
        {
            return SafetyErrorText("检查存档文件夹 " + raw, ex);
        }
    }

    private static string SafetyTrustedProbeText(string? trustedRoot)
    {
        if (string.IsNullOrWhiteSpace(trustedRoot)) return "还没选择可信的 BepInEx 文件夹。";
        string raw = trustedRoot!.Trim();
        try
        {
            if (!Path.IsPathFullyQualified(raw)) return "可信的 BepInEx 文件夹需要填写完整路径：" + raw;
            string full;
            try { full = Path.GetFullPath(raw); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return SafetyErrorText("整理可信的 BepInEx 文件夹路径 " + raw, ex);
            }
            Fs.Guard(full);
            if (!Directory.Exists(full)) return "可信的 BepInEx 文件夹不存在：" + full;
            string winhttp = Path.Combine(full, "winhttp.dll");
            string doorstop = Path.Combine(full, "doorstop_config.ini");
            string core = Path.Combine(full, "BepInEx", "core");
            string coreText;
            if (Directory.Exists(core))
            {
                try
                {
                    string[] coreFiles = Fs.Files(core);
                    coreText = "存在（" + coreFiles.Length.ToString(CultureInfo.InvariantCulture) + " 个文件）";
                }
                catch (Exception ex)
                {
                    coreText = "存在但无法读取：" + SafetyErrorText("枚举 BepInEx/core", ex);
                }
            }
            else
            {
                coreText = "缺失";
            }
            string bepDll = Path.Combine(core, "BepInEx.dll");
            string preloader = Path.Combine(core, "BepInEx.Preloader.dll");
            string harmony = Path.Combine(core, "0Harmony.dll");
            return "文件夹：" + full +
                "\nwinhttp.dll：" + (File.Exists(winhttp) ? "存在" : "缺失") +
                "\ndoorstop_config.ini：" + (File.Exists(doorstop) ? "存在" : "缺失") +
                "\nBepInEx/core：" + coreText +
                "\n关键文件：BepInEx.dll=" + (File.Exists(bepDll) ? "存在" : "缺失") +
                "，BepInEx.Preloader.dll=" + (File.Exists(preloader) ? "存在" : "缺失") +
                "，0Harmony.dll=" + (File.Exists(harmony) ? "存在" : "缺失");
        }
        catch (Exception ex)
        {
            return SafetyErrorText("检查可信的 BepInEx 文件夹 " + raw, ex);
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
                suspicious.Add((string.Equals(code, "extra-dll", StringComparison.OrdinalIgnoreCase) ? "额外程序文件" : "未登记文件") + "：" + (f.Message ?? ""));
            }
        }
        bool copyMode = s.ForceCopy || string.Equals(s.Mode ?? "", "copy", StringComparison.OrdinalIgnoreCase);
        string modeNote;
        if (!s.Managed)
        {
            modeNote = "游戏还没开始管理，暂时无法检查模组文件夹；模组运行时可能向游戏目录写入文件。";
        }
        else if (copyMode)
        {
            modeNote = "当前是复制方式：游戏里的模组文件夹是当前整合包的副本。退出游戏同步时，管理器会备份新增数据，并把新增的程序文件单独隔离，不会自动并入可信模组；游戏根目录里的写入不会被跟踪。";
        }
        else
        {
            modeNote = "当前是链接方式：游戏里的模组文件夹直接指向当前整合包，模组写入会直接改动当前整合包内容；发现未登记的新增文件会提醒。游戏根目录里的写入不会被跟踪。";
        }
        if (suspicious.Count > 0)
        {
            return "检测到模组文件夹里多了未登记的文件或额外程序（" + suspicious.Count.ToString(CultureInfo.InvariantCulture) +
                " 项）：" + string.Join("；", suspicious.ToArray()) + "。" + modeNote +
                " 请先确认来源，再决定清理或重新导入，不要直接忽略；管理器无法阻止模组自己写文件。";
        }
        return "没有在模组文件夹里发现未登记的文件或额外程序。" + modeNote + " 管理器无法阻止模组自己写文件，请谨慎使用会写入游戏目录的模组。";
    }

    private string SafetySteamLossText(Settings s, out bool severe)
    {
        severe = false;
        string game = (s.Game ?? "").Trim();
        if (game.Length == 0)
            return "还没有设置游戏文件夹，无法检查游戏运行组件是否被 Steam 校验或游戏更新清除。请先在“设置”里填写游戏文件夹，再回来体检。";
        List<Finding> baseline;
        try
        {
            List<Finding> loaded = Doctor.Baseline(game);
            baseline = loaded ?? new List<Finding>();
        }
        catch (Exception ex)
        {
            return SafetyErrorText("检查游戏运行组件", ex);
        }
        var critical = new List<string>();
        var other = new List<string>();
        foreach (Finding f in baseline)
        {
            if (f is null) continue;
            if (!SafetyLevelIs(f.Level ?? "", "error")) continue;
            string code = f.Code ?? "";
            string item = (code.Length > 0 ? code + "：" : "") + (f.Message ?? "");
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
            return "发现游戏运行组件缺失或被改动：" + string.Join("；", critical.ToArray()) +
                "。这通常是 Steam 的“验证游戏文件完整性”或游戏更新清除/覆盖了 winhttp.dll、doorstop_config.ini、BepInEx/core。请先在“设置”里选择可信的 BepInEx 5 文件夹执行“修复游戏组件”，修好前不要启动游戏。";
        }
        if (other.Count > 0)
        {
            return "检查发现错误：" + string.Join("；", other.ToArray()) +
                "。请确认游戏文件夹和 BepInEx 是否正常；Steam 校验或游戏更新可能已经改动了游戏文件。";
        }
        return "游戏运行组件目前完整。注意：在 Steam 里执行“验证游戏文件完整性”或游戏更新，仍可能移除或覆盖 winhttp.dll、doorstop_config.ini 和 BepInEx/core，导致模组失效；每次校验后请回来复查，若丢失请用可信的 BepInEx 5 文件夹修复。";
    }

    private static string SafetyReadLogTail(string path, int maxLines, int maxBytes, out string info)
    {
        info = "";
        if (string.IsNullOrWhiteSpace(path))
        {
            info = "日志路径为空。";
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
                info = "日志路径是目录：" + full;
                return "";
            }
            if (!File.Exists(full))
            {
                if (Fs.Exists(full))
                {
                    info = "日志路径异常（存在但不是普通文件）：" + full;
                    return "";
                }
                info = "日志文件尚不存在：" + full;
                return "（暂无日志文件）";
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
            info = "大小：" + SafetyFormatBytes(total) + "；最后修改：" +
                lastWrite.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + "；显示末尾 " +
                tail.Count.ToString(CultureInfo.InvariantCulture) + " 行" +
                (truncated ? "（只显示最近 " + SafetyFormatBytes(maxBytes) + "，更早内容已省略）" : "（完整内容）") +
                "；路径：" + full;
            return joined.Length > 0 ? joined : "（日志为空）";
        }
        catch (Exception ex)
        {
            info = SafetyErrorText("读取日志尾部 " + path, ex);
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
                SafetyLabel(title + (severe ? "（需要先处理）" : ""), 15, color),
                SafetyLabel(body, 13, "#ECEAE3")
            )
        };
    }
}
