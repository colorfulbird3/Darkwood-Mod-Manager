#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;

namespace Dmm;

// MOD（筛选、启禁、卸载仅移出整合包、导入预览与手工映射）、MOD库与整合包页
public sealed partial class MainWindow
{
    private string _playsetQuery = "";
    private string _playsetState = "all";
    private string _playsetTag = "";
    private string _playsetExpandedModKey = "";

    // ---------------------------------------------------------------------
    // MOD
    // ---------------------------------------------------------------------

    private UIElement ModsPage()
    {
        var page = new List<UIElement>();
        page.Add(Txt("MOD", 24, "#F5EFE2"));
        page.Add(PlaysetWrapText(L("当前整合包的模组。勾选就会启用，取消勾选就会停用。点名字可以看详情。", "Check a mod to enable it in the active playset. Uncheck to disable."), 13, "#C9C4B8"));

        var headerActions = new List<UIElement>();
        headerActions.Add(Btn(L("刷新", "Refresh"), () => RefreshView()));
        page.Add(Row(headerActions.ToArray()));

        bool managed = M.S.Managed;
        if (!managed)
        {
            page.Add(Card(Stack(
                Txt(L("还没开始管理游戏", "Not managed"), 17, "#F5EFE2"),
                PlaysetWrapText(L("先退出游戏，再去“设置”点“开始管理”。原有模组会保留。", "Exit Darkwood and start managing it in Settings."), 13, "#C9C4B8"),
                Row(
                    Btn(L("去设置", "Settings"), () => ShowPage("settings"), true),
                    Btn(L("查看整合包", "Playsets"), () => ShowPage("profiles"))
                )
            )));
            return Stack(page.ToArray());
        }

        Profile? active = null;
        string activeError = "";
        try
        {
            active = M.Current();
        }
        catch (Exception ex)
        {
            activeError = L("读取当前整合包失败：", "Cannot read playset: ") + ex.Message;
        }

        if (activeError.Length > 0)
        {
            page.Add(Card(Stack(
                Txt(L("无法读取当前整合包", "Cannot read playset"), 16, "#F3B0A6"),
                PlaysetWrapText(activeError, 13, "#F3B0A6"),
                Row(Btn(L("重试刷新", "Retry"), () => RefreshView(), true), Btn(L("前往整合包页", "Playsets"), () => ShowPage("profiles")))
            )));
            return Stack(page.ToArray());
        }

        if (active is null)
        {
            page.Add(Card(Stack(
                Txt(L("当前没有活动整合包", "No active playset"), 16, "#F3D9A4"),
                PlaysetWrapText(L("请先到“整合包”页创建、切换或恢复一个整合包，然后再管理模组。", "Create, select or restore a playset first."), 13, "#C9C4B8"),
                Row(Btn(L("前往整合包页", "Playsets"), () => ShowPage("profiles"), true), Btn(L("刷新", "Refresh"), () => RefreshView()))
            )));
            return Stack(page.ToArray());
        }

        List<Finding> findings = new List<Finding>();
        try
        {
            findings = Checks.Validate(M.L, active) ?? new List<Finding>();
        }
        catch (Exception ex)
        {
            findings.Add(new Finding("error", "ui.validate", L("校验当前整合包失败：", "Validation failed: ") + ex.Message));
        }

        List<Mod> activeMods = active.Mods ?? new List<Mod>();
        int totalCount = activeMods.Count;
        int enabledCount = activeMods.Count(m => m != null && m.Enabled);
        page.Add(Card(Stack(
            Txt(L("当前整合包", "Active playset"), 15, "#F3D9A4"),
            PlaysetWrapText(L("整合包：", "Playset: ") + PlaysetDash(active.Name, L("（未命名）", "(untitled)")) + L("　｜　已启用 ", " · Enabled: ") + enabledCount + L(" / 共 ", " / ") + totalCount + L(" 个模组", " mods"), 13.5, "#ECEAE3")
        )));

        var issues = findings.Where(f => f is not null && !string.Equals(f.Level, "ok", StringComparison.OrdinalIgnoreCase)).ToList();
        if (issues.Count > 0)
        {
            var issueNodes = new List<UIElement>();
            issueNodes.Add(Txt(L("整合包校验提示", "Playset validation"), 15, "#F3D9A4"));
            foreach (Finding finding in issues)
            {
                bool isError = string.Equals(finding.Level, "error", StringComparison.OrdinalIgnoreCase);
                string prefix = isError ? L("错误", "Error") : L("警告", "Warning");
                issueNodes.Add(PlaysetWrapText(prefix + " · " + PlaysetDash(finding.Code, L("校验", "Check")) + "：" + PlaysetDash(Diagnostic(finding.Message), L("（无详情）", "(no details)")), 13, isError ? "#F3B0A6" : "#E8D29A"));
            }
            page.Add(Card(Stack(issueNodes.ToArray())));
        }

        page.Add(Card(Stack(
            Txt(L("导入模组", "Import mod"), 16, "#F5EFE2"),
            PlaysetWrapText(L("ZIP 不用解压。安装 DMF 时直接选择联机框架安装包，不用运行里面的脚本。", "Select the ZIP directly, including the full DMF installer."), 13, "#C9C4B8"),
            Row(
                Btn(L("从 ZIP 导入…", "Import ZIP…"), () => ImportMod(true), true),
                Btn(L("从文件夹导入…", "Import folder…"), () => ImportMod(false))
            )
        )));

        // ---- 数据索引 ----
        var idCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var enabledById = new Dictionary<string, Mod>(StringComparer.OrdinalIgnoreCase);
        foreach (Mod m in activeMods)
        {
            if (m is null) continue;
            string id = m.Id ?? "";
            if (string.IsNullOrWhiteSpace(id)) continue;
            idCounts[id] = idCounts.TryGetValue(id, out int c) ? c + 1 : 1;
            if (m.Enabled && !enabledById.ContainsKey(id)) enabledById[id] = m;
        }

        var mods = activeMods
            .Where(m => m is not null)
            .OrderBy(m => PlaysetDash(m.Name, ""), StringComparer.OrdinalIgnoreCase)
            .ThenBy(m => m.Id ?? "", StringComparer.OrdinalIgnoreCase)
            .ThenBy(m => m.Version ?? "", StringComparer.Ordinal)
            .ToList();

        // ---- 筛选状态与卡片 ----
        var allTags = mods
            .SelectMany(m => m.Tags ?? Array.Empty<string>())
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => t.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(t => t, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (_playsetState != "all" && _playsetState != "enabled" && _playsetState != "disabled")
            _playsetState = "all";
        if (_playsetTag.Length > 0 && !allTags.Any(t => string.Equals(t, _playsetTag, StringComparison.OrdinalIgnoreCase)))
            _playsetTag = "";

        var cardEntries = new List<(Border Card, string Search, string[] Tags, bool Enabled)>();
        var cardNodes = new List<UIElement>();

        for (int modIndex = 0; modIndex < mods.Count; modIndex++)
        {
            Mod mod = mods[modIndex];
            string modId = mod.Id ?? "";
            string modName = PlaysetDisplayModName(mod, L("未命名模组", "Untitled mod"));
            string modVersion = PlaysetDash(mod.Version, L("未填写", "Not specified"));
            string itemKey = modId + "|" + (mod.Version ?? "") + "|" + modIndex.ToString(CultureInfo.InvariantCulture);
            bool duplicateId = modId.Length > 0 && idCounts.TryGetValue(modId, out int dupCount) && dupCount > 1;

            string[] declared = (mod.Conflicts ?? Array.Empty<string>())
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Select(x => x.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            string[] tags = (mod.Tags ?? Array.Empty<string>())
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .Select(t => t.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            var conflictNotes = new List<string>();
            var noteKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string otherId in declared)
            {
                if (string.Equals(otherId, modId, StringComparison.OrdinalIgnoreCase))
                {
                    if (noteKeys.Add("self:" + otherId)) conflictNotes.Add(L("声明与自身冲突", "Conflicts with itself"));
                    continue;
                }
                Mod? declaredOther = mods.FirstOrDefault(m => m is not null && string.Equals(m.Id ?? "", otherId, StringComparison.OrdinalIgnoreCase));
                string otherLabel = declaredOther is not null ? PlaysetDisplayModName(declaredOther, otherId) : otherId;
                bool otherEnabled = mods.Any(m => m.Enabled && string.Equals(m.Id ?? "", otherId, StringComparison.OrdinalIgnoreCase));
                if (otherEnabled)
                {
                    string text = (mod.Enabled ? L("已启用冲突：与 ", "Conflict with ") : L("启用后可能冲突：与 ", "Potential conflict with ")) + otherLabel + L("（当前已启用）", " (enabled)");
                    if (noteKeys.Add("other:" + otherId)) conflictNotes.Add(text);
                }
            }
            foreach (Mod otherMod in mods)
            {
                if (otherMod is null || ReferenceEquals(otherMod, mod)) continue;
                if (!otherMod.Enabled) continue;
                string otherId = otherMod.Id ?? "";
                if (otherId.Length == 0 || string.Equals(otherId, modId, StringComparison.OrdinalIgnoreCase)) continue;
                bool declares = (otherMod.Conflicts ?? Array.Empty<string>())
                    .Any(c => string.Equals((c ?? "").Trim(), modId, StringComparison.OrdinalIgnoreCase));
                if (!declares) continue;
                string text = (mod.Enabled ? L("已启用冲突：与 ", "Conflict with ") : L("启用后可能冲突：与 ", "Potential conflict with ")) + PlaysetDisplayModName(otherMod, otherId) + L("（对方声明）", " (declared by other mod)");
                if (noteKeys.Add("other:" + otherId)) conflictNotes.Add(text);
            }

            // 紧凑标签头：只显示名称与启用勾选；单击名称后再展开详细信息（类似 PCL2 模组列表）。
            var nameText = new TextBlock
            {
                Text = modName,
                FontSize = 14.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = PlaysetBrush("#F7F1E4"),
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            };
            var nameHit = new Border
            {
                Background = Brushes.Transparent,
                Cursor = Cursors.Hand,
                Padding = new Thickness(0, 2, 8, 2),
                Child = nameText,
                ToolTip = L("单击名称显示或隐藏详情", "Click a name to toggle details")
            };

            var toggle = new CheckBox
            {
                IsChecked = mod.Enabled,
                Content = "",
                Foreground = PlaysetBrush(mod.Enabled ? "#BFE8D0" : "#D6D2C7"),
                VerticalAlignment = VerticalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(8, 0, 0, 0),
                Cursor = Cursors.Hand,
                ToolTip = mod.Enabled ? L("已启用，取消勾选可禁用", "Enabled. Uncheck to disable.") : L("已禁用，勾选可启用", "Disabled. Check to enable.")
            };
            if (string.IsNullOrWhiteSpace(modId))
            {
                toggle.IsEnabled = false;
                toggle.ToolTip = L("缺少 ID，无法启用或禁用。请重新安装或回滚整合包。", "Missing ID. Reinstall the mod.");
            }
            else if (duplicateId)
            {
                toggle.IsEnabled = false;
                toggle.ToolTip = L("当前整合包有多个相同 ID 的条目，请先移除后重新安装或回滚整合包。", "Duplicate ID. Resolve it first.");
            }
            else
            {
                string toggleId = modId;
                string toggleName = modName;
                toggle.Click += (_, _) =>
                {
                    bool wantEnabled = toggle.IsChecked == true;
                    Run(
                        () => M.Toggle(toggleId, wantEnabled),
                        (wantEnabled ? L("已启用模组“", "Enabled “") : L("已禁用模组“", "Disabled “")) + toggleName + "”");
                };
            }

            var header = new Grid();
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(nameHit, 0);
            Grid.SetColumn(toggle, 1);
            header.Children.Add(nameHit);
            header.Children.Add(toggle);

            var detailNodes = new List<UIElement>();
            detailNodes.Add(PlaysetWrapText(L("版本：", "Version: ") + modVersion + L("　｜　作者：", " · Author: ") + PlaysetDash(mod.Author, L("未填写", "Not specified")), 13, "#CFC8B8"));
            detailNodes.Add(PlaysetFold(L("技术信息（ID）", "Technical details (ID)"), PlaysetWrapText("ID：" + PlaysetDash(mod.Id, L("未填写", "Not specified")), 12.5, "#A9B5AD")));
            string modDescription = PlaysetIsLegacyMod(mod)
                ? L("开始管理之前装好的模组。", "Installed before DMM setup.")
                : (string.IsNullOrWhiteSpace(mod.Description) ? L("暂无描述", "No description") : mod.Description);
            detailNodes.Add(PlaysetWrapText(L("描述：", "Description: ") + modDescription, 13, "#C9C4B8"));

            var tagNodes = new List<UIElement>();
            tagNodes.Add(Txt(L("标签：", "Tags: "), 12.5, "#A9B5AD"));
            if (tags.Length == 0)
            {
                tagNodes.Add(Txt(L("无", "None"), 12.5, "#9FB3A8"));
            }
            else
            {
                foreach (string tag in tags)
                {
                    string tagLabel = string.Equals(tag, "legacy", StringComparison.OrdinalIgnoreCase) ? L("原有模组", "Existing mod") : tag;
                    tagNodes.Add(PlaysetChip(tagLabel, "#243A31", "#BFE0CE"));
                }
            }
            detailNodes.Add(Row(tagNodes.ToArray()));

            var conflictNodes = new List<UIElement>();
            conflictNodes.Add(Txt(L("声明冲突：", "Declared conflicts: "), 12.5, "#A9B5AD"));
            if (declared.Length == 0)
            {
                conflictNodes.Add(Txt(L("无", "None"), 12.5, "#9FB3A8"));
            }
            else
            {
                foreach (string conflict in declared) conflictNodes.Add(PlaysetChip(conflict, "#3A2321", "#F0B4AA"));
            }
            detailNodes.Add(Row(conflictNodes.ToArray()));
            foreach (string note in conflictNotes)
            {
                detailNodes.Add(PlaysetWrapText(L("冲突提示：", "Conflicts: ") + note, 12.5, mod.Enabled ? "#F3B0A6" : "#E8D29A"));
            }

            var dependencies = mod.Dependencies ?? new Dictionary<string, string>();
            var depPairs = dependencies
                .Where(kv => !string.IsNullOrWhiteSpace(kv.Key))
                .OrderBy(kv => kv.Key, StringComparer.Ordinal)
                .ToList();
            if (depPairs.Count > 0)
            {
                var depParts = depPairs
                    .Select(kv => kv.Key + " " + (string.IsNullOrWhiteSpace(kv.Value) ? "*" : kv.Value))
                    .ToList();
                var missingDeps = depPairs
                    .Where(kv => !enabledById.ContainsKey(kv.Key))
                    .Select(kv => kv.Key)
                    .ToList();
                string depText = L("依赖：", "Dependencies: ") + string.Join("；", depParts);
                if (missingDeps.Count > 0)
                    depText += L("　（当前未启用：", " (inactive: ") + string.Join("、", missingDeps) + "）";
                detailNodes.Add(PlaysetWrapText(depText, 12.5, missingDeps.Count > 0 ? "#E8D29A" : "#B9C8BE"));
            }

            Button uninstallBtn = Btn(L("从整合包移除", "Remove"), () =>
            {
                if (!Confirm(L("确认将“", "Remove “") + modName + L("”从当前整合包移除？\n只影响当前整合包；MOD库仍保留该模组，之后可以重新添加。存档不会被改动。", "” from this playset? The library copy will be kept."))) return;
                Run(() => M.Uninstall(modId), L("已从整合包移除“", "Removed “") + modName + L("”（MOD库仍保留）", "” (library copy kept)"));
            });
            uninstallBtn.IsEnabled = !string.IsNullOrWhiteSpace(modId);
            if (!uninstallBtn.IsEnabled) uninstallBtn.ToolTip = L("缺少 ID，无法从整合包移除。", "Missing ID. Cannot remove.");
            detailNodes.Add(Row(uninstallBtn));

            if (duplicateId)
            {
                detailNodes.Add(PlaysetWrapText(L("检测到重复 ID，请先移除该条目或回滚整合包后再启用或禁用。", "Duplicate ID. Remove the duplicate or restore a backup."), 12.5, "#E8D29A"));
            }

            StackPanel detailPanel = Stack(detailNodes.ToArray());
            bool expanded = string.Equals(_playsetExpandedModKey, itemKey, StringComparison.Ordinal);
            detailPanel.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
            if (expanded) nameText.Foreground = PlaysetBrush("#F3D9A4");
            nameHit.MouseLeftButtonUp += (_, e) =>
            {
                e.Handled = true;
                bool nowExpanded = !string.Equals(_playsetExpandedModKey, itemKey, StringComparison.Ordinal);
                _playsetExpandedModKey = nowExpanded ? itemKey : "";
                detailPanel.Visibility = nowExpanded ? Visibility.Visible : Visibility.Collapsed;
                nameText.Foreground = PlaysetBrush(nowExpanded ? "#F3D9A4" : "#F7F1E4");
            };

            var cardBody = new StackPanel { Orientation = Orientation.Vertical };
            cardBody.Children.Add(header);
            detailPanel.Margin = new Thickness(0, 8, 0, 0);
            cardBody.Children.Add(detailPanel);
            Border card = Card(cardBody);
            card.Padding = new Thickness(12, 7, 12, 7);
            card.CornerRadius = new CornerRadius(9);
            card.Margin = new Thickness(0, 0, 0, 6);

            string searchText = string.Join("\n", new[]
            {
                modName,
                mod.Id ?? "",
                mod.Name ?? "",
                mod.Version ?? "",
                mod.Author ?? "",
                mod.Description ?? "",
                string.Join(" ", tags),
                string.Join(" ", declared),
                string.Join(" ", depPairs.Select(kv => kv.Key + " " + (kv.Value ?? ""))),
                mod.Enabled ? L("已启用 enabled", "enabled") : L("已禁用 disabled", "disabled")
            });
            cardEntries.Add((card, searchText, tags, mod.Enabled));
            cardNodes.Add(card);
        }

        TextBlock matchCountText = Txt("", 12.5, "#9FB3A8");
        Border noMatchCard = Card(PlaysetWrapText(L("没有符合条件的模组，请调整筛选。", "No matches. Adjust your filters."), 13, "#C9C4B8"));
        noMatchCard.Visibility = Visibility.Collapsed;

        Border noModsCard = Card(PlaysetWrapText(L("当前整合包还没有模组。可从上方导入，或到 MOD库添加。", "Import a mod or add one from the library."), 13, "#C9C4B8"));
        if (cardEntries.Count > 0) noModsCard.Visibility = Visibility.Collapsed;

        // ---- 筛选栏 ----
        var stateButtons = new List<(Button Button, string Value)>();
        var tagButtons = new List<(Button Button, string Value)>();
        TextBox searchBox = PlaysetInput(_playsetQuery);
        searchBox.Margin = new Thickness(0, 0, 0, 8);

        void ApplyFilter()
        {
            string query = (_playsetQuery ?? "").Trim();
            string state = _playsetState ?? "all";
            string tag = _playsetTag ?? "";
            int matched = 0;
            foreach (var entry in cardEntries)
            {
                bool stateOk = state == "all"
                    || (state == "enabled" && entry.Enabled)
                    || (state == "disabled" && !entry.Enabled);
                bool tagOk = tag.Length == 0
                    || entry.Tags.Any(t => string.Equals(t, tag, StringComparison.OrdinalIgnoreCase));
                bool queryOk = query.Length == 0
                    || entry.Search.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;
                bool visible = stateOk && tagOk && queryOk;
                entry.Card.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
                if (visible) matched++;
            }
            noMatchCard.Visibility = (cardEntries.Count > 0 && matched == 0) ? Visibility.Visible : Visibility.Collapsed;
            matchCountText.Text = cardEntries.Count == 0
                ? L("当前整合包没有模组。", "No mods.")
                : L("显示 ", "Showing ") + matched + " / " + cardEntries.Count + L(" 个模组", " mods");
        }

        void UpdateFilterStyles()
        {
            foreach (var item in stateButtons)
                PlaysetSetFilterStyle(item.Button, string.Equals(item.Value, _playsetState, StringComparison.Ordinal));
            foreach (var item in tagButtons)
                PlaysetSetFilterStyle(item.Button, string.Equals(item.Value, _playsetTag, StringComparison.OrdinalIgnoreCase));
        }

        Button MakeStateButton(string label, string value)
        {
            Button button = PlaysetFilterButton(label, string.Equals(_playsetState, value, StringComparison.Ordinal), () =>
            {
                _playsetState = value;
                UpdateFilterStyles();
                ApplyFilter();
            });
            stateButtons.Add((button, value));
            return button;
        }

        var stateNodes = new List<UIElement>();
        stateNodes.Add(MakeStateButton(L("全部状态", "All states"), "all"));
        stateNodes.Add(MakeStateButton(L("已启用", "Enabled"), "enabled"));
        stateNodes.Add(MakeStateButton(L("已禁用", "Disabled"), "disabled"));

        var filterNodes = new List<UIElement>();
        filterNodes.Add(Txt(L("筛选", "Filters"), 15, "#F3D9A4"));
        filterNodes.Add(PlaysetWrapText(L("可按名称、作者、版本、描述等搜索，并可同时使用状态和标签筛选。", "Search by name, author, version or description."), 12.5, "#9FB3A8"));
        filterNodes.Add(searchBox);
        filterNodes.Add(PlaysetWrapText(L("状态", "State"), 12.5, "#A9B5AD"));
        filterNodes.Add(Row(stateNodes.ToArray()));

        if (allTags.Count > 0)
        {
            var tagFilterNodes = new List<UIElement>();
            Button allTagButton = PlaysetFilterButton(L("全部标签", "All tags"), _playsetTag.Length == 0, () =>
            {
                _playsetTag = "";
                UpdateFilterStyles();
                ApplyFilter();
            });
            tagButtons.Add((allTagButton, ""));
            tagFilterNodes.Add(allTagButton);
            foreach (string tag in allTags)
            {
                string tagValue = tag;
                string tagLabel = string.Equals(tagValue, "legacy", StringComparison.OrdinalIgnoreCase) ? L("原有模组", "Existing mod") : tagValue;
                Button tagButton = PlaysetFilterButton(tagLabel, string.Equals(_playsetTag, tagValue, StringComparison.OrdinalIgnoreCase), () =>
                {
                    _playsetTag = tagValue;
                    UpdateFilterStyles();
                    ApplyFilter();
                });
                tagButtons.Add((tagButton, tagValue));
                tagFilterNodes.Add(tagButton);
            }
            filterNodes.Add(PlaysetWrapText(L("标签", "Tags"), 12.5, "#A9B5AD"));
            filterNodes.Add(Row(tagFilterNodes.ToArray()));
        }
        else
        {
            filterNodes.Add(PlaysetWrapText(L("标签：当前没有可筛选的标签。", "No tags available."), 12.5, "#9FB3A8"));
        }
        filterNodes.Add(matchCountText);

        searchBox.TextChanged += (_, _) =>
        {
            _playsetQuery = searchBox.Text ?? "";
            ApplyFilter();
        };

        page.Add(Card(Stack(filterNodes.ToArray())));
        page.Add(Stack(cardNodes.ToArray()));
        page.Add(noModsCard);
        page.Add(noMatchCard);

        ApplyFilter();
        return Stack(page.ToArray());
    }

    // ---------------------------------------------------------------------
    // MOD库（已下载的 mod）
    // ---------------------------------------------------------------------

    private UIElement StorePage()
    {
        var page = new List<UIElement>();
        page.Add(Txt(L("MOD库", "MOD Library"), 24, "#F5EFE2"));
        page.Add(PlaysetWrapText(L("想暂时不用？去“MOD”取消勾选。想从库里删掉？在这里找到对应版本，点“删除”。", "Disable mods on the MOD page. Manage stored versions here."), 13, "#C9C4B8"));
        page.Add(Row(Btn(L("刷新", "Refresh"), () => RefreshView())));

        if (!M.S.Managed)
        {
            page.Add(Card(Stack(
                Txt(L("还没开始管理游戏", "Not managed"), 17, "#F5EFE2"),
                PlaysetWrapText(L("去“设置”点“开始管理”，就可以往库里添加模组了。", "Start managing the game in Settings to add mods."), 13, "#C9C4B8"),
                Row(
                    Btn(L("去设置", "Settings"), () => ShowPage("settings"), true),
                    Btn(L("查看 MOD", "View MOD"), () => ShowPage("mods"))
                )
            )));
            return Stack(page.ToArray());
        }

        Profile? active = null;
        string activeError = "";
        try
        {
            active = M.Current();
        }
        catch (Exception ex)
        {
            activeError = L("读取当前整合包失败：", "Cannot read playset: ") + ex.Message;
        }

        if (activeError.Length > 0)
        {
            page.Add(Card(Stack(
                Txt(L("无法读取当前整合包", "Cannot read playset"), 16, "#F3B0A6"),
                PlaysetWrapText(activeError, 13, "#F3B0A6"),
                Row(Btn(L("重试刷新", "Retry"), () => RefreshView(), true), Btn(L("前往整合包页", "Playsets"), () => ShowPage("profiles")))
            )));
            return Stack(page.ToArray());
        }

        if (active is null)
        {
            page.Add(Card(Stack(
                Txt(L("当前没有活动整合包", "No active playset"), 16, "#F3D9A4"),
                PlaysetWrapText(L("请先到“整合包”页创建、切换或恢复一个整合包，然后再使用 MOD库。", "Create or select a playset first."), 13, "#C9C4B8"),
                Row(Btn(L("前往整合包页", "Playsets"), () => ShowPage("profiles"), true), Btn(L("刷新", "Refresh"), () => RefreshView()))
            )));
            return Stack(page.ToArray());
        }

        List<Mod> downloaded = new List<Mod>();
        string storeError = "";
        try
        {
            downloaded = M.LibraryItems() ?? new List<Mod>();
        }
        catch (Exception ex)
        {
            storeError = L("读取 MOD库失败：", "Cannot read library: ") + ex.Message;
        }

        string activeProfileName = active.Name ?? "";
        List<Mod> activeMods = active.Mods ?? new List<Mod>();
        int enabledCount = activeMods.Count(m => m != null && m.Enabled);
        page.Add(Card(Stack(
            Row(Btn(L("导入 ZIP", "Import ZIP"), () => ImportMod(true), true), Btn(L("导入文件夹", "Import folder"), () => ImportMod(false))),
            PlaysetWrapText(L("当前整合包：", "Active playset: ") + PlaysetDash(activeProfileName, L("（未命名）", "(untitled)")) + L("　｜　已启用 ", " · Enabled: ") + enabledCount + L(" / 共 ", " / ") + activeMods.Count + L(" 个模组　｜　MOD库 ", " mods · Library: ") + downloaded.Count + L(" 个版本", " versions"), 13.5, "#ECEAE3")
        )));

        var storeNodes = new List<UIElement>();
        if (storeError.Length > 0)
        {
            storeNodes.Add(Card(PlaysetWrapText(storeError, 13, "#F3B0A6")));
        }
        else
        {
            var storeGroups = downloaded
                .Where(sm => sm is not null && !string.IsNullOrWhiteSpace(sm.Id) && !string.IsNullOrWhiteSpace(sm.Version))
                .GroupBy(sm => sm.Id ?? "", StringComparer.OrdinalIgnoreCase)
                .OrderBy(g => g.Select(v => PlaysetDisplayModName(v, "")).FirstOrDefault(n => n.Length > 0) ?? g.Key, StringComparer.OrdinalIgnoreCase)
                .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (storeGroups.Count == 0)
            {
                storeNodes.Add(Card(PlaysetWrapText(L("还没有模组。选一个下载好的 ZIP 文件就能开始。", "Select a ZIP or mod folder to get started."), 13, "#C9C4B8")));
            }
            else
            {
                var storeCards = new List<UIElement>();
                foreach (var group in storeGroups)
                {
                    string groupId = group.Key;
                    string groupName = groupId == Manager.DmfAdapterId ? L("DMF 联机框架", "DMF Multiplayer") : group
                        .Select(v => v is null ? "" : PlaysetDisplayModName(v, ""))
                        .FirstOrDefault(n => n.Length > 0) ?? "";
                    if (groupName.Length == 0) groupName = groupId;
                    var groupLines = new List<UIElement>();
                    TextBlock groupTitle = Txt(groupName, 16, "#F7F1E4");
                    groupTitle.ToolTip = "ID：" + groupId;
                    groupLines.Add(groupTitle);

                    foreach (Mod sm in group.OrderBy(v => v.Version ?? "", StringComparer.Ordinal))
                    {
                        if (sm is null) continue;
                        string ver = sm.Version ?? "";
                        string displayName = PlaysetDisplayModName(sm, groupName);
                        Mod? inProfile = activeMods.FirstOrDefault(m => m is not null && string.Equals(m.Id ?? "", sm.Id ?? "", StringComparison.OrdinalIgnoreCase));

                        var rowNodes = new List<UIElement>();
                        rowNodes.Add(PlaysetChip("v" + PlaysetDash(ver, "?"), "#2B2F27", "#E7C57A"));
                        if (!string.IsNullOrWhiteSpace(sm.Author))
                            rowNodes.Add(PlaysetWrapText(sm.Author, 13, "#D6D2C7"));
                        bool oldInstaller = groupId == Manager.DmfAdapterId &&
                            Directory.Exists(Path.Combine(M.L.Payload(sm), "Payload", "BepInEx", "plugins"));
                        bool duplicateCapture = groupId == PlaysetLegacyModId &&
                            activeMods.Any(m => m.Id == Manager.DmfAdapterId && m.Sha256 == sm.Sha256);
                        if (oldInstaller)
                        {
                            rowNodes.Add(PlaysetChip(L("旧版导入记录", "Legacy import"), "#392E1D", "#F3D9A4"));
                            if (inProfile == null || inProfile.Version == ver)
                                rowNodes.Add(Btn(L("修复并添加 DMF", "Repair and add DMF"), () =>
                                {
                                    if (!Confirm(L("用原来的安装包重新识别 DMF？\n只添加联机插件，不运行安装脚本。已有的相同插件会合并。", "Rescan the original DMF package and add it to this playset?"))) return;
                                    Run(() => M.RepairDmfInstaller(sm), L("已修复 DMF 并加入当前整合包", "DMF repaired and added."));
                                }));
                        }
                        else if (duplicateCapture)
                            rowNodes.Add(PlaysetChip(L("已合并到 DMF", "Merged into DMF"), "#1F3A2E", "#9FE0BC"));
                        else if (inProfile is not null && string.Equals(inProfile.Version ?? "", ver, StringComparison.Ordinal))
                        {
                            string stateText = inProfile.Enabled ? L("已启用", "Enabled") : L("已禁用", "Disabled");
                            rowNodes.Add(PlaysetChip(L("已在整合包（", "In playset (") + stateText + "）", inProfile.Enabled ? "#1F3A2E" : "#2A2F2D", inProfile.Enabled ? "#9FE0BC" : "#B9BDB8"));
                        }
                        else
                        {
                            string label;
                            string confirmText;
                            string successText;
                            if (inProfile is null)
                            {
                                label = L("加入整合包", "Add to playset");
                                confirmText = L("将“", "Add “") + displayName + "” " + ver + L(" 加到当前整合包并启用？", " to this playset and enable it?");
                                successText = L("已加入当前整合包并启用“", "Added and enabled “") + displayName + "”";
                            }
                            else
                            {
                                label = L("切换到该版本…", "Switch version…");
                                confirmText = L("确认将“", "Remove “") + PlaysetDisplayModName(inProfile, displayName) + L("”从版本 ", "” from version ") + PlaysetDash(inProfile.Version, "?") + L(" 切换到版本 ", " to version ") + ver + L("？\n将从 MOD库重新导入并重建当前整合包；请先完全退出游戏。", "? This reimports from the library and rebuilds the playset.");
                                successText = L("已切换“", "Switched “") + displayName + L("”到版本 ", "” to version ") + ver;
                            }
                            Mod target = sm;
                            rowNodes.Add(Btn(label, () =>
                            {
                                if (!Confirm(confirmText)) return;
                                Run(() => PlaysetInstallStoreVersion(target), successText);
                            }));
                        }
                        Mod deleteTarget = sm;
                        string deleteDisplayName = displayName;
                        string deleteVersion = ver;
                        bool deleteUsedByActive = activeMods.Any(m => m is not null
                            && string.Equals(m.Id ?? "", sm.Id ?? "", StringComparison.OrdinalIgnoreCase)
                            && string.Equals(m.Version ?? "", ver, StringComparison.OrdinalIgnoreCase));
                        string deleteConfirm = L("从 MOD 库删除“", "Delete from library: “") + deleteDisplayName + "” " + deleteVersion + "？\n"
                            + (deleteUsedByActive ? L("也会从当前整合包“", "Also remove from “") + activeProfileName + L("”移除。\n", "”.\n") : "")
                            + L("这个版本会移入备份，其他版本和存档不变。其他整合包还在用时会停止删除。", "This version moves to backup. Other versions and saves are unchanged.");
                        Button deleteButton = Btn(L("删除", "Delete"), () =>
                        {
                            if (!Confirm(deleteConfirm)) return;
                            Run(() => M.DeleteLibraryVersion(deleteTarget, activeProfileName), L("已从 MOD库删除“", "Deleted from library: “") + deleteDisplayName + L("”版本 ", "” version ") + deleteVersion);
                        });
                        deleteButton.ToolTip = L("从 MOD库删除这个版本…", "Delete version…");
                        rowNodes.Add(deleteButton);
                        groupLines.Add(Row(rowNodes.ToArray()));
                    }
                    storeCards.Add(Card(Stack(groupLines.ToArray())));
                }
                storeNodes.Add(Stack(storeCards.ToArray()));
            }
        }
        page.Add(Stack(storeNodes.ToArray()));
        return Stack(page.ToArray());
    }

    // ---------------------------------------------------------------------
    // 整合包页
    // ---------------------------------------------------------------------

    private UIElement ProfilesPage()
    {
        var page = new List<UIElement>();
        page.Add(Txt(L("整合包", "Playsets"), 24, "#F5EFE2"));
        page.Add(PlaysetWrapText(L("整合包保存一组模组的版本与启用状态。切换、删除或回滚会重建游戏内容；操作前请完全退出游戏。", "Playsets save mod versions and enabled states. Exit Darkwood before switching."), 13, "#C9C4B8"));

        if (!M.S.Managed)
        {
            page.Add(Card(Stack(
                Txt(L("还没开始管理游戏", "Not managed"), 17, "#F5EFE2"),
                PlaysetWrapText(L("先去“设置”点“开始管理”，就可以创建和切换整合包了。", "Start managing Darkwood in Settings to create playsets."), 13, "#C9C4B8"),
                Row(Btn(L("去设置", "Settings"), () => ShowPage("settings"), true))
            )));
            return Stack(page.ToArray());
        }

        string activeName = M.S.Active ?? "";
        string previousName = M.S.Previous ?? "";
        List<Profile> profiles = new List<Profile>();
        string profilesError = "";
        try
        {
            profiles = Profiles.List(M.L) ?? new List<Profile>();
        }
        catch (Exception ex)
        {
            profilesError = L("读取整合包列表失败：", "Cannot list playsets: ") + ex.Message;
        }

        if (profilesError.Length > 0)
        {
            page.Add(Card(Stack(
                Txt(L("无法读取整合包列表", "Cannot list playsets"), 16, "#F3B0A6"),
                PlaysetWrapText(profilesError, 13, "#F3B0A6"),
                Row(Btn(L("重试刷新", "Retry"), () => RefreshView(), true))
            )));
            return Stack(page.ToArray());
        }

        var currentNodes = new List<UIElement>();
        currentNodes.Add(Txt(L("当前状态", "Status"), 15, "#F3D9A4"));
        currentNodes.Add(PlaysetWrapText(
            L("当前整合包：", "Active playset: ") + (string.IsNullOrWhiteSpace(activeName) ? L("（未设置）", "(not set)") : activeName)
            + L("　｜　上一整合包：", " · Previous: ") + (string.IsNullOrWhiteSpace(previousName) ? L("无", "None") : previousName),
            13.5, "#ECEAE3"));

        var currentActions = new List<UIElement>();
        currentActions.Add(Btn(L("新建空整合包…", "New playset…"), () => PlaysetCreateProfile(null), true));
        if (!string.IsNullOrWhiteSpace(previousName))
        {
            string previousTarget = previousName;
            currentActions.Add(Btn(L("恢复上一整合包“", "Restore “") + previousTarget + "”…", () =>
            {
                if (!Confirm(L("确认恢复上一整合包“", "Restore “") + previousTarget + L("”？\n将切换并重建游戏内容；请先完全退出游戏。", "”? This rebuilds game content. Exit Darkwood first."))) return;
                Run(() => M.RestorePrevious(), L("已恢复上一整合包“", "Restored “") + previousTarget + "”");
            }));
        }
        currentNodes.Add(Row(currentActions.ToArray()));
        page.Add(Card(Stack(currentNodes.ToArray())));

        page.Add(Txt(L("全部整合包（", "All playsets (") + profiles.Count + "）", 16, "#F3D9A4"));
        if (profiles.Count == 0)
        {
            page.Add(Card(PlaysetWrapText(L("还没有任何整合包。可点击“新建空整合包”创建。", "Create an empty playset to begin."), 13, "#C9C4B8")));
        }
        else
        {
            var profileCards = new List<UIElement>();
            foreach (Profile profile in profiles)
            {
                if (profile is null) continue;
                string name = profile.Name ?? "";
                bool isActive = !string.IsNullOrWhiteSpace(activeName) && string.Equals(name, activeName, StringComparison.OrdinalIgnoreCase);
                bool isPrevious = !string.IsNullOrWhiteSpace(previousName) && string.Equals(name, previousName, StringComparison.OrdinalIgnoreCase);
                List<Mod> mods = profile.Mods ?? new List<Mod>();
                int total = mods.Count;
                int enabled = mods.Count(m => m is not null && m.Enabled);

                var cardNodes = new List<UIElement>();

                var headerNodes = new List<UIElement>();
                headerNodes.Add(Txt(PlaysetDash(name, L("（未命名）", "(untitled)")), 18, "#F7F1E4"));
                if (isActive) headerNodes.Add(PlaysetChip(L("当前整合包", "Active playset"), "#3B2F16", "#F3D9A4"));
                if (isPrevious) headerNodes.Add(PlaysetChip(L("上一整合包", "Previous"), "#1F3140", "#BBD7EA"));
                headerNodes.Add(PlaysetChip(L("启用 ", "Enabled: ") + enabled + L(" / 共 ", " / ") + total, "#1F3A2E", "#9FE0BC"));
                cardNodes.Add(Row(headerNodes.ToArray()));

                string enabledNames = string.Join("、", mods
                    .Where(m => m is not null && m.Enabled)
                    .Select(m => PlaysetDisplayModName(m, PlaysetDash(m.Id, "")))
                    .Where(s => s.Length > 0)
                    .ToArray());
                cardNodes.Add(PlaysetWrapText(enabledNames.Length > 0 ? L("已启用：", "Enabled: ") + enabledNames : L("已启用：无（空整合包或全部禁用）", "No enabled mods"), 13, "#C9C4B8"));

                var actionNodes = new List<UIElement>();
                if (!isActive)
                {
                    string switchName = name;
                    int switchEnabled = enabled;
                    actionNodes.Add(Btn(L("切换到此整合包…", "Switch…"), () =>
                    {
                        if (!Confirm(L("确认切换到整合包“", "Switch to “") + switchName + L("”？\n将按该整合包重建游戏内容（启用 ", "”? Rebuild game content with ") + switchEnabled + L(" 个模组）；请先完全退出游戏。", " enabled mods. Exit Darkwood first."))) return;
                        Run(() => M.Switch(switchName), L("已切换到整合包“", "Switched to “") + switchName + "”");
                    }));
                }

                string copySource = name;
                actionNodes.Add(Btn(L("复制为新整合包…", "Duplicate…"), () => PlaysetCreateProfile(copySource)));

                string deleteName = name;
                Button deleteBtn = Btn(L("删除整合包…", "Delete…"), () =>
                {
                    if (!Confirm(L("确认删除整合包“", "Delete “") + deleteName + L("”？\n它会移入备份，之后可在“整合包备份与回滚”恢复；MOD库不受影响。", "”? It will move to backups and can be restored later."))) return;
                    Run(() => M.Delete(deleteName), L("已删除整合包“", "Deleted “") + deleteName + L("”（已移入备份）", "” (backed up)"));
                });
                bool protectedProfile = isActive || isPrevious;
                deleteBtn.IsEnabled = !protectedProfile;
                if (protectedProfile) deleteBtn.ToolTip = L("当前整合包和上一整合包不能删除。", "Cannot delete active or previous playsets.");
                actionNodes.Add(deleteBtn);
                cardNodes.Add(Row(actionNodes.ToArray()));

                if (protectedProfile)
                {
                    cardNodes.Add(PlaysetWrapText(L("当前整合包和上一整合包不能删除，请先切换到其他整合包。", "Switch playsets before deleting this one."), 12, "#9FB3A8"));
                }

                profileCards.Add(Card(Stack(cardNodes.ToArray())));
            }
            page.Add(Stack(profileCards.ToArray()));
        }

        page.Add(Txt(L("整合包备份与回滚", "Playset backups"), 16, "#F3D9A4"));
        page.Add(PlaysetWrapText(L("删除或回滚整合包前会自动备份。回滚会用备份替换同名整合包并启用；MOD库不受影响，请先完全退出游戏。", "Deleting or rolling back creates a backup. Restoring replaces the matching playset."), 12.5, "#9FB3A8"));

        List<ProfileBackup> history = new List<ProfileBackup>();
        string historyError = "";
        try
        {
            history = Profiles.History(M.L) ?? new List<ProfileBackup>();
        }
        catch (Exception ex)
        {
            historyError = L("读取整合包备份历史失败：", "Cannot list backups: ") + ex.Message;
        }

        if (historyError.Length > 0)
        {
            page.Add(Card(Stack(
                PlaysetWrapText(historyError, 13, "#F3B0A6"),
                Row(Btn(L("重试刷新", "Retry"), () => RefreshView()))
            )));
        }
        else if (history.Count == 0)
        {
            page.Add(Card(PlaysetWrapText(L("还没有整合包备份。删除整合包或回滚后会自动生成备份。", "No backups yet. Deleting or restoring a playset creates one."), 13, "#C9C4B8")));
        }
        else
        {
            var historyCards = new List<UIElement>();
            foreach (ProfileBackup backup in history)
            {
                if (backup is null) continue;
                string backupId = backup.Id ?? "";
                string backupName = backup.Name ?? "";
                string when = backup.CreatedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

                var historyNodes = new List<UIElement>();
                var historyHeader = new List<UIElement>();
                historyHeader.Add(Txt(L("备份时间 ", "Backup: ") + when, 14, "#ECEAE3"));
                historyHeader.Add(PlaysetChip(L("整合包 ", "Playset: ") + PlaysetDash(backupName, L("（未知）", "(unknown)")), "#24303A", "#BFD5E6"));
                historyNodes.Add(Row(historyHeader.ToArray()));
                historyNodes.Add(PlaysetFold(L("技术信息（备份标识）", "Technical details"), PlaysetWrapText(L("备份标识：", "Backup ID: ") + PlaysetDash(backupId, L("（未知）", "(unknown)")), 12, "#9FB3A8")));

                string rollbackId = backupId;
                string rollbackName = backupName;
                string rollbackWhen = when;
                historyNodes.Add(Row(Btn(L("回滚到此备份…", "Restore…"), () =>
                {
                    if (!Confirm(L("确认将整合包“", "Restore “") + rollbackName + L("”回滚到 ", "” from ") + rollbackWhen + L(" 的备份？\n当前同名整合包会先自动备份，再替换并启用；MOD库不受影响。请先完全退出游戏。", "? The existing playset will be backed up first."))) return;
                    Run(() => M.Rollback(rollbackId), L("已回滚整合包“", "Restored “") + rollbackName + L("”到 ", "” from ") + rollbackWhen + L(" 的备份", " backup"));
                })));
                historyCards.Add(Card(Stack(historyNodes.ToArray())));
            }
            page.Add(Stack(historyCards.ToArray()));
        }

        return Stack(page.ToArray());
    }

    // ---------------------------------------------------------------------
    // 导入（ZIP / 文件夹）
    // ---------------------------------------------------------------------

    private void ImportMod(bool zip, string? dropped=null)
    {
        string? source;
        try
        {
            source = dropped ?? (zip ? Pick(L("ZIP 压缩包 (*.zip)|*.zip", "ZIP archives (*.zip)|*.zip")) : Folder());
        }
        catch (Exception ex)
        {
            string label = zip ? L("选择 ZIP 压缩包", "Select ZIP") : L("选择文件夹", "Select folder");
            Run(() => { throw new InvalidOperationException(L("打开", "Open ") + label + L("对话框失败：", " dialog failed: ") + ex.Message, ex); }, "");
            return;
        }
        if (string.IsNullOrWhiteSpace(source)) return;
        string sourcePath = source;

        Preview? preview = null;
        bool gotPreview = false;
        Run(() =>
        {
            Preview inspected = M.Preview(sourcePath);
            if (inspected is null) throw new InvalidOperationException(L("导入预览为空：", "Empty import preview: ") + sourcePath);
            preview = inspected;
            gotPreview = true;
        }, L("导入预览已生成，请核对后确认", "Review before importing."));
        if (!gotPreview || preview is null) return;

        try
        {
            Preview draft;
            bool enabled;
            string displayName;
            if (!PlaysetShowImportDialog(preview, out draft, out enabled, out displayName)) return;
            // The import preview explains identical DMF captures before confirmation.

            string activeProfile = M.S.Active ?? "";
            string success = (enabled ? L("已导入并启用“", "Imported and enabled “") : L("已导入并禁用“", "Imported and disabled “")) + displayName + "”"
                + (string.IsNullOrWhiteSpace(activeProfile) ? "" : L("（整合包“", " (playset “") + activeProfile + "”）");
            Run(() => M.InstallForProfile(draft, enabled, activeProfile), success);
        }
        finally { Packages.DiscardMarketPreview(preview); }
    }

    // 模态预览：受信任提示、元数据摘要、手工 ID/名称/版本映射、文件路径清单。
    private bool PlaysetShowImportDialog(Preview preview, out Preview draft, out bool enabled, out string displayName)
    {
        draft = preview;
        enabled = true;
        displayName = "";

        Mod mod = preview.Mod;
        if (mod is null) throw new InvalidOperationException(L("导入预览缺少模组元数据，无法显示映射对话框。", "Missing mod metadata."));
        displayName = PlaysetDisplayModName(mod, PlaysetDash(mod.Id, L("未命名模组", "Untitled mod")));
        bool legacyMerge = PlaysetPreviewIndicatesLegacyMerge(preview, M.Current()?.Mods ?? new List<Mod>());

        Preview resultDraft = preview;
        bool resultEnabled = true;
        string resultName = displayName;
        bool confirmed = false;

        var dlg = new Window
        {
            Title = L("导入预览", "Import preview"),
            Owner = this,
            Width = 740,
            Height = 700,
            MinWidth = 560,
            MinHeight = 520,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.CanResize,
            ShowInTaskbar = false,
            Background = PlaysetBrush("#121A17"),
            Foreground = PlaysetBrush("#ECEAE3"),
            FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI, Arial"),
            UseLayoutRounding = true
        };
        // 复用主窗口已建立的深色控件样式，避免模态对话框退回到系统默认浅色控件。
        if (TryFindResource(typeof(Button)) is Style shellButtonStyle) dlg.Resources[typeof(Button)] = shellButtonStyle;
        if (TryFindResource(typeof(TextBox)) is Style shellTextBoxStyle) dlg.Resources[typeof(TextBox)] = shellTextBoxStyle;
        if (TryFindResource(typeof(CheckBox)) is Style shellCheckBoxStyle) dlg.Resources[typeof(CheckBox)] = shellCheckBoxStyle;
        if (TryFindResource(typeof(ToolTip)) is Style shellToolTipStyle) dlg.Resources[typeof(ToolTip)] = shellToolTipStyle;

        var grid = new Grid { Margin = new Thickness(18) };
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var body = new StackPanel();
        body.Children.Add(Txt(L("导入预览", "Import preview"), 21, "#F5EFE2"));

        TextBlock intro = PlaysetWrapText(L("先核对来源和内容；点击“确认并导入”后，文件才会复制到 MOD库并加入当前整合包。", "Review the source and files before importing."), 13, "#C9C4B8");
        intro.Margin = new Thickness(0, 6, 0, 0);
        body.Children.Add(intro);

        TextBlock hintText = PlaysetWrapText(L("识别提示：", "Note: ") + PlaysetDash(Diagnostic(preview.Hint), L("无", "None")), 13, "#C9D8CF");
        hintText.Margin = new Thickness(0, 6, 0, 0);
        if (preview.NeedsMapping || mod.Id == Manager.DmfAdapterId) body.Children.Add(hintText);

        if (legacyMerge)
        {
            TextBlock mergeText = PlaysetWrapText(L("电脑里已装过相同的 DMF。确认后会合并成一项，不会重复加载。", "Matching DMF installation found. It will be merged."), 13, "#F3D9A4");
            mergeText.Margin = new Thickness(0, 6, 0, 0);
            body.Children.Add(mergeText);
        }

        var trust = new Border
        {
            Background = PlaysetBrush("#332A18"),
            BorderBrush = PlaysetBrush("#B98B3F"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(12, 10, 12, 10),
            Margin = new Thickness(0, 10, 0, 10),
            Child = PlaysetWrapText(L("模组会在游戏里运行代码。只安装你信任的文件，检查通过也不能保证它安全。", "Mods run code in the game. Only install trusted files."), 13, "#F3D9A4")
        };
        body.Children.Add(trust);

        string[] files = preview.Files ?? Array.Empty<string>();
        var chipNodes = new List<UIElement>();
        chipNodes.Add(PlaysetChip(
            preview.NeedsMapping ? L("请补全下方缺少的信息", "Complete the missing fields") : L("已识别，无需手填", "Detected automatically"),
            preview.NeedsMapping ? "#3B2F16" : "#1F3A2E",
            preview.NeedsMapping ? "#F3D9A4" : "#9FE0BC"));
        chipNodes.Add(PlaysetChip(L("文件 ", "Files: ") + files.Length + L(" 个", " files"), "#24303A", "#BFD5E6"));
        body.Children.Add(Row(chipNodes.ToArray()));

        string[] tagValues = (mod.Tags ?? Array.Empty<string>())
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => t.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        string[] conflictValues = (mod.Conflicts ?? Array.Empty<string>())
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Select(c => c.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        string tagsText = tagValues.Length > 0 ? string.Join("、", tagValues) : L("无", "None");
        string conflictsText = conflictValues.Length > 0 ? string.Join("、", conflictValues) : L("无", "None");

        TextBlock metaText = PlaysetWrapText(L("作者：", "Author: ") + PlaysetDash(mod.Author, L("未填写", "Not specified")) + L("　｜　标签：", " · Tags: ") + tagsText + L("　｜　声明冲突：", " · Conflicts: ") + conflictsText, 13, "#D6D2C7");
        metaText.Margin = new Thickness(0, 6, 0, 0);
        if (!string.IsNullOrWhiteSpace(mod.Author) || tagValues.Length != 0 || conflictValues.Length != 0) body.Children.Add(metaText);

        var deps = mod.Dependencies ?? new Dictionary<string, string>();
        var depParts = deps
            .Where(kv => !string.IsNullOrWhiteSpace(kv.Key))
            .OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => kv.Key + " " + (string.IsNullOrWhiteSpace(kv.Value) ? "*" : kv.Value))
            .ToList();
        if (depParts.Count > 0)
        {
            TextBlock depText = PlaysetWrapText(L("依赖：", "Dependencies: ") + string.Join("；", depParts), 12.5, "#B9C8BE");
            depText.Margin = new Thickness(0, 4, 0, 0);
            body.Children.Add(depText);
        }

        if (!string.IsNullOrWhiteSpace(mod.Description))
        {
            TextBlock descText = PlaysetWrapText(L("描述：", "Description: ") + mod.Description, 13, "#C9C4B8");
            descText.Margin = new Thickness(0, 4, 0, 0);
            body.Children.Add(descText);
        }

        body.Children.Add(PlaysetFold(L("技术信息（来源 / SHA256）", "Source / SHA256"),
            PlaysetWrapText(L("来源：", "Source: ") + PlaysetDash(preview.Source, L("（未知）", "(unknown)")), 12, "#9FB3A8"),
            PlaysetWrapText(L("SHA256 校验值：", "SHA256: ") + PlaysetDash(mod.Sha256, L("（无）", "(none)")), 12, "#8FA69A")));

        body.Children.Add(PlaysetFieldLabel(L("手工映射（按需修改）", "Edit metadata")));
        body.Children.Add(PlaysetWrapText(L("ID 和版本会作为文件夹名使用，不能包含路径分隔符、冒号、星号、问号、尖括号、竖线等非法字符；名称显示在界面上。", "ID and version must be valid folder names."), 12, "#9FB3A8"));

        body.Children.Add(PlaysetFieldLabel(L("模组 ID *", "Mod ID *")));
        TextBox idBox = PlaysetInput(mod.Id ?? "");
        body.Children.Add(idBox);

        body.Children.Add(PlaysetFieldLabel(L("名称 *", "Name *")));
        TextBox nameBox = PlaysetInput(mod.Name ?? "");
        body.Children.Add(nameBox);

        body.Children.Add(PlaysetFieldLabel(L("版本 *", "Version *")));
        TextBox versionBox = PlaysetInput(mod.Version ?? "");
        body.Children.Add(versionBox);

        var fileStack = new StackPanel();
        if (files.Length == 0)
        {
            fileStack.Children.Add(PlaysetWrapText(L("（无文件）", "(no files)"), 12.5, "#9FB3A8"));
        }
        else
        {
            foreach (string file in files)
            {
                fileStack.Children.Add(new TextBlock
                {
                    Text = file ?? "",
                    FontFamily = new FontFamily("Consolas, Microsoft YaHei UI"),
                    FontSize = 12.5,
                    Foreground = PlaysetBrush("#D6E0DA"),
                    Margin = new Thickness(0, 2, 0, 0),
                    TextWrapping = TextWrapping.NoWrap
                });
            }
        }
        var fileScroll = new ScrollViewer
        {
            Content = fileStack,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            MaxHeight = 200,
            Padding = new Thickness(10),
            Background = PlaysetBrush("#0E1412")
        };
        body.Children.Add(PlaysetFold(L("文件清单（共 ", "Files (") + files.Length + L(" 个）", ")"), fileScroll));

        var enabledBox = new CheckBox
        {
            Content = L("导入后立即启用", "Enable after import"),
            IsChecked = true,
            Foreground = PlaysetBrush("#ECEAE3"),
            Margin = new Thickness(0, 12, 0, 0),
            VerticalContentAlignment = VerticalAlignment.Center,
            Cursor = Cursors.Hand
        };
        body.Children.Add(enabledBox);

        var scroll = new ScrollViewer
        {
            Content = body,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Background = Brushes.Transparent
        };
        Grid.SetRow(scroll, 0);
        grid.Children.Add(scroll);

        var footer = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
        TextBlock errorText = PlaysetWrapText("", 13, "#F3B0A6");
        errorText.Margin = new Thickness(0, 0, 0, 8);
        errorText.Visibility = Visibility.Collapsed;
        footer.Children.Add(errorText);

        void ShowError(string message)
        {
            errorText.Text = message;
            errorText.Visibility = Visibility.Visible;
        }

        void CloseDialog(bool value)
        {
            try
            {
                dlg.DialogResult = value;
            }
            catch (InvalidOperationException)
            {
                dlg.Close();
            }
        }

        void ConfirmMapping()
        {
            string id = (idBox.Text ?? "").Trim();
            string name = (nameBox.Text ?? "").Trim();
            string version = (versionBox.Text ?? "").Trim();
            if (name.Length == 0)
            {
                ShowError(L("请填写名称后再导入。", "Enter a name."));
                return;
            }
            if (id.Length == 0)
            {
                ShowError(L("请填写 ID 后再导入。", "Enter an ID."));
                return;
            }
            if (version.Length == 0)
            {
                ShowError(L("请填写版本后再导入。", "Enter a version."));
                return;
            }
            try
            {
                Fs.Name(id);
                Fs.Name(version);
            }
            catch (Exception ex)
            {
                ShowError(L("ID 或版本无效：", "Invalid ID or version: ") + ex.Message);
                return;
            }

            Mod mapped = PlaysetCloneMod(mod);
            mapped.Id = id;
            mapped.Name = name;
            mapped.Version = version;
            // 保留预览元数据里的 Enabled，确保复用 store 已有包时声明一致；实际启禁由 Install 参数决定。
            mapped.Enabled = mod.Enabled;

            resultDraft = preview with { Mod = mapped };
            resultEnabled = enabledBox.IsChecked == true;
            resultName = PlaysetDisplayModName(id, name, name);
            confirmed = true;
            CloseDialog(true);
        }

        var buttonNodes = new List<UIElement>();
        Button cancelButton = PlaysetDialogButton(L("取消", "Cancel"), () => CloseDialog(false), false);
        cancelButton.IsCancel = true;
        buttonNodes.Add(cancelButton);
        Button confirmButton = PlaysetDialogButton(L("确认并导入", "Import"), ConfirmMapping, true);
        confirmButton.IsDefault = true;
        buttonNodes.Add(confirmButton);
        var buttonRow = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 0, 0, 0) };
        foreach (UIElement node in buttonNodes) buttonRow.Children.Add(node);
        footer.Children.Add(buttonRow);

        Grid.SetRow(footer, 1);
        grid.Children.Add(footer);
        dlg.Content = grid;

        bool? shown = dlg.ShowDialog();
        if (shown == true && confirmed)
        {
            draft = resultDraft;
            enabled = resultEnabled;
            displayName = resultName;
            return true;
        }
        return false;
    }

    // ---------------------------------------------------------------------
    // 整合包辅助
    // ---------------------------------------------------------------------

    private void PlaysetCreateProfile(string? copyFrom)
    {
        string prompt = copyFrom is null
            ? L("新建空整合包：请输入整合包名称（必须是单个文件夹名，不能包含路径分隔符或非法字符）。", "New playset name (one folder name):")
            : L("复制整合包“", "Duplicate “") + copyFrom + L("”：请输入新整合包名称（必须是单个文件夹名，不能与来源同名）。", "”. Enter a new folder name:");
        string? input = Ask(prompt, "");
        if (input is null) return;
        string name = input.Trim();
        string source = copyFrom ?? "";
        string success = copyFrom is null
            ? L("已新建空整合包“", "Created “") + name + L("”（未自动切换，请在整合包列表中切换）", "” (select it in Playsets)")
            : L("已复制整合包“", "Copied “") + source + L("”为“", "” to “") + name + L("”（未自动切换，请在整合包列表中切换）", "” (select it in Playsets)");
        Run(() => M.Create(name, copyFrom), success);
    }

    // 从 store 已导入版本的原始包（original.zip 或 original 文件夹）重新预览并提交，
    // 将当前整合包中的同 ID 条目切换到目标版本；旧版本保留在 store 中不删除。
    private void PlaysetInstallStoreVersion(Mod target)
    {
        if (target is null) throw new InvalidOperationException(L("要切换的 MOD库版本条目为空，无法定位包路径。", "Missing library entry."));
        string id = target.Id ?? "";
        string version = target.Version ?? "";
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(version))
            throw new InvalidOperationException(L("MOD库模组条目缺少 ID 或 Version，无法切换：ID=", "Missing mod ID or version.") + id + "，Version=" + version);

        string package;
        try
        {
            package = M.L.Package(target);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(L("无法定位 MOD库包“", "Cannot locate “") + id + "@" + version + L("”的路径：", "”: ") + ex.Message, ex);
        }

        string zip = Path.Combine(package, "original.zip");
        string originalDir = Path.Combine(package, "original");
        string source;
        if (File.Exists(zip) && !Directory.Exists(zip))
            source = zip;
        else if (Directory.Exists(originalDir) && !File.Exists(originalDir))
            source = originalDir;
        else
            throw new InvalidOperationException(L("MOD库包“", "Package “") + id + "@" + version + L("”缺少可复导的原始包副本（original.zip 或 original 文件夹）：", "” has no original archive.") + package);

        Preview preview = M.Preview(source);
        if (preview is null || preview.Mod is null)
            throw new InvalidOperationException(L("MOD库包“", "Package “") + id + "@" + version + L("”复导预览缺少模组元数据：", "” has no metadata: ") + source);

        string previewSha = preview.Mod.Sha256 ?? "";
        string storedSha = target.Sha256 ?? "";
        if (!string.Equals(previewSha, storedSha, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                L("MOD库包“", "Package “") + id + "@" + version + L("”从原始包复导得到的 payload 摘要与 MOD库记录不一致，已拒绝切换：预览=", "” payload differs from source: ") + previewSha + L("，记录=", ", recorded: ") + storedSha);

        Mod mapped = PlaysetCloneMod(target);
        mapped.Id = id;
        mapped.Version = version;
        mapped.Name = string.IsNullOrWhiteSpace(target.Name) ? id : target.Name;
        mapped.Sha256 = storedSha;
        mapped.Enabled = target.Enabled;
        Preview draft = preview with { Mod = mapped };
        M.Install(draft, true);
    }

    // ---------------------------------------------------------------------
    // 私有 UI 辅助
    // ---------------------------------------------------------------------

    private const string PlaysetLegacyModId = "legacy.local";
    private const string PlaysetDmfAdapterId = "com.darkwood.multiplayer.framework.rebuilt.adapter";
    private const string PlaysetDmfAdapterDll = "DarkwoodMultiplayerFramework.DarkwoodAdapter.dll";

    private static bool PlaysetIsLegacyMod(Mod mod)
    {
        if (mod is null) return false;
        if (string.Equals(mod.Id ?? "", PlaysetLegacyModId, StringComparison.OrdinalIgnoreCase)) return true;
        return string.Equals((mod.Name ?? "").Trim(), "Legacy", StringComparison.OrdinalIgnoreCase);
    }

    private static string PlaysetDisplayModName(Mod? mod, string fallback)
    {
        if (mod is null) return fallback;
        return PlaysetDisplayModName(mod.Id, mod.Name, fallback);
    }

    private static string PlaysetDisplayModName(string? id, string? name, string fallback)
    {
        if (string.Equals(id ?? "", PlaysetLegacyModId, StringComparison.OrdinalIgnoreCase)
            || string.Equals((name ?? "").Trim(), "Legacy", StringComparison.OrdinalIgnoreCase))
            return L("原有模组", "Existing mod");
        string trimmed = (name ?? "").Trim();
        return trimmed.Length == 0 ? fallback : trimmed;
    }

    private static bool PlaysetPreviewIndicatesLegacyMerge(Preview? preview, List<Mod>? activeMods)
    {
        if (preview is null) return false;
        string hint = preview.Hint ?? "";
        if (hint.Length == 0) return false;
        if (hint.Contains("相同的旧版会合并为一项", StringComparison.Ordinal)) return true;
        bool mentionsDmf = hint.IndexOf("DMF", StringComparison.OrdinalIgnoreCase) >= 0
            || hint.Contains("联机框架", StringComparison.Ordinal)
            || string.Equals(preview.Mod?.Id ?? "", PlaysetDmfAdapterId, StringComparison.OrdinalIgnoreCase);
        if (!mentionsDmf) return false;
        string sha = preview.Mod?.Sha256 ?? "";
        if (sha.Length == 0 || activeMods is null) return false;
        bool hasAdapter = preview.Files is not null && preview.Files.Any(f =>
            !string.IsNullOrWhiteSpace(f)
            && string.Equals(Path.GetFileName(f.Replace('\\', '/')), PlaysetDmfAdapterDll, StringComparison.OrdinalIgnoreCase));
        if (!hasAdapter) return false;
        return activeMods.Any(m => m is not null
            && string.Equals(m.Id ?? "", PlaysetLegacyModId, StringComparison.OrdinalIgnoreCase)
            && string.Equals(m.Sha256 ?? "", sha, StringComparison.OrdinalIgnoreCase));
    }

    private static UIElement PlaysetFold(string title, params UIElement[] nodes)
    {
        string label = title ?? "";
        var content = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Margin = new Thickness(4, 6, 0, 0),
            Visibility = Visibility.Collapsed
        };
        if (nodes is not null)
        {
            foreach (UIElement node in nodes)
            {
                if (node is null) continue;
                if (node is FrameworkElement fe && fe.Margin.Equals(default(Thickness)))
                    fe.Margin = new Thickness(0, 0, 0, 6);
                content.Children.Add(node);
            }
        }
        var toggle = new Button
        {
            Content = "▸ " + label,
            HorizontalAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(8, 4, 8, 4),
            Margin = new Thickness(0, 6, 0, 0),
            FontSize = 12,
            Foreground = PlaysetBrush("#A9C2B4"),
            Background = PlaysetBrush("#1A2621"),
            BorderBrush = PlaysetBrush("#33473D"),
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand,
            Focusable = false,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            VerticalContentAlignment = VerticalAlignment.Center,
            Template = PlaysetButtonTemplate()
        };
        toggle.Click += (_, _) =>
        {
            bool open = content.Visibility != Visibility.Visible;
            content.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            toggle.Content = (open ? "▾ " : "▸ ") + label;
        };
        var panel = new StackPanel { Orientation = Orientation.Vertical };
        panel.Children.Add(toggle);
        panel.Children.Add(content);
        return panel;
    }

