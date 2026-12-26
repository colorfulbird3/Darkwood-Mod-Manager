using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;

namespace Dmm;

public static class Packages
{
    private const int MaxEntries = 4096;
    private const long MaxFileBytes = 256L * 1024 * 1024;
    private const long MaxTotalBytes = 1024L * 1024 * 1024;
    private const long MaxManifestBytes = 4L * 1024 * 1024;
    private const int MaxDmfVersionLength = 64;
    private const long MaxDmfVersionFileBytes = 1024;
    private const string DmfAdapterGuid = "com.darkwood.multiplayer.framework.rebuilt.adapter";
    private const string DmfDisplayName = "DMF 联机框架";

    private static readonly string[] DmfRequiredDlls =
    {
        "DarkwoodMultiplayerFramework.Actions.dll",
        "DarkwoodMultiplayerFramework.Core.dll",
        "DarkwoodMultiplayerFramework.DarkwoodAdapter.dll",
        "DarkwoodMultiplayerFramework.Entities.dll",
        "DarkwoodMultiplayerFramework.Network.dll",
        "DarkwoodMultiplayerFramework.Protocol.dll",
        "DarkwoodMultiplayerFramework.Snapshots.dll",
        "Telepathy.dll"
    };

    // Fs.Tree of the eight plugin files from each installer. Never trust version text alone.
    internal static string? DmfRelease(string digest) => digest switch
    {
        "adf7f33b6cd10cb3aa9ec2921adcf1fdbbd3bf4926e134f66a61333be2dd5246" => "0.8.9.4-pre.5",
        "d79d7494d1defa1510a983e6df6effc1be17fb03d661252dd1dc201a167f4f32" => "0.8.9.4-pre.6",
        "2f6cfa0ef393c232442c9ffc99a512c3c56d85926735f336baffe4c33a741c14" => "0.8.9.4-pre.8",
        "2293aeb8194cc7aa828c18c91e6ebdb1866b4f9c87f0cca710f0a4a9a55bf423" => "0.8.9.4-pre.7",
        _ => null
    };

    internal static bool DmfFile(string path) => DmfRequiredDlls.Contains(path, StringComparer.Ordinal);

    internal static Preview CaptureDmf(Layout layout, string plugins, string version)
    {
        Fs.Guard(plugins);
        var source = CreateUniqueDir(layout.Root, "dmf-import-" + layout.NewId());
        try
        {
            var target = Directory.CreateDirectory(Path.Combine(source, "plugins")).FullName;
            foreach (string name in DmfRequiredDlls)
            {
                string file = Path.Combine(plugins, name);
                Fs.Guard(file);
                File.Copy(file, Path.Combine(target, name));
            }
            File.WriteAllText(Path.Combine(source, "dmf-version.txt"), version);
            var draft = Inspect(layout, source);
            if (!draft.NeedsMapping && draft.Mod.Id == DmfAdapterGuid &&
                draft.Mod.Version == version && DmfRelease(draft.Mod.Sha256) == version)
                return draft;
            DiscardMarketPreview(draft);
            throw new InvalidOperationException("DMF 文件已变化，请重新体检。 / DMF changed. Run the check again.");
        }
        finally { TryDelete(source); }
    }

    private static readonly EnumerationOptions EnumTop = new()
    {
        RecurseSubdirectories = false,
        AttributesToSkip = 0,
        IgnoreInaccessible = false,
        ReturnSpecialDirectories = false
    };

