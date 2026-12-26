using System.Text.Json;

namespace Dmm;

public static class Checks
{
    public static List<Finding> Validate(Layout l, Profile p)
    {
        var findings = new List<Finding>();
        try
        {
            if (l is null)
            {
                findings.Add(Error("invalid-layout", "布局不能为空"));
                return findings;
            }
            if (p is null)
            {
                findings.Add(Error("invalid-profile", "配置不能为空"));
                return findings;
            }
            if (p.Mods is null)
            {
                findings.Add(Error("invalid-profile", "配置的模组列表不能为空"));
                return findings;
            }

            var enabled = new List<Mod>();
            foreach (var item in p.Mods)
            {
                if (item is null)
                {
                    findings.Add(Error("invalid-profile", "配置包含空的模组条目"));
                    continue;
                }
                if (item.Enabled) enabled.Add(item);
            }

            var seenProfileIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var entries = new List<(Mod Store, string PayloadDir, string[] Files)>();

            foreach (var pm in enabled)
            {
                string profileId = pm.Id ?? "";
                string profileVersion = pm.Version ?? "";
                if (string.IsNullOrWhiteSpace(profileId))
                {
                    findings.Add(Error("invalid-id", $"启用的模组缺少有效 id（version={profileVersion}）"));
                    continue;
                }
                if (!seenProfileIds.Add(profileId))
                    findings.Add(Error("duplicate-id", $"启用的模组存在重复 id：{profileId}"));
                if (string.IsNullOrWhiteSpace(profileVersion))
                {
                    findings.Add(Error("invalid-version", $"启用的模组缺少有效版本：{profileId}"));
                    continue;
                }

                string packageDir;
                try
                {
                    packageDir = l.Package(pm);
                }
                catch (Exception ex)
                {
                    findings.Add(Error("invalid-package", $"模组包路径无效（{profileId}@{profileVersion}）：{ex.Message}"));
                    continue;
                }

                try
                {
                    Fs.Guard(packageDir);
                }
                catch (Exception ex)
                {
                    findings.Add(Error("link", $"模组包路径含链接或重解析点（{profileId}@{profileVersion}）：{ex.Message}"));
                    continue;
                }

                if (!Directory.Exists(packageDir))
                {
                    findings.Add(Error("missing-package", $"store 中缺少已启用模组包：{profileId}@{profileVersion}"));
                    continue;
                }

                string payloadDir = Path.Combine(packageDir, "payload");
                bool payloadOk = true;
                try
                {
                    Fs.Guard(payloadDir);
                    if (!Directory.Exists(payloadDir))
                    {
                        findings.Add(Error("missing-payload", $"模组包缺少 payload 目录：{profileId}@{profileVersion}"));
                        payloadOk = false;
                    }
                }
                catch (Exception ex)
                {
                    findings.Add(Error("link", $"模组 payload 含链接或重解析点（{profileId}@{profileVersion}）：{ex.Message}"));
                    payloadOk = false;
                }

                string modJson = Path.Combine(packageDir, "mod.json");
                Mod? storeMod = null;
                try
                {
                    if (!Fs.Exists(modJson))
                    {
                        findings.Add(Error("missing-declaration", $"模组包缺少 mod.json 声明：{profileId}@{profileVersion}"));
                    }
                    else if ((File.GetAttributes(modJson) & FileAttributes.ReparsePoint) != 0)
                    {
                        findings.Add(Error("link", $"模组声明 mod.json 禁止链接：{profileId}@{profileVersion}"));
                    }
                    else
                    {
                        storeMod = Fs.Read<Mod>(modJson);
                        if (storeMod is null)
                            findings.Add(Error("invalid-declaration", $"模组声明 mod.json 为空：{profileId}@{profileVersion}"));
                    }
                }
                catch (Exception ex)
                {
                    findings.Add(Error("invalid-declaration", $"读取 store 真实声明失败（{profileId}@{profileVersion}）：{ex.Message}"));
                    storeMod = null;
                }

                if (storeMod is null) continue;

                string storeId = storeMod.Id ?? "";
                string storeVersion = storeMod.Version ?? "";
                if (string.IsNullOrWhiteSpace(storeId))
                    findings.Add(Error("invalid-declaration", $"store 声明的模组 id 为空（{profileId}@{profileVersion}）"));
                else if (!string.Equals(storeId, profileId, StringComparison.Ordinal))
                    findings.Add(Error("id-mismatch", $"store 声明的 id 与 profile 不一致：profile={profileId}，store={storeId}"));
                if (string.IsNullOrWhiteSpace(storeVersion))
                    findings.Add(Error("invalid-declaration", $"store 声明的模组版本为空（{profileId}@{profileVersion}）"));
                else if (!string.Equals(storeVersion, profileVersion, StringComparison.Ordinal))
                    findings.Add(Error("version-mismatch", $"store 声明的版本与 profile 不一致：{profileId} profile={profileVersion}，store={storeVersion}"));

                string storeSha = storeMod.Sha256 ?? "";
                string profileSha = pm.Sha256 ?? "";
                bool storeShaValid = IsSha256(storeSha);
                bool profileShaValid = IsSha256(profileSha);
                if (!storeShaValid)
                    findings.Add(Error("invalid-sha", $"store 声明的 SHA256 无效（{profileId}@{profileVersion}）：{storeSha}"));
                if (!profileShaValid)
                    findings.Add(Error("invalid-sha", $"profile 记录的 SHA256 无效（{profileId}@{profileVersion}）：{profileSha}"));

                string[] files = Array.Empty<string>();
                if (payloadOk)
                {
                    try
                    {
                        string actualSha = Fs.Tree(payloadDir) ?? "";
                        if (!IsSha256(actualSha))
                        {
                            findings.Add(Error("invalid-sha", $"无法得到 payload 的有效 SHA256（{profileId}@{profileVersion}）：{actualSha}"));
                        }
                        else
                        {
                            if (storeShaValid && !string.Equals(storeSha, actualSha, StringComparison.OrdinalIgnoreCase))
                                findings.Add(Error("sha-mismatch", $"store 声明的 SHA256 与 payload 实际内容不一致：{profileId}@{profileVersion}"));
                            if (profileShaValid && !string.Equals(profileSha, actualSha, StringComparison.OrdinalIgnoreCase))
                                findings.Add(Error("sha-mismatch", $"profile 记录的 SHA256 与 payload 实际内容不一致：{profileId}@{profileVersion}"));
                        }
                    }
                    catch (Exception ex)
                    {
                        findings.Add(Error("payload-read", $"计算 payload 摘要失败（{profileId}@{profileVersion}）：{ex.Message}"));
                    }

                    try
                    {
                        var listed = Fs.Files(payloadDir) ?? Array.Empty<string>();
                        var good = new List<string>();
                        foreach (var file in listed)
                        {
                            if (string.IsNullOrWhiteSpace(file)) continue;
                            try
                            {
                                if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                                {
                                    findings.Add(Error("link", $"payload 禁止链接：{file}"));
                                    continue;
                                }
                                good.Add(file);
                            }
                            catch (Exception ex)
                            {
                                findings.Add(Error("payload-read", $"读取 payload 文件失败：{file}：{ex.Message}"));
                            }
                        }
                        files = good.ToArray();
                    }
                    catch (Exception ex)
                    {
                        findings.Add(Error("payload-read", $"枚举 payload 文件失败（{profileId}@{profileVersion}）：{ex.Message}"));
                    }
                }

                entries.Add((storeMod, payloadDir, files));
            }

            var byId = new Dictionary<string, (Mod Store, string PayloadDir, string[] Files)>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in entries)
            {
                string id = entry.Store.Id ?? "";
                if (!string.IsNullOrWhiteSpace(id)) byId.TryAdd(id, entry);
            }

            foreach (var entry in entries)
            {
                var mod = entry.Store;
                string modId = mod.Id ?? "";
                var deps = mod.Dependencies;
                if (deps is null) continue;
                foreach (var kv in deps.OrderBy(x => x.Key, StringComparer.Ordinal))
                {
                    string depId = kv.Key ?? "";
                    string spec = kv.Value ?? "";
                    if (string.IsNullOrWhiteSpace(depId))
                    {
                        findings.Add(Error("invalid-dependency", $"模组 {modId} 存在空依赖 id"));
                        continue;
                    }
                    if (!TryParseConstraint(spec, out var clauses))
                    {
                        findings.Add(Error("invalid-dependency", $"模组 {modId} 对 {depId} 的依赖约束无效：{spec}"));
                        continue;
                    }
                    if (!byId.TryGetValue(depId, out var target))
                    {
                        findings.Add(Error("missing-dependency", $"模组 {modId} 依赖未启用的模组：{depId}（要求 {spec}）"));
                        continue;
                    }
                    string targetVersion = target.Store.Version ?? "";
                    targetVersion = Packages.DependencyVersion(targetVersion, target.Store.Sha256);
                    if (!Satisfies(targetVersion, clauses))
                        findings.Add(Error("dependency-version", $"模组 {modId} 依赖 {depId} {spec}，但已启用版本为 {targetVersion}"));
                }
            }

            var conflictPairs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in entries)
            {
                var mod = entry.Store;
                string modId = mod.Id ?? "";
                var conflicts = mod.Conflicts;
                if (conflicts is null) continue;
                foreach (var raw in conflicts)
                {
                    string other = raw ?? "";
                    if (string.IsNullOrWhiteSpace(other)) continue;
                    if (!byId.ContainsKey(other)) continue;
                    string a = modId;
                    string b = other;
                    string key = string.Compare(a, b, StringComparison.OrdinalIgnoreCase) <= 0
                        ? a + "\u0000" + b
                        : b + "\u0000" + a;
                    if (!conflictPairs.Add(key)) continue;
                    if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase))
                        findings.Add(Error("conflict", $"模组 {a} 声明与自身冲突"));
                    else
                        findings.Add(Error("conflict", $"已启用模组冲突：{a} 与 {b}"));
                }
            }

            var dllOwners = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            var guidOwners = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            var fileMap = new Dictionary<string, (string Hash, string Owner)>(StringComparer.OrdinalIgnoreCase);
            var dirSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var conflictedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var entry in entries)
            {
                string modId = entry.Store.Id ?? "";
                foreach (var file in entry.Files.OrderBy(x => x, StringComparer.Ordinal))
                {
                    string rel = NormalizeRelative(entry.PayloadDir, file);
                    if (rel.Length == 0)
                    {
                        findings.Add(Error("payload-read", $"payload 文件路径无效：{file}"));
                        continue;
                    }
                    string fileHash;
                    try
                    {
                        fileHash = Fs.Hash(file) ?? "";
                    }
                    catch (Exception ex)
                    {
                        findings.Add(Error("payload-read", $"计算文件摘要失败：{file}：{ex.Message}"));
                        continue;
                    }
                    if (!IsSha256(fileHash))
                    {
                        findings.Add(Error("payload-read", $"文件摘要不是有效 SHA256：{file}"));
                        continue;
                    }

                    int slash = rel.IndexOf('/');
                    while (slash >= 0)
                    {
                        dirSet.Add(rel.Substring(0, slash));
                        slash = rel.IndexOf('/', slash + 1);
                    }

                    if (fileMap.TryGetValue(rel, out var previous))
                    {
                        if (!string.Equals(previous.Hash, fileHash, StringComparison.OrdinalIgnoreCase) && conflictedPaths.Add(rel))
                            findings.Add(Error("path-conflict", $"相同路径提供冲突数据：{rel}（{previous.Owner} 与 {modId}）"));
                    }
                    else
                    {
                        fileMap[rel] = (fileHash, modId);
                    }

                    if (string.Equals(Path.GetExtension(file), ".dll", StringComparison.OrdinalIgnoreCase))
                    {
                        string baseName = Path.GetFileNameWithoutExtension(file);
                        if (!dllOwners.TryGetValue(baseName, out var dllList))
                        {
                            dllList = new List<string>();
                            dllOwners[baseName] = dllList;
                        }
                        string dllOwner = $"{modId}:{rel}";
                        if (!dllList.Contains(dllOwner)) dllList.Add(dllOwner);

                        try
                        {
                            var infos = Metadata.Scan(file) ?? Array.Empty<PluginInfo>();
                            foreach (var info in infos)
                            {
                                if (info is null) continue;
                                string rawGuid = info.Guid ?? "";
                                if (string.IsNullOrWhiteSpace(rawGuid)) continue;
                                string guidKey = NormalizeGuid(rawGuid);
                                if (!guidOwners.TryGetValue(guidKey, out var guidList))
                                {
                                    guidList = new List<string>();
                                    guidOwners[guidKey] = guidList;
                                }
                                string owner = $"{modId}:{rel}:{info.Name ?? ""}";
                                if (!guidList.Contains(owner)) guidList.Add(owner);
                            }
                        }
                        catch (Exception ex)
                        {
                            findings.Add(Error("scan-error", $"读取插件 DLL 声明失败：{modId}/{rel}：{ex.Message}"));
                        }
                    }
                }
            }

            foreach (var rel in fileMap.Keys.OrderBy(x => x, StringComparer.Ordinal))
            {
                if (dirSet.Contains(rel) && conflictedPaths.Add(rel))
                    findings.Add(Error("path-conflict", $"相同路径同时被用作文件与目录：{rel}"));
            }

            foreach (var kv in dllOwners.Where(x => x.Value.Count > 1).OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase))
                findings.Add(Error("duplicate-dll", $"启用的模组存在大小写不敏感的同名 DLL 基名 {kv.Key}：{string.Join("，", kv.Value)}"));

            // Check actual assembly metadata even when the package has a custom display ID.
            if (guidOwners.ContainsKey(NormalizeGuid(Manager.DmfAdapterId)) &&
                guidOwners.ContainsKey(NormalizeGuid("com.darkwoodmp.coop")))
                findings.Add(Error("multiple-network-owners", "DMF 与 DarkwoodMP 请分整合包启用。 Use separate profiles for DMF and DarkwoodMP."));

            foreach (var kv in guidOwners.Where(x => x.Value.Count > 1).OrderBy(x => x.Key, StringComparer.Ordinal))
                findings.Add(Error("duplicate-guid", $"启用的模组存在重复插件 GUID {kv.Key}：{string.Join("，", kv.Value)}"));
        }
        catch (Exception ex)
        {
            findings.Add(Error("validate-exception", $"校验发生异常：{ex.Message}"));
        }
        return findings;
    }

    public static string Lock(Profile p)
    {
        if (p is null) throw new InvalidOperationException("配置不能为空");
        var enabled = new List<Mod>();
        if (p.Mods is not null)
        {
            foreach (var item in p.Mods)
            {
                if (item is not null && item.Enabled) enabled.Add(item);
            }
        }
        var entries = enabled
            .Select(m => new
            {
                id = m.Id ?? "",
                version = m.Version ?? "",
                sha256 = (m.Sha256 ?? "").ToLowerInvariant()
            })
            .OrderBy(x => x.id, StringComparer.Ordinal)
            .ThenBy(x => x.version, StringComparer.Ordinal)
            .ThenBy(x => x.sha256, StringComparer.Ordinal)
            .ToArray();
        return JsonSerializer.Serialize(new { mods = entries });
    }

    public static bool SameLock(string ours, string theirs)
    {
        try
        {
            if (!TryParseLock(ours, out var a)) return false;
            if (!TryParseLock(theirs, out var b)) return false;
            if (a.Count != b.Count) return false;
            for (int i = 0; i < a.Count; i++)
            {
                if (!string.Equals(a[i].Id, b[i].Id, StringComparison.Ordinal) ||
                    !string.Equals(a[i].Version, b[i].Version, StringComparison.Ordinal) ||
                    !string.Equals(a[i].Sha256, b[i].Sha256, StringComparison.Ordinal))
                    return false;
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static void Assemble(Layout l, Profile p, string emptyPluginsDir)
    {
        if (l is null) throw new InvalidOperationException("布局不能为空");
        if (p is null) throw new InvalidOperationException("配置不能为空");

        var errors = Validate(l, p).Where(f => string.Equals(f.Level, "error", StringComparison.OrdinalIgnoreCase)).ToList();
        if (errors.Count > 0)
            throw new InvalidOperationException("组装前校验失败：" + string.Join("；", errors.Select(e => e.Message)));

        if (string.IsNullOrWhiteSpace(emptyPluginsDir) || !Path.IsPathFullyQualified(emptyPluginsDir))
            throw new InvalidOperationException("插件目标目录必须为绝对路径");

        string target;
        try
        {
            target = Path.GetFullPath(emptyPluginsDir);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("插件目标目录无效：" + ex.Message, ex);
        }

        try
        {
            Fs.Guard(target);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("插件目标目录禁止链接：" + ex.Message, ex);
        }

        try
        {
            Fs.Separate(target, l.Store);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("插件目标目录不能与 store 重叠：" + ex.Message, ex);
        }

        if (Fs.Exists(target))
        {
            if (!Directory.Exists(target))
                throw new InvalidOperationException("插件目标路径不是目录：" + target);
            bool hasEntries;
            try
            {
                hasEntries = Directory.EnumerateFileSystemEntries(target).Any();
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException("无法检查插件目标目录：" + ex.Message, ex);
            }
            if (hasEntries)
                throw new InvalidOperationException("插件目标目录必须为空：" + target);
        }

        try
        {
            if (!Directory.Exists(target)) Directory.CreateDirectory(target);
            var mods = new List<Mod>();
            if (p.Mods is not null)
            {
                foreach (var item in p.Mods)
                {
                    if (item is not null && item.Enabled) mods.Add(item);
                }
            }
            foreach (var mod in mods.OrderBy(m => m.Id ?? "", StringComparer.Ordinal))
            {
                string payloadDir = l.Payload(mod);
                Fs.Guard(payloadDir);
                CopyPayload(payloadDir, target);
            }
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("组装复制失败：" + ex.Message, ex);
        }
    }

    public static List<Finding> Drift(Layout l, Profile p, string pluginsDir)
        => Drift(l, p, pluginsDir, false);

    internal static List<Finding> Drift(Layout l, Profile p, string pluginsDir, bool identifyDmf)
    {
        var findings = new List<Finding>();
        try
        {
            if (l is null)
            {
                findings.Add(Error("invalid-layout", "布局不能为空"));
                return findings;
            }
            if (p is null)
            {
                findings.Add(Error("invalid-profile", "配置不能为空"));
                return findings;
            }

            findings.AddRange(Validate(l, p));

            if (p.Mods is null)
            {
                return findings;
            }

            if (string.IsNullOrWhiteSpace(pluginsDir) || !Path.IsPathFullyQualified(pluginsDir))
            {
                findings.Add(Error("invalid-path", "插件目录必须为绝对路径"));
                return findings;
            }

            string dir;
            try
            {
                dir = Path.GetFullPath(pluginsDir);
            }
            catch (Exception ex)
            {
                findings.Add(Error("invalid-path", $"插件目录无效：{ex.Message}"));
                return findings;
            }

            var expected = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var raw in p.Mods)
            {
                if (raw is null || !raw.Enabled) continue;
                try
                {
                    string payloadDir = l.Payload(raw);
                    Fs.Guard(payloadDir);
                    if (!Directory.Exists(payloadDir)) continue;
                    string[] files;
                    try
                    {
                        files = Fs.Files(payloadDir) ?? Array.Empty<string>();
                    }
                    catch (Exception ex)
                    {
                        findings.Add(Error("drift-source", $"读取载荷目录失败：{payloadDir}：{ex.Message}"));
                        continue;
                    }
                    foreach (var file in files.OrderBy(f => f, StringComparer.Ordinal))
                    {
                        if (string.IsNullOrWhiteSpace(file)) continue;
                        try
                        {
                            if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                            {
                                findings.Add(Error("link", $"载荷目录禁止链接：{file}"));
                                continue;
                            }
                        }
                        catch (Exception ex)
                        {
                            findings.Add(Error("drift-source", $"读取载荷文件失败：{file}：{ex.Message}"));
                            continue;
                        }
                        string rel = NormalizeRelative(payloadDir, file);
                        if (rel.Length == 0)
                        {
                            findings.Add(Error("drift-source", $"载荷文件路径无效：{file}"));
                            continue;
                        }
                        string hash;
                        try
                        {
                            hash = Fs.Hash(file) ?? "";
                        }
                        catch (Exception ex)
                        {
                            findings.Add(Error("drift-source", $"计算载荷文件摘要失败：{file}：{ex.Message}"));
                            continue;
                        }
                        if (!IsSha256(hash))
                        {
                            findings.Add(Error("drift-source", $"载荷文件摘要无效：{file}"));
                            continue;
                        }
                        expected.TryAdd(rel, hash);
                    }
                }
                catch (Exception ex)
                {
                    findings.Add(Error("drift-source", $"读取已启用载荷失败（{raw.Id}@{raw.Version}）：{ex.Message}"));
                }
            }

            try
            {
                Fs.Guard(dir);
            }
            catch (Exception ex)
            {
                findings.Add(Error("link", $"插件目录禁止链接或重解析点：{ex.Message}"));
                return findings;
            }

            if (!Directory.Exists(dir))
            {
                if (File.Exists(dir))
                    findings.Add(Error("invalid-dir", $"插件路径不是目录：{dir}"));
                else
                    findings.Add(Error("missing-dir", $"插件目录不存在：{dir}"));
                return findings;
            }

            var actual = new Dictionary<string, (string Full, string Hash)>(StringComparer.OrdinalIgnoreCase);
            var pending = new Stack<string>();
            pending.Push(dir);
            while (pending.Count > 0)
            {
                string current = pending.Pop();
                string[] items;
                try
                {
                    items = Directory.GetFileSystemEntries(current);
                }
                catch (Exception ex)
                {
                    findings.Add(Error("drift-read", $"读取插件目录失败：{current}：{ex.Message}"));
                    continue;
                }
                Array.Sort(items, StringComparer.Ordinal);
                foreach (var item in items)
                {
                    FileAttributes attrs;
                    try
                    {
                        attrs = File.GetAttributes(item);
                    }
                    catch (Exception ex)
                    {
                        findings.Add(Error("drift-read", $"读取插件条目失败：{item}：{ex.Message}"));
                        continue;
                    }
                    if ((attrs & FileAttributes.ReparsePoint) != 0)
                    {
                        findings.Add(Error("link", $"插件目录禁止链接：{item}"));
                        continue;
                    }
                    if ((attrs & FileAttributes.Directory) != 0)
                    {
                        pending.Push(item);
                        continue;
                    }
                    string rel = NormalizeRelative(dir, item);
                    if (rel.Length == 0)
                    {
                        findings.Add(Error("drift-read", $"插件文件相对路径无效：{item}"));
                        continue;
                    }
                    string hash;
                    try
                    {
                        hash = Fs.Hash(item) ?? "";
                    }
                    catch (Exception ex)
                    {
                        findings.Add(Error("drift-read", $"读取插件文件失败：{item}：{ex.Message}"));
                        continue;
                    }
                    actual[rel] = (item, hash);
                }
            }

            // Only group the diagnostic. Keep launch blocked until profile and lock agree.
            string? release = null;
            var dmf = p.Mods.FirstOrDefault(m => m?.Enabled == true && m.Id == Manager.DmfAdapterId);
            if (identifyDmf && dmf != null && findings.All(f => f.Level != "error"))
            {
                var subset = actual.Where(x => Packages.DmfFile(x.Key))
                    .ToDictionary(x => x.Key, x => x.Value.Hash);
                if (subset.Count == 8 && subset.Keys.All(expected.ContainsKey) &&
                    subset.Any(x => expected[x.Key] != x.Value) &&
                    Fs.Tree(l.Payload(dmf)) == dmf.Sha256 &&
                    Fs.Files(l.Payload(dmf)).Length == 8)
                {
                    release = Packages.DmfRelease(Fs.FlatDigest(subset));
                    if (release == dmf.Version) release = null;
                    if (release != null)
                        findings.Add(Error("dmf.manual", $"已识别手动安装的 DMF，启动前请同步整合包：{dmf.Version} → {release}") with { DetectedDmfVersion = release });
                }
            }
            foreach (var key in expected.Keys.OrderBy(k => k, StringComparer.Ordinal))
            {
                if (!actual.TryGetValue(key, out var found))
                {
                    findings.Add(Error("missing-file", $"插件目录缺失预期文件：{key}"));
                    continue;
                }
                if (!(release != null && Packages.DmfFile(key)) && !string.Equals(expected[key], found.Hash, StringComparison.OrdinalIgnoreCase))
                    findings.Add(Error("tampered", $"插件文件被篡改：{key}"));
            }

            foreach (var key in actual.Keys.OrderBy(k => k, StringComparer.Ordinal))
            {
                if (expected.ContainsKey(key)) continue;
                if (string.Equals(Path.GetExtension(key), ".dll", StringComparison.OrdinalIgnoreCase))
                    findings.Add(Error("extra-dll", $"插件目录包含额外 DLL：{key}"));
                else
                    findings.Add(Warn("unknown-file", $"插件目录包含未知文件：{key}"));
            }
        }
        catch (Exception ex)
        {
            findings.Add(Error("drift-exception", $"插件目录比对失败：{ex.Message}"));
        }
        return findings;
    }

    private static Finding Error(string code, string message) => new Finding("error", code, message);

    private static Finding Warn(string code, string message) => new Finding("warning", code, message);

    private static bool IsSha256(string? value)
    {
        if (value is null || value.Length != 64) return false;
        foreach (char c in value)
        {
            bool hex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
            if (!hex) return false;
        }
        return true;
    }

    private static bool IsCanonicalSha256(string? value)
    {
        if (value is null || value.Length != 64) return false;
        foreach (char c in value)
        {
            bool hex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f');
            if (!hex) return false;
        }
        return true;
    }

    private static string NormalizeGuid(string value)
    {
        string v = value.Trim();
        if (Guid.TryParse(v, out var parsed)) return parsed.ToString("D");
        return v.ToUpperInvariant();
    }

    private static string NormalizeRelative(string root, string full)
    {
        try
        {
            string rel = Path.GetRelativePath(root, full);
            if (string.IsNullOrEmpty(rel) || rel == "." || rel == ".." ||
                rel.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
                rel.StartsWith("../", StringComparison.Ordinal) ||
                Path.IsPathRooted(rel))
                return "";
            return rel.Replace('\\', '/');
        }
        catch
        {
            return "";
        }
    }

    private static bool TryParseLock(string? json, out List<(string Id, string Version, string Sha256)> entries)
    {
        entries = new List<(string Id, string Version, string Sha256)>();
        if (string.IsNullOrWhiteSpace(json)) return false;

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 32
            });
        }
        catch (JsonException)
        {
            return false;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;

            JsonElement? modsElement = null;
            foreach (var prop in root.EnumerateObject())
            {
                if (modsElement is null && prop.Name == "mods")
                {
                    modsElement = prop.Value;
                }
                else
                {
                    return false;
                }
            }
            if (modsElement is null || modsElement.Value.ValueKind != JsonValueKind.Array) return false;

            var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string? previousId = null;
            foreach (var item in modsElement.Value.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) return false;
                string? id = null;
                string? version = null;
                string? sha = null;
                int count = 0;
                foreach (var prop in item.EnumerateObject())
                {
                    count++;
                    switch (prop.Name)
                    {
                        case "id":
                            if (id is not null || prop.Value.ValueKind != JsonValueKind.String) return false;
                            id = prop.Value.GetString();
                            break;
                        case "version":
                            if (version is not null || prop.Value.ValueKind != JsonValueKind.String) return false;
                            version = prop.Value.GetString();
                            break;
                        case "sha256":
                            if (sha is not null || prop.Value.ValueKind != JsonValueKind.String) return false;
                            sha = prop.Value.GetString();
                            break;
                        default:
                            return false;
                    }
                }
                if (count != 3 || id is null || version is null || sha is null) return false;
                if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(version)) return false;
                if (!IsCanonicalSha256(sha)) return false;
                if (!seenIds.Add(id)) return false;
                if (previousId is not null && string.CompareOrdinal(previousId, id) >= 0) return false;
                previousId = id;
                entries.Add((id, version, sha));
            }
        }
        return true;
    }

    private static bool TryParseConstraint(string? spec, out List<(string Op, string Version)> clauses)
    {
        clauses = new List<(string Op, string Version)>();
        if (spec is null) return false;
        string s = spec.Trim();
        if (s.Length == 0) return false;
        if (s == "*") return true;

        int i = 0;
        while (i < s.Length)
        {
            string op = "";
            if (i + 1 < s.Length)
            {
                string two = s.Substring(i, 2);
                if (two == ">=" || two == "<=" || two == "==" || two == "!=")
                {
                    op = two;
                    i += 2;
                }
            }
            if (op.Length == 0 && (s[i] == '>' || s[i] == '<' || s[i] == '='))
            {
                op = s[i].ToString();
                i++;
            }
            while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
            if (i >= s.Length) return false;
            int start = i;
            while (i < s.Length && !char.IsWhiteSpace(s[i]) && s[i] != ',') i++;
            if (i == start) return false;
            string ver = s.Substring(start, i - start);
            if (!IsVersionToken(ver)) return false;
            clauses.Add((op.Length == 0 || op == "==" ? "=" : op, ver));

            while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
            if (i < s.Length && s[i] == ',')
            {
                i++;
                while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
                if (i >= s.Length) return false;
            }
        }
        return clauses.Count > 0;
    }

    private static bool IsVersionToken(string value)
    {
        if (value.Length == 0) return false;
        foreach (char c in value)
        {
            bool ok = char.IsLetterOrDigit(c) || c == '.' || c == '-' || c == '+' || c == '_';
            if (!ok) return false;
        }
        return true;
    }

    private static bool Satisfies(string installed, List<(string Op, string Version)> clauses)
    {
        foreach (var clause in clauses)
        {
            switch (clause.Op)
            {
                case "=":
                    if (!string.Equals(installed, clause.Version, StringComparison.Ordinal)) return false;
                    break;
                case "!=":
                    if (string.Equals(installed, clause.Version, StringComparison.Ordinal)) return false;
                    break;
                default:
                    int cmp = CompareVersions(installed, clause.Version);
                    if (clause.Op == ">=" && cmp < 0) return false;
                    if (clause.Op == "<=" && cmp > 0) return false;
                    if (clause.Op == ">" && cmp <= 0) return false;
                    if (clause.Op == "<" && cmp >= 0) return false;
                    break;
            }
        }
        return true;
    }

    private static int CompareVersions(string left, string right)
    {
        string a = left ?? "";
        string b = right ?? "";
        int plus = a.IndexOf('+');
        if (plus >= 0) a = a.Substring(0, plus);
        plus = b.IndexOf('+');
        if (plus >= 0) b = b.Substring(0, plus);

        string aPre = "";
        string bPre = "";
        int dash = a.IndexOf('-');
        if (dash >= 0)
        {
            aPre = a.Substring(dash + 1);
            a = a.Substring(0, dash);
        }
        dash = b.IndexOf('-');
        if (dash >= 0)
        {
            bPre = b.Substring(dash + 1);
            b = b.Substring(0, dash);
        }

        string[] aSegs = a.Split('.');
        string[] bSegs = b.Split('.');
        int n = Math.Max(aSegs.Length, bSegs.Length);
        for (int i = 0; i < n; i++)
        {
            string x = i < aSegs.Length ? aSegs[i] : "0";
            string y = i < bSegs.Length ? bSegs[i] : "0";
            int c = CompareSegment(x, y);
            if (c != 0) return c;
        }

        if (aPre.Length == 0 && bPre.Length == 0) return 0;
        if (aPre.Length == 0) return 1;
        if (bPre.Length == 0) return -1;

        string[] aPreSegs = aPre.Split('.');
        string[] bPreSegs = bPre.Split('.');
        int m = Math.Max(aPreSegs.Length, bPreSegs.Length);
        for (int i = 0; i < m; i++)
        {
            if (i >= aPreSegs.Length) return -1;
            if (i >= bPreSegs.Length) return 1;
            bool an = IsDigits(aPreSegs[i]);
            bool bn = IsDigits(bPreSegs[i]);
            int c;
            if (an && bn) c = CompareNumeric(aPreSegs[i], bPreSegs[i]);
            else if (an != bn) c = an ? -1 : 1;
            else c = string.Compare(aPreSegs[i], bPreSegs[i], StringComparison.OrdinalIgnoreCase);
            if (c != 0) return c;
        }
        return 0;
    }

    private static int CompareSegment(string x, string y)
    {
        bool xn = IsDigits(x);
        bool yn = IsDigits(y);
        if (xn && yn) return CompareNumeric(x, y);
        if (xn != yn) return xn ? -1 : 1;
        return string.Compare(x, y, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsDigits(string value)
    {
        if (value.Length == 0) return false;
        foreach (char c in value)
        {
            if (c < '0' || c > '9') return false;
        }
        return true;
    }

    private static int CompareNumeric(string x, string y)
    {
        string a = x.TrimStart('0');
        string b = y.TrimStart('0');
        if (a.Length != b.Length) return a.Length < b.Length ? -1 : 1;
        return string.CompareOrdinal(a, b);
    }

    private static void CopyPayload(string payloadDir, string targetDir)
    {
        var pending = new Stack<string>();
        pending.Push(payloadDir);
        while (pending.Count > 0)
        {
            string current = pending.Pop();
            string relDir = Path.GetRelativePath(payloadDir, current);
            string destDir = relDir == "." ? targetDir : Path.Combine(targetDir, relDir);
            Directory.CreateDirectory(destDir);

            string[] items;
            try
            {
                items = Directory.GetFileSystemEntries(current);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"无法读取载荷目录：{current}：{ex.Message}", ex);
            }
            Array.Sort(items, StringComparer.Ordinal);
            foreach (var item in items)
            {
                FileAttributes attrs;
                try
                {
                    attrs = File.GetAttributes(item);
                }
                catch (Exception ex)
                {
                    throw new InvalidOperationException($"无法读取载荷条目：{item}：{ex.Message}", ex);
                }
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidOperationException($"载荷目录禁止链接：{item}");
                if ((attrs & FileAttributes.Directory) != 0)
                {
                    pending.Push(item);
                    continue;
                }

                string rel = Path.GetRelativePath(payloadDir, item);
                if (rel == "." || rel == ".." ||
                    rel.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
                    rel.StartsWith("../", StringComparison.Ordinal) ||
                    Path.IsPathRooted(rel))
                    throw new InvalidOperationException($"载荷文件路径无效：{item}");

                string dest = Path.Combine(targetDir, rel);
                string? parent = Path.GetDirectoryName(dest);
                if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                try
                {
                    File.Copy(item, dest, true);
                }
                catch (Exception ex)
                {
                    throw new InvalidOperationException($"复制载荷文件失败：{item} -> {dest}：{ex.Message}", ex);
                }
            }
        }
    }
}
