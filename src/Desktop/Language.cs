using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace Dmm;

public sealed partial class MainWindow
{
    private readonly string languageFile;
    private static bool english;
    private static string L(string zh, string en) => english ? en : zh;

    private static bool ReadLanguage(string path)
    {
        try { return File.ReadAllText(path).Trim() == "en"; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private UIElement LanguagePicker()
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 12) };
        row.Children.Add(Txt("Language", 15));
        var picker = new ComboBox
        {
            Name = "InterfaceLanguage",
            ItemsSource = new[] { "中文", "English" },
            SelectedIndex = english ? 1 : 0,
            Margin = new Thickness(16, 0, 0, 0),
            Width = 150,
            FontSize = 14,
            Padding = new Thickness(8, 4, 8, 4)
        };
        picker.SelectionChanged += (_, _) =>
        {
            if (picker.SelectedIndex < 0 || (picker.SelectedIndex == 1) == english) return;
            bool next = picker.SelectedIndex == 1;
            try
            {
                File.WriteAllText(languageFile, next ? "en" : "zh-CN");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                picker.SelectedIndex = english ? 1 : 0;
                ShellSetFeedback(L("无法保存语言设置。", "Could not save language.") + ex.Message, "warning");
                return;
            }
            english = next;
            Title = L("Darkwood Mod Manager · 深林模组管理器", "Darkwood Mod Manager");
            Content = ShellBuildRoot();
            RefreshView();
        };
        row.Children.Add(picker);
        return row;
    }
    // Translate known diagnostics at the display boundary. Keep paths, IDs and logs intact.
    private static string Diagnostic(string? value)
    {
        var message = value ?? "";
        if (!english) return message;
        foreach (var kind in new[] { "plugins", "config" })
        {
            if (message == $"活动配置的 {kind} 目录存在。") return $"Playset {kind} folder found.";
            if (message == $"BepInEx/{kind} 为普通复制目录（无重解析点）。") return $"BepInEx/{kind} is a regular copy.";
            if (message.StartsWith($"BepInEx/{kind} 精确指向活动配置 ", StringComparison.Ordinal))
                return $"BepInEx/{kind} links to the active playset.";
        }
        foreach (var pair in Diagnostics)
            if (message.StartsWith(pair.Zh, StringComparison.Ordinal))
                return pair.En + message.Substring(pair.Zh.Length);
        return message;
    }

    private static readonly (string Zh, string En)[] Diagnostics =
    {
        ("已识别手动安装的 DMF，启动前请同步整合包：", "Manual DMF installation detected. Sync your playset before launch: "),
        ("未设置游戏目录。", "Game folder not set."),
        ("游戏目录必须是绝对路径。", "Game path must be absolute."),
        ("游戏目录无效：", "Invalid game folder: "),
        ("Darkwood 进程正在运行（保守锁），请先关闭游戏。", "Darkwood is running. Exit the game first."),
        ("Darkwood 进程未运行。", "Darkwood is not running."),
        ("无法检测游戏进程状态：", "Cannot check game process: "),
        ("游戏尚未接管（Managed=false），已阻断写操作。", "Management has not started. Writes are blocked."),
        ("已接管但未设置活动配置（Active 为空）。", "Active playset not set."),
        ("活动配置目录存在：", "Playset folder found: "),
        ("活动配置目录不存在：", "Missing playset folder: "),
        ("活动配置名称无效：", "Invalid playset name: "),
        ("无法加载活动配置，已阻断检查。", "Cannot load playset. Checks blocked."),
        ("传入的配置名称与 Active 不一致（Active=", "Playset mismatch (Active="),
        ("已接管模式为 ", "Storage mode: "),
        ("已接管但模式为空（Mode 为空或空白）；仅支持 link（活动配置的 NTFS junction）或 copy（无重解析点的普通复制目录）。请使用安全修复或重新配置恢复模式，保留无法确认归属的内容，不要手动改动用户文件。", "Storage mode missing."),
        ("已接管但模式未知（Mode=", "Unknown mode (Mode="),
        ("配置校验失败：", "Playset validation failed: "),
        ("游戏目录无效，无法执行 Drift 对比。", "Cannot compare files. Invalid game path."),
        ("插件目录不存在，无法执行 Drift 对比。", "Cannot compare files. Plugin folder missing."),
        ("插件目录 Drift 对比失败：", "File comparison failed: "),
        ("多人模式未设置 PeerLock 文件路径。", "Peer manifest not set."),
        ("PeerLock 必须是绝对路径。", "Peer manifest path must be absolute."),
        ("PeerLock 文件缺失：", "Missing peer manifest: "),
        ("无法读取 PeerLock 文件：", "Cannot read peer manifest: "),
        ("缺少活动配置，无法比对多人锁（SameLock=false）。", "Select an active playset to compare manifests."),
        ("多人锁一致。", "Manifests match."),
        ("多人锁不一致（SameLock=false），已阻断。", "Manifests differ."),
        ("多人锁校验失败：", "Manifest check failed: "),
        ("Darkwood.exe 存在。", "Darkwood.exe found."),
        ("缺少 Darkwood.exe。", "Darkwood.exe missing."),
        ("winhttp.dll 存在。", "winhttp.dll found."),
        ("缺少 winhttp.dll。", "winhttp.dll missing."),
        ("缺少 doorstop_config.ini。", "doorstop_config.ini missing."),
        ("无法读取 doorstop_config.ini：", "Cannot read doorstop_config.ini: "),
        ("doorstop_config.ini 未设置 enabled。", "Missing enabled setting in doorstop_config.ini."),
        ("doorstop_config.ini 的 enabled 未启用（当前值：", "Doorstop disabled (value: "),
        ("doorstop_config.ini 的 enabled 为 true。", "Doorstop enabled."),
        ("doorstop_config.ini 未设置 target_assembly。", "Missing target_assembly."),
        ("可信基线 doorstop_config.ini 的 target_assembly 必须使用相对路径 BepInEx\\core\\BepInEx.Preloader.dll（当前值：", "Use the relative path to BepInEx.Preloader.dll (value: "),
        ("doorstop_config.ini 的 target_assembly 指向 BepInEx\\core\\BepInEx.Preloader.dll。", "Doorstop targets BepInEx.Preloader.dll."),
        ("doorstop_config.ini 的 target_assembly 必须指向 BepInEx\\core\\BepInEx.Preloader.dll（当前值：", "Doorstop must target BepInEx.Preloader.dll (value: "),
        ("缺少 BepInEx/core/BepInEx.dll。", "BepInEx.dll missing."),
        ("BepInEx/core/BepInEx.dll 存在且主版本为 5（", "BepInEx 5 found ("),
        ("BepInEx/core/BepInEx.dll 主版本必须为 5（实际：", "BepInEx 5 required (found: "),
        ("未知", "Unknown"),
        ("无法读取 BepInEx/core/BepInEx.dll 程序集版本：", "Cannot read BepInEx version: "),
        ("BepInEx/core/BepInEx.Preloader.dll 存在。", "BepInEx.Preloader.dll found."),
        ("缺少 BepInEx/core/BepInEx.Preloader.dll。", "BepInEx.Preloader.dll missing."),
        ("BepInEx/core/0Harmony.dll 存在。", "0Harmony.dll found."),
        ("缺少 BepInEx/core/0Harmony.dll。", "0Harmony.dll missing."),
        ("游戏目录不存在：", "Missing game folder: "),
        ("激活前快照：", "Before activation: "), ("修复链接前快照：", "Before link repair: "), ("启动前快照：", "Before launch: "),
        ("未设置存档目录。", "Save folder not set."),
        ("尚未配置管理器（settings.json 不存在）。", "Setup incomplete. No settings.json yet."),
        ("未找到 mod.json，已按唯一 GUID 推断元数据。", "No mod.json. Metadata inferred from the unique GUID."),
        ("未找到 mod.json，已找到唯一 GUID 但元数据不完整，请补全 ID/Name/Version。", "No mod.json. Complete the ID, name and version."),
        ("已找到 DMF 联机框架。只安装 8 个插件文件，不运行脚本，也不覆盖游戏设置。", "DMF detected. Only eight plugin files will be installed. No scripts or settings changes."),
        ("已识别 DMF 联机框架：只导入插件，不导入安装器、运行库及 config；未找到 dmf-version.txt，使用插件版本。", "DMF detected. Importing plugins only. Using plugin version because dmf-version.txt is missing."),
    };
}