    private static SolidColorBrush PlaysetBrush(string hex)
    {
        if (hex is not null && hex.Length == 7 && hex[0] == '#'
            && byte.TryParse(hex.Substring(1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte r)
            && byte.TryParse(hex.Substring(3, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte g)
            && byte.TryParse(hex.Substring(5, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b))
        {
            var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
            brush.Freeze();
            return brush;
        }
        var fallback = new SolidColorBrush(Color.FromRgb(0xEC, 0xEA, 0xE3));
        fallback.Freeze();
        return fallback;
    }

    private static TextBlock PlaysetWrapText(string? text, double size = 13, string color = "#C9C4B8")
    {
        return new TextBlock
        {
            Text = text ?? "",
            FontSize = size,
            Foreground = PlaysetBrush(color),
            TextWrapping = TextWrapping.Wrap
        };
    }

    private static TextBlock PlaysetFieldLabel(string text)
    {
        return new TextBlock
        {
            Text = text ?? "",
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = PlaysetBrush("#A9C2B4"),
            Margin = new Thickness(0, 8, 0, 3)
        };
    }

    private static Border PlaysetChip(string text, string background, string foreground)
    {
        string value = text ?? "";
        return new Border
        {
            Background = PlaysetBrush(background),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(7, 2, 7, 2),
            Margin = new Thickness(0, 0, 6, 4),
            ToolTip = value,
            Child = new TextBlock
            {
                Text = value,
                FontSize = 12,
                Foreground = PlaysetBrush(foreground),
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 280
            }
        };
    }

    private static Button PlaysetFilterButton(string text, bool selected, Action click)
    {
        var button = new Button
        {
            Content = text,
            Padding = new Thickness(10, 4, 10, 4),
            Margin = new Thickness(0, 0, 6, 6),
            FontSize = 12,
            MinHeight = 28,
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand,
            Focusable = false,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Template = PlaysetButtonTemplate()
        };
        PlaysetSetFilterStyle(button, selected);
        button.Click += (_, _) => click();
        return button;
    }

    private static void PlaysetSetFilterStyle(Button button, bool selected)
    {
        button.Foreground = PlaysetBrush(selected ? "#141B18" : "#D7D2C6");
        button.Background = PlaysetBrush(selected ? "#D9B36C" : "#1E2A25");
        button.BorderBrush = PlaysetBrush(selected ? "#D9B36C" : "#3A4A43");
        button.FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal;
    }

    private static Button PlaysetDialogButton(string text, Action click, bool primary)
    {
        var button = new Button
        {
            Content = text,
            Padding = new Thickness(16, 8, 16, 8),
            Margin = new Thickness(0, 0, 8, 0),
            FontSize = 13,
            FontWeight = primary ? FontWeights.SemiBold : FontWeights.Normal,
            Foreground = PlaysetBrush(primary ? "#141B18" : "#ECEAE3"),
            Background = PlaysetBrush(primary ? "#D9B36C" : "#22302A"),
            BorderBrush = PlaysetBrush(primary ? "#D9B36C" : "#3A4A43"),
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand,
            MinWidth = 88,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Template = PlaysetButtonTemplate()
        };
        button.Click += (_, _) => click();
        return button;
    }

    private static ControlTemplate PlaysetButtonTemplate()
    {
        var template = new ControlTemplate(typeof(Button));
        var chrome = new FrameworkElementFactory(typeof(Border), "Chrome");
        chrome.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
        chrome.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(Control.BorderBrushProperty));
        chrome.SetValue(Border.BorderThicknessProperty, new TemplateBindingExtension(Control.BorderThicknessProperty));
        chrome.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Control.PaddingProperty));
        chrome.SetValue(Border.CornerRadiusProperty, new CornerRadius(6));
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(FrameworkElement.HorizontalAlignmentProperty, new TemplateBindingExtension(Control.HorizontalContentAlignmentProperty));
        presenter.SetValue(FrameworkElement.VerticalAlignmentProperty, new TemplateBindingExtension(Control.VerticalContentAlignmentProperty));
        presenter.SetValue(TextElement.ForegroundProperty, new TemplateBindingExtension(Control.ForegroundProperty));
        chrome.AppendChild(presenter);
        template.VisualTree = chrome;

        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(UIElement.OpacityProperty, 0.86, "Chrome"));
        template.Triggers.Add(hover);