    private static readonly JsonSerializerOptions ManifestJson = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
        "CONIN$", "CONOUT$"
    };

    private static readonly HashSet<string> ScriptExeExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".bat", ".cmd", ".ps1", ".psm1", ".sh", ".vbs", ".vbe",
        ".wsf", ".wsh", ".scr", ".com", ".msi", ".lnk"
    };

    public static Preview Inspect(Layout l, string source)
    {
        if (l is null) throw new InvalidOperationException("布局不能为空");
        if (string.IsNullOrWhiteSpace(source)) throw new InvalidOperationException("源路径不能为空");
        if (!Path.IsPathFullyQualified(source)) throw new InvalidOperationException("源路径必须是绝对路径: " + source);
        string sourceFull;
        try { sourceFull = Path.GetFullPath(source); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new InvalidOperationException("源路径无效: " + source, ex);
        }
        string tempFull = NormalizeForCompare(l.Temp);

        Fs.Guard(sourceFull);
        bool isDir = Directory.Exists(sourceFull);
        bool isFile = File.Exists(sourceFull);
        if (!isDir && !isFile) throw new InvalidOperationException("源路径不存在或不是普通文件/目录: " + sourceFull);

        bool sourceReparse;
        try { sourceReparse = (File.GetAttributes(sourceFull) & FileAttributes.ReparsePoint) != 0; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException("无法读取源路径属性: " + sourceFull, ex);
        }
        if (sourceReparse) throw new InvalidOperationException("源路径不能是重解析点: " + sourceFull);

        if (isFile)
        {
            if (!sourceFull.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("文件导入仅支持 .zip 压缩包: " + sourceFull);
            if (SameOrUnder(sourceFull, tempFull))
                throw new InvalidOperationException("源包不能位于临时目录内，防止嵌套源根");
            long zipLength;
            try { zipLength = new FileInfo(sourceFull).Length; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new InvalidOperationException("无法读取压缩包信息: " + sourceFull, ex);
            }
            if (zipLength <= 0) throw new InvalidOperationException("压缩包为空: " + sourceFull);
            if (zipLength > MaxTotalBytes) throw new InvalidOperationException("压缩包文件大小超过 1GB 上限: " + sourceFull);
        }
        else
        {
            if (SameOrUnder(sourceFull, tempFull) || SameOrUnder(tempFull, sourceFull))
                throw new InvalidOperationException("源目录与临时目录不能相同或互相嵌套，防止嵌套源根");
            ValidateDirectoryTree(sourceFull);
        }

        EnsureSafeDirectory(tempFull);
        string packageFolder = CreateUniqueDir(tempFull, l.NewId());
        string? workDir = null;
        try
        {
            string analysisRoot;
            if (isFile)
            {
                string originalZip = Path.Combine(packageFolder, "original.zip");
                try { File.Copy(sourceFull, originalZip, false); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    throw new InvalidOperationException("复制原始压缩包失败: " + ex.Message, ex);
                }
                workDir = CreateUniqueDir(tempFull, Path.GetFileName(packageFolder) + "-work");
                ExtractZip(originalZip, workDir);
                analysisRoot = workDir;
            }
            else
            {
                string originalDir = Path.Combine(packageFolder, "original");
                Fs.Copy(sourceFull, originalDir);
                ValidateDirectoryTree(originalDir);
                analysisRoot = originalDir;
            }

            bool stripped = false;
            var topEntries = ListChildren(analysisRoot);
            if (topEntries.Count == 1 && topEntries[0] is DirectoryInfo onlyDir)
            {
                ThrowIfReparse(onlyDir, "包根目录");
                string candidateRoot = onlyDir.FullName;
                // 仅在顶层目录是打包包装层（含标准插件目录布局或 mod.json）时剥离；
                // 例如 BepInEx plugins 下常见的 "DarkwoodRandomizer/" 文件夹本身是插件
                // 运行时依赖的目录名（插件通过 Paths.PluginPath + 目录名定位资源），
                // 不能因为压缩包只有这一个顶层目录就压平其层级。
                bool isWrapper = File.Exists(Path.Combine(candidateRoot, "mod.json"))
                    || Directory.Exists(Path.Combine(candidateRoot, "BepInEx", "plugins"))
                    || Directory.Exists(Path.Combine(candidateRoot, "plugins"))
                    || IsDmfInstallerRoot(candidateRoot, out _);
                if (isWrapper)
                {
                    analysisRoot = candidateRoot;
                    stripped = true;
                }
            }

            if (ContainsDmfSourceMarkers(analysisRoot))
                throw new InvalidOperationException("检测到 DMF 源码目录，不是可导入的插件包；请选择含 plugins 的正式安装包或插件目录。");

            string contentRoot = ResolveWrapper(analysisRoot);
            stripped |= !PathsEqual(contentRoot, analysisRoot);
            string resourceRoot = contentRoot;
            string? dmfVersionFile = null;
            bool dmfInstallerLayout = false;
            if (IsDmfInstallerRoot(contentRoot, out string installerPayloadRoot))
            {
                dmfInstallerLayout = true;
                ThrowIfReparse(new DirectoryInfo(installerPayloadRoot), "Payload 目录");
                contentRoot = installerPayloadRoot;
                dmfVersionFile = FindTopLevelFile(contentRoot, "dmf-version.txt");
                string payloadBepPlugins = Path.Combine(contentRoot, "BepInEx", "plugins");
                string payloadPlugins = Path.Combine(contentRoot, "plugins");
                if (!Directory.Exists(payloadBepPlugins) && !Directory.Exists(payloadPlugins))
                    throw new InvalidOperationException("DMF 安装包缺少 Payload/BepInEx/plugins 插件目录，拒绝导入（只导入插件，不导入安装脚本、运行库或配置）。");
            }
            else
            {
                dmfVersionFile = FindTopLevelFile(contentRoot, "dmf-version.txt");
                bool hasBepPlugins = Directory.Exists(Path.Combine(contentRoot, "BepInEx", "plugins"));
                bool hasPlugins = Directory.Exists(Path.Combine(contentRoot, "plugins"));
                bool looksFrameworkPayload = dmfVersionFile is not null
                    || (Directory.Exists(Path.Combine(contentRoot, "BepInEx"))
                        && (File.Exists(Path.Combine(contentRoot, "winhttp.dll"))
                            || File.Exists(Path.Combine(contentRoot, "install.ps1"))
                            || File.Exists(Path.Combine(contentRoot, "安装.bat"))));
                if (looksFrameworkPayload && !hasBepPlugins && !hasPlugins)
                    throw new InvalidOperationException("DMF 安装包缺少 plugins 插件目录，拒绝导入（只导入插件，不导入安装脚本、运行库或配置）。");
            }

            string? manifestPath = null;
            string[] manifestCandidates =
            {
                Path.Combine(contentRoot, "mod.json"),
                Path.Combine(contentRoot, "BepInEx", "plugins", "mod.json"),
                Path.Combine(contentRoot, "plugins", "mod.json")
            };
            foreach (string candidate in manifestCandidates)
            {
                if (Directory.Exists(candidate)) throw new InvalidOperationException("mod.json 不是文件: " + candidate);
                if (File.Exists(candidate))
                {
                    manifestPath = candidate;
                    break;
                }
            }

            string bepPlugins = Path.Combine(contentRoot, "BepInEx", "plugins");
            string plugins = Path.Combine(contentRoot, "plugins");
            string baseDir;
            string kind;
            string[] baseRootParts;
            string split = Path.Combine(contentRoot, "Payload", "Plugin");
            if (Directory.Exists(split) && !Directory.Exists(bepPlugins) && !Directory.Exists(plugins))
            {
                baseDir = split;
                kind = "Payload/Plugin";
                baseRootParts = new[] { "Payload", "Plugin" };
            }
            else if (Directory.Exists(bepPlugins))
            {
                ThrowIfReparse(new DirectoryInfo(bepPlugins), "BepInEx/plugins");
                baseDir = bepPlugins;
                kind = "BepInEx/plugins";
                baseRootParts = new[] { "BepInEx", "plugins" };
            }
            else if (Directory.Exists(plugins))
            {
                ThrowIfReparse(new DirectoryInfo(plugins), "plugins");
                baseDir = plugins;
                kind = "plugins";
                baseRootParts = new[] { "plugins" };
            }
            else
            {
                baseDir = contentRoot;
                kind = "root";
                baseRootParts = Array.Empty<string>();
            }

            if (File.Exists(Path.Combine(contentRoot, "Assembly-CSharp.dll")) &&
                File.Exists(Path.Combine(contentRoot, "resources.assets")))
                throw new InvalidOperationException("这是游戏本体替换包，需使用独立游戏目录，不能导入 plugins。 Install the overhaul in a separate game copy, then select it in DMM.");

            var selected = SelectPayloadFiles(baseDir, kind, baseRootParts, manifestPath);
            if (kind != "root" && !dmfInstallerLayout)
                IncludeResources(selected, resourceRoot, baseDir);
            if (!selected.Any(x => x.Rel.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) &&
                (Directory.Exists(Path.Combine(contentRoot, "BepInEx", "patchers")) ||
                 Directory.Exists(Path.Combine(contentRoot, "patchers"))))
                throw new InvalidOperationException("这是 BepInEx 预加载补丁，不能作为整合包插件切换。 Preloader patchers are separate from profile plugins.");
            if (selected.Count == 0) throw new InvalidOperationException("未找到可导入的插件文件");
            if (!selected.Any(x => x.Rel.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("未找到可导入的插件 DLL");

            Mod? dmfModTemplate = null;
            string? dmfHint = null;
            if (manifestPath is null || dmfVersionFile is not null || selected.Any(x => IsDmfFrameworkFileName(x.Rel)))
            {
                PluginInfo? dmfAdapter = FindDmfAdapter(selected);
                bool looksDmf = dmfAdapter is not null
                    || dmfVersionFile is not null || selected.Any(x => IsDmfFrameworkFileName(x.Rel));
                if (looksDmf)
                {
                    selected = RequireCompleteDmfPayload(selected);
                    if (dmfAdapter is null)
                        throw new InvalidOperationException(
                            "DMF 联机框架缺少可识别的 Adapter 插件（" + DmfAdapterGuid + "），拒绝导入。");
                    string pluginVersion = (dmfAdapter.Version ?? "").Trim();
                    string dmfVersion;
                    if (dmfVersionFile is not null)
                    {
                        dmfVersion = ReadDmfVersion(dmfVersionFile, pluginVersion);
                        dmfHint = "已找到 DMF 联机框架。只安装 8 个插件文件，不运行脚本，也不覆盖游戏设置。";
                    }
                    else if (dmfInstallerLayout)
                    {
                        throw new InvalidOperationException("DMF 安装包缺少 dmf-version.txt，无法确定完整版本，拒绝导入。");
                    }
                    else
                    {
                        if (!IsSafeSingleName(pluginVersion))
                            throw new InvalidOperationException("DMF 联机框架插件版本无效：" + pluginVersion);
                        dmfVersion = pluginVersion;
                        dmfHint = "已识别 DMF 联机框架：只导入插件，不导入安装器、运行库及 config；未找到 dmf-version.txt，使用插件版本。";
                    }
                    dmfModTemplate = new Mod
                    {
                        Id = DmfAdapterGuid,
                        Name = DmfDisplayName,
                        Version = dmfVersion,
                        Enabled = true
                    };
                }
            }

            string payloadDir = Path.Combine(packageFolder, "payload");
            Directory.CreateDirectory(payloadDir);
            foreach (var item in selected)
            {
                string[] segments = item.Rel.Split('/');
                string dest = payloadDir;
                foreach (string segment in segments) dest = Path.Combine(dest, segment);
                EnsureUnder(dest, payloadDir);
                string? parent = Path.GetDirectoryName(dest);
                if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                File.Copy(item.Full, dest, false);
            }

            string hash = Fs.Tree(payloadDir);
            string[] files = selected.Select(x => x.Rel).ToArray();

            Mod mod;
            bool needsMapping;
            string hint;
            if (dmfModTemplate is not null)
            {
                dmfModTemplate.Sha256 = hash;
                mod = dmfModTemplate;
                needsMapping = false;
                hint = dmfHint ?? "";
            }
            else if (manifestPath is not null)
            {
                string json = ReadManifestText(manifestPath);
                Mod? parsed;
                try { parsed = JsonSerializer.Deserialize<Mod>(json, ManifestJson); }
                catch (JsonException ex) { throw new InvalidOperationException("mod.json 解析失败: " + ex.Message, ex); }
                if (parsed is null) throw new InvalidOperationException("mod.json 内容为空或不是有效对象");
                mod = CloneNormalized(parsed);
                mod.Sha256 = hash;
                if (!string.IsNullOrWhiteSpace(mod.Id)) ValidateModPathId(mod.Id, "mod.json Id");
                if (!string.IsNullOrWhiteSpace(mod.Version)) ValidateModPathId(mod.Version, "mod.json Version");
                needsMapping = string.IsNullOrWhiteSpace(mod.Id)
                    || string.IsNullOrWhiteSpace(mod.Name)
                    || string.IsNullOrWhiteSpace(mod.Version);
                hint = needsMapping
                    ? "已读取 mod.json，但 ID/Name/Version 不完整，请补全映射。"
                    : "已读取 mod.json。";
            }
            else
            {
                mod = InferFromMetadata(hash, payloadDir, files, out needsMapping, out hint);
            }

            string prefix = stripped ? "已剥离单根目录。" : "";
            string sourceHint = kind switch
            {
                "Payload/Plugin" => "已提取 Payload/Plugin 和配套资源，排除安装器与加载器。",
                "BepInEx/plugins" => "插件来源：BepInEx/plugins。",
                "plugins" => "插件来源：plugins。",
                _ => "插件来源：包根目录。"
            };
            hint = (prefix + sourceHint + hint).Trim();
            if (!needsMapping && dmfModTemplate is null && SeparateBuild(l, mod, hash))
                hint += " 相同 ID 和版本已有不同内容。新构建保存在 " + mod.Version + "，旧构建仍可使用。";

            Fs.Write(Path.Combine(packageFolder, "mod.json"), mod);
            return new Preview(sourceFull, packageFolder, mod, files, needsMapping, hint);
        }
        catch (Exception ex)
        {
            TryDelete(packageFolder);
            if (ex is InvalidOperationException) throw;
            throw new InvalidOperationException("导入预览失败: " + ex.Message, ex);
        }
        finally
        {
            TryDelete(workDir);
        }
    }

    public static Mod Commit(Layout l, Preview draft)
    {
        if (l is null) throw new InvalidOperationException("布局不能为空");
        if (draft is null) throw new InvalidOperationException("预览草稿不能为空");
        if (draft.Mod is null) throw new InvalidOperationException("预览草稿缺少模组元数据");
        if (string.IsNullOrWhiteSpace(draft.Folder) || !Path.IsPathFullyQualified(draft.Folder))
            throw new InvalidOperationException("预览目录必须是绝对路径");
        string folder;
        string tempRoot;
        try
        {
            folder = NormalizeForCompare(draft.Folder);
            tempRoot = NormalizeForCompare(l.Temp);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new InvalidOperationException("预览目录路径无效: " + draft.Folder, ex);
        }

        if (!Directory.Exists(folder)) throw new InvalidOperationException("预览目录不存在: " + folder);
        string? parent = Path.GetDirectoryName(folder);
        if (parent is null || !PathsEqual(parent, tempRoot))
            throw new InvalidOperationException("预览目录必须是临时目录的直接子目录");
        string folderName = Path.GetFileName(folder);
        ValidateSegment(folderName, "预览目录名");
        Fs.Name(folderName);
        Fs.Guard(tempRoot);
        Fs.Guard(folder);
        if (PathIsReparse(folder)) throw new InvalidOperationException("预览目录不能是重解析点");

        ValidatePackageLayout(folder, requireOriginal: true);
        string payloadDir = Path.Combine(folder, "payload");
        string[] actualFiles = ValidatePayloadTree(payloadDir);
        string hash = Fs.Tree(payloadDir);
        if (string.IsNullOrWhiteSpace(draft.Mod.Sha256) || !string.Equals(draft.Mod.Sha256, hash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("payload 哈希与预览声明不一致，临时目录可能已被修改");

        if (draft.Files is null) throw new InvalidOperationException("预览文件列表不能为空");
        var declaredFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string file in draft.Files)
        {
            if (string.IsNullOrWhiteSpace(file)) throw new InvalidOperationException("预览文件列表包含空路径");
            string normalized = file.Replace('\\', '/');
            if (!declaredFiles.Add(normalized))
                throw new InvalidOperationException("预览文件列表包含重复路径: " + file);
        }
        if (declaredFiles.Count != actualFiles.Length)
            throw new InvalidOperationException("预览文件列表与 payload 内容不一致");
        foreach (string actual in actualFiles)
        {
            if (!declaredFiles.Contains(actual))
                throw new InvalidOperationException("预览文件列表与 payload 内容不一致，缺少: " + actual);
        }

        Mod mod = ValidateDraftMod(draft.Mod, hash);
        string pkg = l.Package(mod);
        Fs.Guard(l.Store);
        Fs.Guard(pkg);
        if (File.Exists(pkg) && !Directory.Exists(pkg))
            throw new InvalidOperationException("目标包路径被文件占用: " + pkg);

        if (Directory.Exists(pkg))
        {
            if (PathIsReparse(pkg)) throw new InvalidOperationException("store 包目录不能是重解析点: " + pkg);
            ValidatePackageLayout(pkg, requireOriginal: false);
            string existingPayload = Path.Combine(pkg, "payload");
            string existingManifest = Path.Combine(pkg, "mod.json");
            ValidatePayloadTree(existingPayload);
            string existingHash = Fs.Tree(existingPayload);
            if (!string.Equals(existingHash, hash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"store 中已存在 {mod.Id} {mod.Version}，但内容不一致，拒绝覆盖");

            Mod? existingRaw;
            try { existingRaw = Fs.Read<Mod>(existingManifest); }
            catch (Exception ex)
            {
                throw new InvalidOperationException("store 中已有包的 mod.json 无法读取: " + ex.Message, ex);
            }
            if (existingRaw is null) throw new InvalidOperationException("store 中已有包的 mod.json 为空");
            Mod existing;
            try { existing = CloneNormalized(existingRaw); }
            catch (InvalidOperationException ex)
            {
                throw new InvalidOperationException("store 中已有包的 mod.json 内容无效: " + ex.Message, ex);
            }
            if (!string.Equals(existing.Sha256, existingHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("store 中已有包声明的哈希与其内容不一致，拒绝复用");
            if (!DeclarationsEqual(existing, mod))
                throw new InvalidOperationException($"store 中已存在 {mod.Id} {mod.Version}，但声明不一致，拒绝覆盖");
            return mod;
        }

        EnsureSafeDirectory(l.Store);
        string? idDir = Path.GetDirectoryName(pkg);
        if (string.IsNullOrEmpty(idDir)) throw new InvalidOperationException("目标包路径无效: " + pkg);
        Fs.Guard(idDir);
        bool createdIdDir = false;
        if (File.Exists(idDir) && !Directory.Exists(idDir))
            throw new InvalidOperationException("store 模组 ID 路径被文件占用: " + idDir);
        if (!Directory.Exists(idDir))
        {
            try { Directory.CreateDirectory(idDir); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new InvalidOperationException("创建 store 模组目录失败: " + idDir, ex);
            }
            Fs.Guard(idDir);
            createdIdDir = true;
        }
        else if (PathIsReparse(idDir))
        {
            throw new InvalidOperationException("store 模组目录不能是重解析点: " + idDir);
        }

        string stage = "";
        try
        {
            EnsureSafeDirectory(tempRoot);
            stage = CreateUniqueDir(tempRoot, "commit-" + Guid.NewGuid().ToString("N"));
            Fs.Copy(payloadDir, Path.Combine(stage, "payload"));
            string origZip = Path.Combine(folder, "original.zip");
            string origDir = Path.Combine(folder, "original");
            if (File.Exists(origZip))
            {
                File.Copy(origZip, Path.Combine(stage, "original.zip"), false);
            }
            else if (Directory.Exists(origDir))
            {
                ValidateDirectoryTree(origDir);
                Fs.Copy(origDir, Path.Combine(stage, "original"));
            }
            else
            {
                throw new InvalidOperationException("预览目录缺少原始包副本");
            }
            Fs.Write(Path.Combine(stage, "mod.json"), mod);
            string stagedHash = Fs.Tree(Path.Combine(stage, "payload"));
            if (!string.Equals(stagedHash, hash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("暂存 payload 哈希校验失败");
            if (Directory.Exists(pkg) || File.Exists(pkg))
                throw new InvalidOperationException("目标包在提交期间被创建，拒绝覆盖");
            try { Fs.MoveDir(stage, pkg); }
            catch (InvalidOperationException ex) when (Directory.Exists(pkg) || File.Exists(pkg))
            {
                throw new InvalidOperationException($"store 中已存在 {mod.Id} {mod.Version}，拒绝覆盖", ex);
            }
            catch (InvalidOperationException ex)
            {
                throw new InvalidOperationException("提交模组失败: " + ex.Message, ex);
            }
            stage = "";
            return mod;
        }
        catch (Exception ex)
        {
            if (stage.Length > 0) TryDelete(stage);
            if (createdIdDir) TryDeleteIfEmpty(idDir);
            if (ex is InvalidOperationException) throw;
            throw new InvalidOperationException("提交模组失败: " + ex.Message, ex);
        }
    }

    public static List<Mod> List(Layout l)
    {
        if (l is null) throw new InvalidOperationException("布局不能为空");
        var result = new List<Mod>();
        string store = NormalizeForCompare(l.Store);
        Fs.Guard(store);
        if (!Directory.Exists(store))
        {
            if (File.Exists(store)) throw new InvalidOperationException("store 路径不是目录: " + store);
            return result;
        }
        if (PathIsReparse(store)) throw new InvalidOperationException("store 不能是重解析点: " + store);

        foreach (var idInfo in ListChildren(store))
        {
            if (idInfo is not DirectoryInfo idDir) continue;
            if (IsReparseInfoSafe(idDir)) continue;
            if (!IsValidEntryName(idInfo.Name)) continue;
            foreach (var verInfo in ListChildren(idDir.FullName))
            {
                if (verInfo is not DirectoryInfo verDir) continue;
                if (IsReparseInfoSafe(verDir)) continue;
                if (!IsValidEntryName(verInfo.Name)) continue;
                string manifest = Path.Combine(verDir.FullName, "mod.json");
                if (Directory.Exists(manifest)) continue;
                if (!File.Exists(manifest)) continue;
                if (IsReparsePathSafe(manifest)) continue;
                Mod? raw;
                try { raw = Fs.Read<Mod>(manifest); }
                catch (Exception ex)
                {
                    throw new InvalidOperationException($"读取 store 包 {idInfo.Name}/{verInfo.Name} 的 mod.json 失败: {ex.Message}", ex);
                }
                if (raw is null) throw new InvalidOperationException($"store 包 {idInfo.Name}/{verInfo.Name} 的 mod.json 为空");
                Mod mod;
                try { mod = CloneNormalized(raw); }
                catch (InvalidOperationException ex)
                {
                    throw new InvalidOperationException($"store 包 {idInfo.Name}/{verInfo.Name} 的 mod.json 无效: {ex.Message}", ex);
                }
                result.Add(mod);
            }
        }

        result.Sort((a, b) =>
        {
            int c = StringComparer.OrdinalIgnoreCase.Compare(a.Id, b.Id);
            if (c != 0) return c;
            c = StringComparer.Ordinal.Compare(a.Id, b.Id);
            if (c != 0) return c;
            c = StringComparer.OrdinalIgnoreCase.Compare(a.Version, b.Version);
            if (c != 0) return c;
            return StringComparer.Ordinal.Compare(a.Version, b.Version);
        });
        return result;
    }

    private static Mod InferFromMetadata(string hash, string payloadDir, string[] files, out bool needsMapping, out string hint)
    {
        var found = new List<(string Guid, string Name, string Version, string DllName)>();
        bool scanFailed = false;
        foreach (string rel in files)
        {
            if (!rel.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) continue;
            string full = Path.Combine(new[] { payloadDir }.Concat(rel.Split('/')).ToArray());
            try
            {
                PluginInfo[] infos = Metadata.Scan(full);
                if (infos is null) continue;
                foreach (PluginInfo? info in infos)
                {
                    if (info is null) continue;
                    string guid = info.Guid is null ? "" : info.Guid.Trim();
                    if (guid.Length == 0) continue;
                    string name = info.Name is null ? "" : info.Name.Trim();
                    string version = info.Version is null ? "" : info.Version.Trim();
                    found.Add((guid, name, version, Path.GetFileNameWithoutExtension(rel)));
                }
            }
            catch (Exception)
            {
                scanFailed = true;
            }
        }

        var groups = new List<List<(string Guid, string Name, string Version, string DllName)>>();
        foreach (var item in found)
        {
            List<(string Guid, string Name, string Version, string DllName)>? group = null;
            foreach (var candidate in groups)
            {
                if (string.Equals(candidate[0].Guid, item.Guid, StringComparison.OrdinalIgnoreCase))
                {
                    group = candidate;
                    break;
                }
            }
            if (group is null) groups.Add(new List<(string, string, string, string)> { item });
            else group.Add(item);
        }

        if (groups.Count == 1)
        {
            var items = groups[0];
            string guid = items[0].Guid;
            string name = items.Select(x => x.Name).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s)) ?? "";
            string version = items.Select(x => x.Version).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s)) ?? "";
            if (string.IsNullOrWhiteSpace(name)) name = items[0].DllName;
            bool safeGuid = IsSafeSingleName(guid);
            bool safeVersion = IsSafeSingleName(version);
            if (safeGuid && safeVersion && !string.IsNullOrWhiteSpace(name))
            {
                needsMapping = false;
                hint = "未找到 mod.json，已按唯一 GUID 推断元数据。";
                if (scanFailed) hint += " 部分 DLL 无法扫描。";
                return new Mod { Id = guid, Name = name, Version = version, Sha256 = hash, Enabled = true };
            }
            needsMapping = true;
            hint = "未找到 mod.json，已找到唯一 GUID 但元数据不完整，请补全 ID/Name/Version。";
            if (scanFailed) hint += " 部分 DLL 无法扫描。";
            return new Mod
            {
                Id = safeGuid ? guid : "",
                Name = name ?? "",
                Version = safeVersion ? version : "",
                Sha256 = hash,
                Enabled = true
            };
        }

        needsMapping = true;
        hint = groups.Count == 0
            ? "未找到 mod.json，且未发现插件 GUID，请手动填写 ID/Name/Version。"
            : $"未找到 mod.json，发现 {groups.Count} 个不同 GUID，请手动填写 ID/Name/Version。";
        if (scanFailed) hint += " 部分 DLL 无法扫描。";
        return new Mod { Sha256 = hash, Enabled = true };
    }

    private static bool IsDmfInstallerRoot(string root, out string payloadRoot)
    {
        payloadRoot = "";
        DirectoryInfo? payload = null;
        foreach (var info in ListChildren(root))
        {
            if (!string.Equals(info.Name, "Payload", StringComparison.OrdinalIgnoreCase)) continue;
            ThrowIfReparse(info, "Payload 目录");
            if (info is DirectoryInfo dir) payload = dir;
            break;
        }
        if (payload is null) return false;

        bool hasScript = File.Exists(Path.Combine(root, "install.ps1"))
            || File.Exists(Path.Combine(root, "安装.bat"))
            || File.Exists(Path.Combine(root, "install.bat"));
        bool hasVersion = FindTopLevelFile(payload.FullName, "dmf-version.txt") is not null;
        bool hasBepInEx = Directory.Exists(Path.Combine(payload.FullName, "BepInEx"));
        bool hasWinhttp = File.Exists(Path.Combine(payload.FullName, "winhttp.dll"));
        if (!hasScript && !hasVersion && !(hasBepInEx && hasWinhttp)) return false;

        payloadRoot = payload.FullName;
        return true;
    }

    private static string? FindTopLevelFile(string dir, string fileName)
    {
        foreach (var info in ListChildren(dir))
        {
            if (!string.Equals(info.Name, fileName, StringComparison.OrdinalIgnoreCase)) continue;
            ThrowIfReparse(info, "包根目录");
            if (info is FileInfo file) return file.FullName;
            throw new InvalidOperationException(fileName + " 不是文件: " + info.FullName);
        }
        return null;
    }

    private static bool ContainsDmfSourceMarkers(string root)
    {
        bool hasDmfName = false;
        bool hasSourceFile = false;
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            string dir = stack.Pop();
            foreach (var info in ListChildren(dir))
            {
                ThrowIfReparse(info, "包源目录");
                if (info is DirectoryInfo sub)
                {
                    if (sub.Name.Contains("DarkwoodMultiplayerFramework", StringComparison.OrdinalIgnoreCase))
                        hasDmfName = true;
                    stack.Push(sub.FullName);
                    continue;
                }
                if (info is not FileInfo file) continue;
                string ext = file.Extension;
                bool sourceExt = ext.Equals(".cs", StringComparison.OrdinalIgnoreCase)
                    || ext.Equals(".csproj", StringComparison.OrdinalIgnoreCase)
                    || ext.Equals(".sln", StringComparison.OrdinalIgnoreCase);
                if (!sourceExt) continue;
                hasSourceFile = true;
                if (file.Name.Contains("DarkwoodMultiplayerFramework", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        return hasSourceFile && hasDmfName;
    }

    private static PluginInfo? FindDmfAdapter(List<(string Rel, string Full)> selected)
    {
        foreach (var item in selected)
        {
            if (!string.Equals(Path.GetFileName(item.Rel), "DarkwoodMultiplayerFramework.DarkwoodAdapter.dll", StringComparison.OrdinalIgnoreCase)) continue;
            PluginInfo[] infos;
            try { infos = Metadata.Scan(item.Full); }
            catch (Exception) { continue; }
            if (infos is null) continue;
            foreach (PluginInfo? info in infos)
            {
                if (info is null) continue;
                string guid = info.Guid is null ? "" : info.Guid.Trim();
                if (string.Equals(guid, DmfAdapterGuid, StringComparison.OrdinalIgnoreCase))
                    return info;
            }
        }
        return null;
    }

    private static bool IsDmfFrameworkFileName(string rel)
    {
        string name = Path.GetFileName(rel) ?? "";
        return name.StartsWith("DarkwoodMultiplayerFramework.", StringComparison.OrdinalIgnoreCase)
            && name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);
    }

    private static List<(string Rel, string Full)> RequireCompleteDmfPayload(List<(string Rel, string Full)> selected)
    {
        var dlls = selected
            .Where(x => x.Rel.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            .ToList();
        var picked = new List<(string Rel, string Full)>();
        var missing = new List<string>();
        foreach (string required in DmfRequiredDlls)
        {
            var matches = dlls
                .Where(x => string.Equals(Path.GetFileName(x.Rel), required, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (matches.Count == 0)
            {
                missing.Add(required);
                continue;
            }
            if (matches.Count > 1)
                throw new InvalidOperationException("DMF 联机框架插件目录包含重复 DLL：" + required);
            picked.Add(matches[0]);
        }
        if (missing.Count > 0)
            throw new InvalidOperationException(
                "DMF 联机框架插件不完整，缺少：" + string.Join("、", missing) + "。拒绝导入；请选择包含完整 plugins 的正式安装包或插件目录。");
        picked.Sort((a, b) => ComparePaths(a.Rel, b.Rel));
        return picked;
    }

    private static string ReadDmfVersion(string path, string pluginVersion)
    {
        long length;
        try { length = new FileInfo(path).Length; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException("无法读取 dmf-version.txt 信息: " + ex.Message, ex);
        }
        if (length <= 0) throw new InvalidOperationException("dmf-version.txt 为空，拒绝导入。");
        if (length > MaxDmfVersionFileBytes)
            throw new InvalidOperationException("dmf-version.txt 过大，拒绝导入。");

        string raw;
        try { raw = File.ReadAllText(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException("读取 dmf-version.txt 失败: " + ex.Message, ex);
        }
        string value = raw.Trim().Trim('\uFEFF').Trim();
        if (value.Length == 0) throw new InvalidOperationException("dmf-version.txt 为空，拒绝导入。");
        if (value.Length > MaxDmfVersionLength)
            throw new InvalidOperationException($"dmf-version.txt 版本长度超过 {MaxDmfVersionLength} 个字符，拒绝导入。");
        if (!IsValidDmfVersionFormat(value))
            throw new InvalidOperationException("dmf-version.txt 版本格式无效，拒绝导入：" + value);

        int dash = value.IndexOf('-');
        string numeric = dash >= 0 ? value.Substring(0, dash) : value;
        string expected = (pluginVersion ?? "").Trim();
        if (!string.Equals(numeric, expected, StringComparison.Ordinal))
            throw new InvalidOperationException(
                $"dmf-version.txt 数字部分 {numeric} 与插件版本 {expected} 不一致，拒绝导入。");

        ValidateSegment(value, "dmf-version.txt 版本");
        Fs.Name(value);
        return value;
    }

    private static bool IsValidDmfVersionFormat(string value)
    {
        int dash = value.IndexOf('-');
        string numeric = dash >= 0 ? value.Substring(0, dash) : value;
        string suffix = dash >= 0 ? value.Substring(dash + 1) : "";
        string[] parts = numeric.Split('.');
        if (parts.Length != 4) return false;
        foreach (string part in parts)
        {
            if (part.Length == 0) return false;
            foreach (char c in part)
            {
                if (c < '0' || c > '9') return false;
            }
        }
        if (dash < 0) return true;
        if (suffix.Length == 0) return false;
        bool needAlnum = true;
        foreach (char c in suffix)
        {
            bool alnum = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z');
            if (alnum)
            {
                needAlnum = false;
                continue;
            }
            if ((c == '.' || c == '-') && !needAlnum)
            {
                needAlnum = true;
                continue;
            }
            return false;
        }
        return !needAlnum;
    }

    private static List<(string Rel, string Full)> SelectPayloadFiles(string baseDir, string kind, string[] baseRootParts, string? manifestPath)
    {
        var result = new List<(string Rel, string Full)>();
        var stack = new Stack<(string Dir, string[] RelParts, string[] RootParts)>();
        stack.Push((baseDir, Array.Empty<string>(), baseRootParts));
        while (stack.Count > 0)
        {
            var (dir, relParts, rootParts) = stack.Pop();
            foreach (var info in ListChildren(dir))
            {
                ThrowIfReparse(info, "包插件目录");
                string name = info.Name;
                ValidateSegment(name, "包插件条目");
                string[] relChild = AppendPart(relParts, name);
                string[] rootChild = AppendPart(rootParts, name);
                if (info is DirectoryInfo d)
                {
                    if (SkipDirectory(rootChild, kind)) continue;
                    stack.Push((d.FullName, relChild, rootChild));
                }
                else if (info is FileInfo f)
                {
                    if (manifestPath is not null && PathsEqual(f.FullName, manifestPath)) continue;
                    if (IsForbiddenFileName(name)) continue;
                    if (IsGameOverwriteFile(name) || IsLoaderBinary(name)) continue;
                    result.Add((string.Join("/", relChild), f.FullName));
                }
                else
                {
                    throw new InvalidOperationException("包包含未知条目: " + name);
                }
            }
        }
        result.Sort((a, b) => ComparePaths(a.Rel, b.Rel));
        return result;
    }

    // Only unwrap recognized distributions. An ordinary plugin folder may be
    // part of the runtime path (for example DarkwoodRandomizer/CharacterPools).
    private static string ResolveWrapper(string root)
    {
        string current = root;
        while (true)
        {
            if (File.Exists(Path.Combine(current, "mod.json")) ||
                Directory.Exists(Path.Combine(current, "BepInEx", "plugins")) ||
                Directory.Exists(Path.Combine(current, "plugins")) ||
                Directory.Exists(Path.Combine(current, "Payload", "Plugin")) ||
                IsDmfInstallerRoot(current, out _)) return current;
            var entries = ListChildren(current);
            if (entries.Count != 1 || entries[0] is not DirectoryInfo child) return root;
            ThrowIfReparse(child, "安装包包装目录");
            current = child.FullName;
        }
    }

    private static bool IsLoaderBinary(string name) => name.ToLowerInvariant() is
        "bepinex.dll" or "bepinex.preloader.dll" or "bepinex.harmony.dll" or "doorstop.dll";

    private static void IncludeResources(List<(string Rel, string Full)> files, string root, string pluginDir)
    {
        var paths = files.Select(x => x.Rel).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var parent in new[] { root, Path.GetDirectoryName(pluginDir)! }.Distinct(StringComparer.OrdinalIgnoreCase))
        foreach (string folder in new[] { "Translation", "Translations", "Fonts", "Localization", "Languages", "Resources", "Assets" })
        {
            if (folder == "Translation" && Path.GetFileName(parent).Equals("BepInEx", StringComparison.OrdinalIgnoreCase)) continue;
            string dir = Path.Combine(parent, folder);
            if (!Directory.Exists(dir) || PathsEqual(dir, pluginDir)) continue;
            ThrowIfReparse(new DirectoryInfo(dir), "插件资源目录");
            foreach (var file in SelectPayloadFiles(dir, "resources", new[] { folder }, null))
            {
                if (file.Rel.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("外部资源目录包含 DLL，请单独选择插件：" + folder);
                string rel = folder + "/" + file.Rel;
                if (!paths.Add(rel))
                    throw new InvalidOperationException("插件和外部资源路径重复：" + rel);
                files.Add((rel, file.Full));
            }
        }
        files.Sort((a,b) => ComparePaths(a.Rel,b.Rel));
    }

    private static string BuildSuffix(string hash) => "+dmm." + hash[..16].ToLowerInvariant();

    internal static string DependencyVersion(string version, string hash)
    {
        if (string.IsNullOrEmpty(hash) || hash.Length != 64) return version;
        var suffix = BuildSuffix(hash);
        return version.EndsWith(suffix, StringComparison.Ordinal) ? version[..^suffix.Length] : version;
    }

    private static bool SeparateBuild(Layout layout, Mod mod, string hash)
    {
        // Never rewrite the original store entry. Keep Commit's independent
        // integrity checks for stale previews and conflicting variant paths.
        var package = layout.Package(mod);
        Fs.Guard(package);
        if (!Directory.Exists(package)) return false;
        ValidatePackageLayout(package, requireOriginal: false);
        var payload = Path.Combine(package, "payload");
        ValidatePayloadTree(payload);
        var previous = Fs.Tree(payload);
        var saved = Fs.Read<Mod>(Path.Combine(package, "mod.json"));
        if (!string.Equals(previous, saved.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("原模组包内容校验失败，请先修复模组库。");
        if (string.Equals(previous, hash, StringComparison.OrdinalIgnoreCase)) return false;
        mod.Version += BuildSuffix(hash);
        ValidateModPathId(mod.Version, "Version");
        return true;
    }

    private static bool SkipDirectory(string[] rootParts, string kind)
    {
        if (rootParts.Length >= 2 && rootParts[^2].Equals("BepInEx", StringComparison.OrdinalIgnoreCase)
            && (rootParts[^1].Equals("core", StringComparison.OrdinalIgnoreCase)
                || rootParts[^1].Equals("patchers", StringComparison.OrdinalIgnoreCase)
                || rootParts[^1].Equals("config", StringComparison.OrdinalIgnoreCase))) return true;
        if (kind == "root" && rootParts.Length == 1)
        {
            string first = rootParts[0];
            if (first.Equals("BepInEx", StringComparison.OrdinalIgnoreCase)) return true;
            if (first.Equals("core", StringComparison.OrdinalIgnoreCase) || first.Equals("patchers", StringComparison.OrdinalIgnoreCase)) return true;
            if (IsGameOverwriteDir(first)) return true;
            if (first.Contains("doorstop", StringComparison.OrdinalIgnoreCase)) return true;
        }
        if (rootParts.Length >= 2
            && rootParts[0].Equals("BepInEx", StringComparison.OrdinalIgnoreCase)
            && (rootParts[1].Equals("core", StringComparison.OrdinalIgnoreCase) || rootParts[1].Equals("patchers", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }
        return false;
    }

    private static bool IsForbiddenFileName(string name)
    {
        string lower = name.ToLowerInvariant();
        if (lower == "winhttp.dll") return true;
        if (lower.Contains("doorstop")) return true;
        string ext = Path.GetExtension(lower);
        if (ScriptExeExtensions.Contains(ext)) return true;
        return false;
    }

    private static bool IsGameOverwriteDir(string name)
    {
        return name.EndsWith("_Data", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Managed", StringComparison.OrdinalIgnoreCase)
            || name.Equals("MonoBleedingEdge", StringComparison.OrdinalIgnoreCase)
            || name.Equals("StreamingAssets", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsGameOverwriteFile(string name)
    {
        string lower = name.ToLowerInvariant();
        if (lower == "assembly-csharp.dll" || lower == "assembly-csharp-firstpass.dll" || lower == "mono.dll") return true;
        return lower.StartsWith("unityengine", StringComparison.Ordinal) && lower.EndsWith(".dll", StringComparison.Ordinal);
    }

    private static void ValidateDirectoryTree(string root)
    {
        if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root))
            throw new InvalidOperationException("目录路径必须是绝对路径: " + root);
        string rootFull = NormalizeForCompare(root);
        if (!Directory.Exists(rootFull)) throw new InvalidOperationException("目录不存在: " + rootFull);
        if (PathIsReparse(rootFull)) throw new InvalidOperationException("目录不能是重解析点: " + rootFull);

        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var stack = new Stack<(string Dir, string[] Parts)>();
        stack.Push((rootFull, Array.Empty<string>()));
        int count = 0;
        long total = 0;

        while (stack.Count > 0)
        {
            var (dir, parts) = stack.Pop();
            foreach (var info in ListChildren(dir))
            {
                ThrowIfReparse(info, "包目录");
                string name = info.Name;
                ValidateSegment(name, "包目录条目");
                count++;
                if (count > MaxEntries) throw new InvalidOperationException($"包条目数超过 {MaxEntries} 上限");
                string[] childParts = AppendPart(parts, name);
                if (info is DirectoryInfo d)
                {
                    AddDirectoryPath(dirs, files, childParts, "包目录");
                    stack.Push((d.FullName, childParts));
                }
                else if (info is FileInfo f)
                {
                    long length;
                    try { length = f.Length; }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        throw new InvalidOperationException("无法读取文件大小: " + f.FullName, ex);
                    }
                    if (length < 0 || length > MaxFileBytes)
                        throw new InvalidOperationException($"单文件超过 256MB 上限: {string.Join("/", childParts)}");
                    if (total > MaxTotalBytes - length)
                        throw new InvalidOperationException("包总大小超过 1GB 上限");
                    total += length;
                    AddFilePath(dirs, files, childParts, "包文件");
                }
                else
                {
                    throw new InvalidOperationException("包包含未知条目: " + name);
                }
            }
        }
    }

    internal static void ExtractZip(string zipPath, string destRoot)
    {
        if (!File.Exists(zipPath)) throw new InvalidOperationException("压缩包不存在: " + zipPath);
        try
        {
            using var fs = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var archive = new ZipArchive(fs, ZipArchiveMode.Read, false);
            var entries = archive.Entries;
            if (entries.Count == 0) throw new InvalidOperationException("压缩包为空");
            if (entries.Count > MaxEntries) throw new InvalidOperationException($"压缩包条目数超过 {MaxEntries} 上限");

            var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            long declaredTotal = 0;
            long writtenTotal = 0;

            foreach (var entry in entries)
            {
                string[] parts = NormalizeZipEntryName(entry.FullName, out bool isDirectory, out string rel);
                if (isDirectory)
                {
                    AddDirectoryPath(dirs, files, parts, "压缩包目录");
                    string destDir = Path.Combine(new[] { destRoot }.Concat(parts).ToArray());
                    EnsureUnder(destDir, destRoot);
                    Directory.CreateDirectory(destDir);
                    continue;
                }

                int unixMode = (entry.ExternalAttributes >> 16) & 0xFFFF;
                if ((unixMode & 0xF000) == 0xA000)
                    throw new InvalidOperationException("压缩包包含符号链接条目，拒绝导入: " + rel);

                long length = entry.Length;
                if (length < 0 || length > MaxFileBytes)
                    throw new InvalidOperationException("压缩条目超过单文件 256MB 上限: " + rel);
                if (declaredTotal > MaxTotalBytes - length)
                    throw new InvalidOperationException("压缩包解压后总大小超过 1GB 上限");
                declaredTotal += length;

                AddFilePath(dirs, files, parts, "压缩包文件");
                string destFile = Path.Combine(new[] { destRoot }.Concat(parts).ToArray());
                EnsureUnder(destFile, destRoot);
                string? parent = Path.GetDirectoryName(destFile);
                if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);

                using var input = entry.Open();
                using var output = new FileStream(destFile, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                byte[] buffer = new byte[81920];
                long fileWritten = 0;
                int read;
                while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                {
                    fileWritten += read;
                    writtenTotal += read;
                    if (fileWritten > MaxFileBytes)
                        throw new InvalidOperationException("压缩条目解压后超过单文件 256MB 上限: " + rel);
                    if (writtenTotal > MaxTotalBytes)
                        throw new InvalidOperationException("压缩包解压后总大小超过 1GB 上限");
                    output.Write(buffer, 0, read);
                }
                if (fileWritten != length)
                    throw new InvalidOperationException("压缩条目实际大小与声明不一致: " + rel);
            }
        }
        catch (InvalidOperationException) { throw; }
        catch (InvalidDataException ex)
        {
            throw new InvalidOperationException("压缩包损坏或格式无效: " + ex.Message, ex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            throw new InvalidOperationException("解压压缩包失败: " + ex.Message, ex);
        }
    }

    private static string[] NormalizeZipEntryName(string rawName, out bool isDirectory, out string relativePath)
    {
        if (string.IsNullOrEmpty(rawName)) throw new InvalidOperationException("压缩包包含空条目名");
        string n = rawName.Replace('\\', '/');
        if (n.IndexOf('\0') >= 0) throw new InvalidOperationException("压缩包包含非法空字符路径");
        if (n.StartsWith("/", StringComparison.Ordinal))
            throw new InvalidOperationException("压缩包包含绝对路径: " + rawName);
        if (n.Length >= 2 && char.IsLetter(n[0]) && n[1] == ':')
            throw new InvalidOperationException("压缩包包含绝对路径: " + rawName);
        if (n.Contains(':'))
            throw new InvalidOperationException("压缩包包含非法路径: " + rawName);
        isDirectory = n.EndsWith("/", StringComparison.Ordinal);
        if (isDirectory) n = n.TrimEnd('/');
        if (n.Length == 0) throw new InvalidOperationException("压缩包包含空路径: " + rawName);
        string[] rawParts = n.Split('/');
        var parts = new List<string>();
        foreach (string part in rawParts)
        {
            if (part.Length == 0) throw new InvalidOperationException("压缩包路径包含空段: " + rawName);
            if (part == ".") continue;
            ValidateSegment(part, "压缩包条目 " + rawName);
            parts.Add(part);
        }
        if (parts.Count == 0) throw new InvalidOperationException("压缩包条目路径无效: " + rawName);
        relativePath = string.Join("/", parts);
        return parts.ToArray();
    }

    private static string[] ValidatePayloadTree(string payloadDir)
    {
        return ValidatePayloadTreeCore(payloadDir);
    }

    private static string[] ValidatePayloadTreeCore(string payloadDir)
    {
        if (!Directory.Exists(payloadDir)) throw new InvalidOperationException("payload 目录不存在: " + payloadDir);
        if (PathIsReparse(payloadDir)) throw new InvalidOperationException("payload 不能是重解析点");

        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();
        var stack = new Stack<(string Dir, string[] Parts)>();
        stack.Push((NormalizeForCompare(payloadDir), Array.Empty<string>()));
        int count = 0;
        long total = 0;
        int dllCount = 0;

        while (stack.Count > 0)
        {
            var (dir, parts) = stack.Pop();
            foreach (var info in ListChildren(dir))
            {
                ThrowIfReparse(info, "payload");
                string name = info.Name;
                ValidateSegment(name, "payload 条目");
                count++;
                if (count > MaxEntries) throw new InvalidOperationException($"payload 条目数超过 {MaxEntries} 上限");
                string[] childParts = AppendPart(parts, name);
                if (info is DirectoryInfo d)
                {
                    AddDirectoryPath(dirs, files, childParts, "payload 目录");
                    stack.Push((d.FullName, childParts));
                }
                else if (info is FileInfo f)
                {
                    if (IsForbiddenFileName(name) || (childParts.Length == 1 && IsGameOverwriteFile(name)))
                        throw new InvalidOperationException("payload 包含禁止导入的文件: " + string.Join("/", childParts));
                    long length = f.Length;
                    if (length < 0 || length > MaxFileBytes)
                        throw new InvalidOperationException("payload 文件超过 256MB 上限: " + string.Join("/", childParts));
                    if (total > MaxTotalBytes - length)
                        throw new InvalidOperationException("payload 总大小超过 1GB 上限");
                    total += length;
                    AddFilePath(dirs, files, childParts, "payload 文件");
                    if (name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) dllCount++;
                    result.Add(string.Join("/", childParts));
                }
                else
                {
                    throw new InvalidOperationException("payload 包含未知条目: " + name);
                }
            }
        }
        if (result.Count == 0) throw new InvalidOperationException("payload 为空");
        if (dllCount == 0) throw new InvalidOperationException("payload 未包含插件 DLL");
        result.Sort(ComparePaths);
        return result.ToArray();
    }

    private static void ValidatePackageLayout(string folder, bool requireOriginal)
    {
        if (!Directory.Exists(folder)) throw new InvalidOperationException("包目录不存在: " + folder);
        if (PathIsReparse(folder)) throw new InvalidOperationException("包目录不能是重解析点: " + folder);
        bool hasMod = false, hasPayload = false, hasOrigZip = false, hasOrigDir = false;
        foreach (var entry in ListChildren(folder))
        {
            ThrowIfReparse(entry, "包目录");
            switch (entry.Name.ToLowerInvariant())
            {
                case "mod.json":
                    if (entry is not FileInfo) throw new InvalidOperationException("包目录中的 mod.json 不是文件");
                    hasMod = true;
                    break;
                case "payload":
                    if (entry is not DirectoryInfo) throw new InvalidOperationException("包目录中的 payload 不是目录");
                    hasPayload = true;
                    break;
                case "original.zip":
                    if (entry is not FileInfo) throw new InvalidOperationException("包目录中的 original.zip 不是文件");
                    hasOrigZip = true;
                    break;
                case "original":
                    if (entry is not DirectoryInfo) throw new InvalidOperationException("包目录中的 original 不是目录");
                    hasOrigDir = true;
                    break;
                default:
                    throw new InvalidOperationException("包目录包含不允许的条目: " + entry.Name);
            }
        }
        if (!hasMod) throw new InvalidOperationException("包目录缺少 mod.json");
        if (!hasPayload) throw new InvalidOperationException("包目录缺少 payload 目录");
        if (hasOrigZip && hasOrigDir) throw new InvalidOperationException("包目录不能同时包含 original.zip 和 original");
        if (requireOriginal && !hasOrigZip && !hasOrigDir)
            throw new InvalidOperationException("包目录缺少原始包副本（original.zip 或 original）");
    }

    private static Mod ValidateDraftMod(Mod source, string hash)
    {
        Mod mod = CloneNormalized(source);
        mod.Sha256 = hash;
        if (string.IsNullOrWhiteSpace(mod.Id)) throw new InvalidOperationException("缺少模组 ID，请填写映射后再提交");
        if (string.IsNullOrWhiteSpace(mod.Name)) throw new InvalidOperationException("缺少模组 Name，请填写映射后再提交");
        if (string.IsNullOrWhiteSpace(mod.Version)) throw new InvalidOperationException("缺少模组 Version，请填写映射后再提交");
        ValidateModPathId(mod.Id, "Id");
        ValidateModPathId(mod.Version, "Version");
        return mod;
    }

    private static Mod CloneNormalized(Mod source)
    {
        if (source is null) throw new InvalidOperationException("模组元数据不能为空");
        string[] tags = source.Tags ?? Array.Empty<string>();
        foreach (string tag in tags)
        {
            if (tag is null) throw new InvalidOperationException("Tags 不能包含 null");
        }
        string[] conflicts = source.Conflicts ?? Array.Empty<string>();
        foreach (string conflict in conflicts)
        {
            if (conflict is null) throw new InvalidOperationException("Conflicts 不能包含 null");
        }
        var dependencies = new Dictionary<string, string>();
        if (source.Dependencies is not null)
        {
            foreach (var pair in source.Dependencies)
            {
                if (string.IsNullOrWhiteSpace(pair.Key)) throw new InvalidOperationException("Dependencies 不能包含空键");
                if (pair.Value is null) throw new InvalidOperationException("Dependencies 不能包含 null 值: " + pair.Key);
                dependencies[pair.Key] = pair.Value;
            }
        }
        return new Mod
        {
            Id = source.Id ?? "",
            Name = source.Name ?? "",
            Version = source.Version ?? "",
            Author = source.Author ?? "",
            Description = source.Description ?? "",
            Tags = tags.ToArray(),
            Conflicts = conflicts.ToArray(),
            Dependencies = dependencies,
            Sha256 = source.Sha256 ?? "",
            Enabled = source.Enabled
        };
    }

    private static bool DeclarationsEqual(Mod a, Mod b)
    {
        if (!string.Equals(a.Id, b.Id, StringComparison.Ordinal)) return false;
        if (!string.Equals(a.Name, b.Name, StringComparison.Ordinal)) return false;
        if (!string.Equals(a.Version, b.Version, StringComparison.Ordinal)) return false;
        if (!string.Equals(a.Author, b.Author, StringComparison.Ordinal)) return false;
        if (!string.Equals(a.Description, b.Description, StringComparison.Ordinal)) return false;
        if (a.Enabled != b.Enabled) return false;
        if (!string.Equals(a.Sha256, b.Sha256, StringComparison.OrdinalIgnoreCase)) return false;
        if (!a.Tags.SequenceEqual(b.Tags, StringComparer.Ordinal)) return false;
        if (!a.Conflicts.SequenceEqual(b.Conflicts, StringComparer.Ordinal)) return false;
        if (a.Dependencies.Count != b.Dependencies.Count) return false;
        foreach (var pair in a.Dependencies)
        {
            if (!b.Dependencies.TryGetValue(pair.Key, out string? other)) return false;
            if (!string.Equals(pair.Value, other, StringComparison.Ordinal)) return false;
        }
        return true;
    }

    private static void ValidateModPathId(string value, string label)
    {
        if (string.IsNullOrWhiteSpace(value)) throw new InvalidOperationException($"{label} 不能为空");
        if (value != value.Trim()) throw new InvalidOperationException($"{label} 不能包含首尾空白");
        ValidateSegment(value, label);
        Fs.Name(value);
    }

    private static bool IsSafeSingleName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        if (value != value.Trim()) return false;
        if (value == "." || value == "..") return false;
        try
        {
            ValidateSegment(value, "值");
            Fs.Name(value);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool IsValidEntryName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        try
        {
            ValidateSegment(name, "store 目录");
            Fs.Name(name);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static void ValidateSegment(string segment, string context)
    {
        if (string.IsNullOrEmpty(segment)) throw new InvalidOperationException($"非法路径段（{context}）：为空");
        if (segment == "." || segment == "..") throw new InvalidOperationException($"非法路径段（{context}）：{segment}");
        if (segment.Length > 255) throw new InvalidOperationException($"非法路径段（{context}）：名称过长");
        foreach (char c in segment)
        {
            if (c < 32 || c == 127 || c == '<' || c == '>' || c == ':' || c == '"' || c == '|' || c == '?' || c == '*' || c == '/' || c == '\\')
                throw new InvalidOperationException($"非法路径段（{context}）：包含非法字符");
        }
        if (segment.EndsWith(".", StringComparison.Ordinal) || segment.EndsWith(" ", StringComparison.Ordinal))
            throw new InvalidOperationException($"非法路径段（{context}）：不能以点或空格结尾");
        int dot = segment.IndexOf('.');
        string stem = (dot >= 0 ? segment.Substring(0, dot) : segment).TrimEnd(' ');
        if (ReservedNames.Contains(stem))
            throw new InvalidOperationException($"非法设备名（{context}）：{segment}");
    }

    private static void AddDirectoryPath(HashSet<string> dirs, HashSet<string> files, string[] parts, string context)
    {
        for (int i = 1; i <= parts.Length; i++)
        {
            string p = JoinParts(parts, i);
            if (files.Contains(p))
                throw new InvalidOperationException($"路径冲突（{context}）：{p}");
            dirs.Add(p);
        }
    }

    private static void AddFilePath(HashSet<string> dirs, HashSet<string> files, string[] parts, string context)
    {
        string full = JoinParts(parts, parts.Length);
        if (files.Contains(full) || dirs.Contains(full))
            throw new InvalidOperationException($"路径重复或大小写冲突（{context}）：{full}");
        for (int i = 1; i < parts.Length; i++)
        {
            string prefix = JoinParts(parts, i);
            if (files.Contains(prefix))
                throw new InvalidOperationException($"文件与目录冲突（{context}）：{prefix}");
            dirs.Add(prefix);
        }
        files.Add(full);
    }

    private static string JoinParts(string[] parts, int count)
    {
        return count == 1 ? parts[0] : string.Join("/", parts, 0, count);
    }

    private static string[] AppendPart(string[] parts, string value)
    {
        var result = new string[parts.Length + 1];
        Array.Copy(parts, result, parts.Length);
        result[parts.Length] = value;
        return result;
    }

    private static int ComparePaths(string a, string b)
    {
        int c = StringComparer.OrdinalIgnoreCase.Compare(a, b);
        return c != 0 ? c : StringComparer.Ordinal.Compare(a, b);
    }

    private static string ReadManifestText(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            if (fi.Length > MaxManifestBytes) throw new InvalidOperationException("mod.json 文件过大");
            return File.ReadAllText(path);
        }
        catch (InvalidOperationException) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException("读取 mod.json 失败: " + ex.Message, ex);
        }
    }

    private static void EnsureSafeDirectory(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            throw new InvalidOperationException("目录路径必须是绝对路径: " + path);
        string full = NormalizeForCompare(path);
        Fs.Guard(full);
        if (File.Exists(full) && !Directory.Exists(full))
            throw new InvalidOperationException("路径被文件占用: " + full);
        if (Directory.Exists(full))
        {
            if (PathIsReparse(full)) throw new InvalidOperationException("目录不能是重解析点: " + full);
            return;
        }
        try { Directory.CreateDirectory(full); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException("创建目录失败: " + full + "（" + ex.Message + "）", ex);
        }
        Fs.Guard(full);
        if (PathIsReparse(full)) throw new InvalidOperationException("目录不能是重解析点: " + full);
    }

    private static string CreateUniqueDir(string parent, string baseName)
    {
        string name = baseName;
        for (int attempt = 0; attempt < 16; attempt++)
        {
            string candidate = Path.Combine(parent, name);
            if (!Directory.Exists(candidate) && !File.Exists(candidate))
            {
                try { Directory.CreateDirectory(candidate); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    throw new InvalidOperationException("创建临时目录失败: " + candidate + "（" + ex.Message + "）", ex);
                }
                return candidate;
            }
            name = baseName + "-" + Guid.NewGuid().ToString("N")[..8];
        }
        throw new InvalidOperationException("无法创建唯一临时目录: " + baseName);
    }

    internal static void DiscardMarketPreview(Preview preview) => TryDelete(preview.Folder);

    private static void TryDelete(string? dir)
    {
        if (string.IsNullOrEmpty(dir)) return;
        try
        {
            if (Directory.Exists(dir) && !IsReparsePathSafe(dir))
                Directory.Delete(dir, true);
        }
        catch (Exception)
        {
            // best-effort cleanup of isolated temporary directories only
        }
    }

    private static void TryDeleteIfEmpty(string dir)
    {
        try
        {
            if (Directory.Exists(dir) && !IsReparsePathSafe(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
                Directory.Delete(dir, false);
        }
        catch (Exception)
        {
            // best-effort cleanup only
        }
    }

    private static List<FileSystemInfo> ListChildren(string dir)
    {
        try
        {
            return new DirectoryInfo(dir)
                .EnumerateFileSystemInfos("*", EnumTop)
                .OrderBy(x => x.Name, StringComparer.Ordinal)
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException("无法枚举目录: " + dir + "（" + ex.Message + "）", ex);
        }
    }

    private static void ThrowIfReparse(FileSystemInfo info, string context)
    {
        bool reparse;
        try
        {
            reparse = (info.Attributes & FileAttributes.ReparsePoint) != 0 || info.LinkTarget is not null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            throw new InvalidOperationException($"无法读取条目属性（{context}）：{info.Name}", ex);
        }
        if (reparse) throw new InvalidOperationException($"包含重解析点（{context}）：{info.Name}");
    }

    private static bool IsReparseInfoSafe(FileSystemInfo info)
    {
        try
        {
            return (info.Attributes & FileAttributes.ReparsePoint) != 0 || info.LinkTarget is not null;
        }
        catch (Exception)
        {
            return true;
        }
    }

    private static bool PathIsReparse(string path)
    {
        try
        {
            if (!File.Exists(path) && !Directory.Exists(path)) return false;
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception)
        {
            return true;
        }
    }

    private static bool IsReparsePathSafe(string path)
    {
        try
        {
            if (!File.Exists(path) && !Directory.Exists(path)) return false;
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception)
        {
            return true;
        }
    }

    private static string NormalizeForCompare(string path)
    {
        string full = Path.GetFullPath(path);
        if (full.Length == 3 && full[1] == ':') return full;
        return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private static bool SameOrUnder(string path, string root)
    {
        string p = NormalizeForCompare(path);
        string r = NormalizeForCompare(root);
        if (string.Equals(p, r, StringComparison.OrdinalIgnoreCase)) return true;
        string prefix = r.EndsWith(Path.DirectorySeparatorChar) ? r : r + Path.DirectorySeparatorChar;
        return p.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private static bool PathsEqual(string a, string b)
    {
        return string.Equals(NormalizeForCompare(a), NormalizeForCompare(b), StringComparison.OrdinalIgnoreCase);
    }

    private static void EnsureUnder(string path, string root)
    {
        string p = Path.GetFullPath(path);
        string r = Path.GetFullPath(root);
        string prefix = r.EndsWith(Path.DirectorySeparatorChar) ? r : r + Path.DirectorySeparatorChar;
        if (!p.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("路径越界: " + path);
    }
}