        var pressed = new Trigger { Property = ButtonBase.IsPressedProperty, Value = true };
        pressed.Setters.Add(new Setter(UIElement.OpacityProperty, 0.7, "Chrome"));
        template.Triggers.Add(pressed);

        var disabled = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
        disabled.Setters.Add(new Setter(UIElement.OpacityProperty, 0.45, "Chrome"));
        template.Triggers.Add(disabled);
        return template;
    }

    private static TextBox PlaysetInput(string text, bool multiline = false)
    {
        return new TextBox
        {
            Text = text ?? "",
            Background = PlaysetBrush("#0F1513"),
            Foreground = PlaysetBrush("#ECEAE3"),
            BorderBrush = PlaysetBrush("#3A4A43"),
            BorderThickness = new Thickness(1),
            CaretBrush = PlaysetBrush("#E7C57A"),
            Padding = new Thickness(8, 6, 8, 6),
            FontSize = 13,
            MinHeight = 34,
            VerticalContentAlignment = multiline ? VerticalAlignment.Top : VerticalAlignment.Center,
            TextWrapping = multiline ? TextWrapping.Wrap : TextWrapping.NoWrap,
            AcceptsReturn = multiline
        };
    }

    private static Mod PlaysetCloneMod(Mod source)
    {
        if (source is null) throw new InvalidOperationException(L("模组元数据为空，无法复制。", "No metadata to copy."));
        var dependencies = new Dictionary<string, string>();
        if (source.Dependencies is not null)
        {
            foreach (KeyValuePair<string, string> pair in source.Dependencies)
            {
                if (pair.Key is null) continue;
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
            Tags = (source.Tags ?? Array.Empty<string>()).Where(t => t is not null).ToArray(),
            Conflicts = (source.Conflicts ?? Array.Empty<string>()).Where(c => c is not null).ToArray(),
            Dependencies = dependencies,
            Sha256 = source.Sha256 ?? "",
            Enabled = source.Enabled
        };
    }

    private static string PlaysetDash(string? value, string fallback)
    {
        return string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
    }
}
