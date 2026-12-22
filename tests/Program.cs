using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dmm;

namespace BepInEx
{
    // 测试程序集自定义的 BepInPlugin 特性，仅用于检验 Metadata.Scan，不依赖真实游戏 DLL 或 BepInEx 包。
    [AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
    public sealed class BepInPlugin : Attribute
    {
        public BepInPlugin(string guid, string name, string version)
        {
            GUID = guid;
            Name = name;
            Version = version;
        }

        public string GUID { get; }
        public string Name { get; }
        public string Version { get; }
    }
}

namespace Dmm.Tests
{
    internal static class SamplePluginInfo
    {
        public const string Guid = "dmm.tests.sample";
        public const string Name = "Sample Plugin";
        public const string Version = "1.2.3";
    }

    [BepInEx.BepInPlugin(SamplePluginInfo.Guid, SamplePluginInfo.Name, SamplePluginInfo.Version)]
    public sealed class MetaSamplePlugin
    {
    }

    public static class Program
    {
        private sealed class TestFailure : Exception
        {
            public TestFailure(string message) : base(message)
            {
            }
        }

        private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
        private static readonly List<string> Failures = new();
        private static int _passed;
        private static int _failed;

        public static int Main(string[] args)
        {
            try
            {
                Console.OutputEncoding = new UTF8Encoding(false);
            }
            catch
            {
                // 控制台编码设置失败不影响回归执行与退出码。
            }

            string? envRoot = Environment.GetEnvironmentVariable("DMM_TEST_ROOT");
            if (string.IsNullOrWhiteSpace(envRoot))
            {
                Console.WriteLine("FAIL | environment | 未设置 DMM_TEST_ROOT，拒绝运行（不访问默认目录、用户目录或真实游戏）。");
                Console.WriteLine("SUMMARY: total=1 passed=0 failed=1");
                return 1;
            }

            if (!Path.IsPathFullyQualified(envRoot))
            {
                Console.WriteLine("FAIL | environment | DMM_TEST_ROOT 必须是绝对路径：" + envRoot);
                Console.WriteLine("SUMMARY: total=1 passed=0 failed=1");
                return 1;
            }

            string envFull;
            try
            {
                envFull = Path.GetFullPath(envRoot);
            }
            catch (Exception ex)
            {
                Console.WriteLine("FAIL | environment | DMM_TEST_ROOT 无效：" + Describe(ex));
                Console.WriteLine("SUMMARY: total=1 passed=0 failed=1");
                return 1;
            }

            string root;
            do
            {
                string stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff");
                root = Path.Combine(envFull, "dmm-regression-" + stamp + "-" + Guid.NewGuid().ToString("N")[..8]);
            } while (Directory.Exists(root));

            try
            {
                Directory.CreateDirectory(root);
            }
            catch (Exception ex)
            {
                Console.WriteLine("FAIL | environment | 无法在 DMM_TEST_ROOT 下创建唯一假文件夹：" + Describe(ex));
                Console.WriteLine("SUMMARY: total=1 passed=0 failed=1");
                return 1;
            }

            Console.WriteLine("INFO | DMM_TEST_ROOT = " + envFull);
            Console.WriteLine("INFO | unique test root = " + root);

            Run("Fs.Name 校验", TestFsName);
            Run("Fs 基础（树/复制/JSON/哈希）", () => TestFsBasics(root));
            Run("ZipSlip 拒绝", () => TestZipSlip(root));
            Run("归档与文件夹导入", () => TestArchiveAndFolderImport(root));
            Run("嵌套安装包、外置资源和重号构建", () => TestSplitInstaller(root));
            Run("Metadata 扫描测试程序集样本", () => TestMetadataScan(root));
            Run("无 manifest 元数据适配", () => TestNoManifestAdaptation(root));
            Run("错误哈希拒绝提交", () => TestWrongHash(root));
            Run("篡改 store 载荷被 Checks 检出", () => TestStoreTamperDetected(root));
            Run("冲突检测", () => TestConflicts(root));
                Run("特殊安装包分类", () => TestSpecialPackages(root));
            Run("依赖检测", () => TestDependencies(root));
            Run("锁一致性", () => TestLockConsistency(root));
            Run("Checks.Assemble 与 Drift", () => TestAssembleAndDrift(root));
            Run("快照完整性与恢复前再备份", () => TestVaultSnapshotAndRestore(root));
            Run("快照篡改拒绝", () => TestVaultTamperRejected(root));
            Run("零文件快照规则", () => TestVaultZeroSnapshot(root));
            Run("配置软删与备份恢复", () => TestProfilesSoftDelete(root));
            Run("日志追加", () => TestLogAppend(root));
            Run("Junction 创建移除保留目标", () => TestJunction(root));
            Run("LifecycleTests.Run 独立套件", () => LifecycleTests.Run(root));

            if (Environment.GetEnvironmentVariable("DMM_RUNTIME_TEST") == "1")
                Run("Runtime integration", () => RuntimeTests.Check(Path.Combine(root,"runtime")));
            int total = _passed + _failed;
            Console.WriteLine($"SUMMARY: total={total} passed={_passed} failed={_failed}");
            if (_failed > 0)
            {
                Console.WriteLine("FAILED ITEMS:");
                foreach (string failure in Failures)
                    Console.WriteLine("  - " + failure);
                return 1;
            }
            if (total == 0 || _passed == 0)
            {
                Console.WriteLine("FAIL | 未执行任何测试项（拒绝空跑）");
                return 1;
            }
            Console.WriteLine("RESULT: ALL " + _passed + " ITEMS PASSED");
            return 0;
        }

        private static void Run(string name, Action test)
        {
            try
            {
                test();
                _passed++;
                Console.WriteLine("PASS | " + name);
            }
            catch (Exception ex)
            {
                _failed++;
                string detail = Describe(ex);
                Console.WriteLine("FAIL | " + name + " | " + detail);
                if (!string.IsNullOrWhiteSpace(ex.StackTrace))
                {
                    foreach (string line in ex.StackTrace.Split('\n').Take(4))
                        Console.WriteLine("       " + line.Trim());
                }
                Failures.Add(name + " => " + detail);
            }
        }

        private static string Describe(Exception ex)
        {
            var builder = new StringBuilder();
            if (ex is TestFailure)
                builder.Append("断言失败: ").Append(ex.Message);
            else
                builder.Append(ex.GetType().Name).Append(": ").Append(ex.Message);
            for (Exception? inner = ex.InnerException; inner != null; inner = inner.InnerException)
                builder.Append(" -> ").Append(inner.GetType().Name).Append(": ").Append(inner.Message);
            return builder.ToString();
        }

        // -----------------------------------------------------------------
        // 测试数据与断言辅助
        // -----------------------------------------------------------------

        private static string NewCase(string root, string name)
        {
            string dir = Path.Combine(root, "case-" + name + "-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static Layout NewLayout(string caseDir)
        {
            return new Layout(Path.Combine(caseDir, "manager"));
        }

        private static string CopyDll(string caseDir, string fileName, bool core)
        {
            string fixtures = Path.Combine(caseDir, "fixtures");
            Directory.CreateDirectory(fixtures);
            string dest = Path.Combine(fixtures, fileName);
            string? source = core ? typeof(Fs).Assembly.Location : typeof(MetaSamplePlugin).Assembly.Location;
            if (string.IsNullOrWhiteSpace(source) || !File.Exists(source))
                throw new TestFailure("无法定位当前测试程序集文件：" + (source ?? "(null)"));
            File.Copy(source, dest, true);
            return dest;
        }

        private static Preview InspectWithDll(Layout l, string caseDir, string tag, string dllPath, string payloadName)
        {
            string src = Path.Combine(caseDir, "sources", tag);
            string plugins = Path.Combine(src, "BepInEx", "plugins");
            if (Directory.Exists(src))
                throw new TestFailure("测试源目录重复：" + src);
            Directory.CreateDirectory(plugins);
            File.Copy(dllPath, Path.Combine(plugins, payloadName), true);
            return Packages.Inspect(l, src);
        }

        private static void CreateZip(string path, params (string Name, byte[] Content)[] entries)
        {
            using var fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            using var archive = new ZipArchive(fs, ZipArchiveMode.Create);
            foreach ((string name, byte[] content) in entries)
            {
                ZipArchiveEntry entry = archive.CreateEntry(name, CompressionLevel.Optimal);
                using Stream stream = entry.Open();
                stream.Write(content, 0, content.Length);
            }
        }

        private static Mod CloneMod(Mod source)
        {
            string[] tags = source.Tags ?? Array.Empty<string>();
            string[] conflicts = source.Conflicts ?? Array.Empty<string>();
            var dependencies = new Dictionary<string, string>();
            if (source.Dependencies is not null)
            {
                foreach (KeyValuePair<string, string> pair in source.Dependencies)
                    dependencies[pair.Key] = pair.Value;
            }
            return new Mod
            {
                Id = source.Id ?? "",
                Name = source.Name ?? "",
                Version = source.Version ?? "",
                Author = source.Author ?? "",
                Description = source.Description ?? "",
                Tags = (string[])tags.Clone(),
                Conflicts = (string[])conflicts.Clone(),
                Dependencies = dependencies,
                Sha256 = source.Sha256 ?? "",
                Enabled = source.Enabled
            };
        }

        private static Mod CommitMapped(Layout l, Preview preview, string id, string name, string version, Action<Mod>? configure = null)
        {
            Mod mod = CloneMod(preview.Mod);
            mod.Id = id;
            mod.Name = name;
            mod.Version = version;
            mod.Enabled = true;
            configure?.Invoke(mod);
            Mod committed = Packages.Commit(l, preview with { Mod = mod });
            if (committed is null)
                throw new TestFailure("Packages.Commit 返回空模组元数据");
            return committed;
        }

        private static bool SamePath(string left, string right)
        {
            string a = Path.TrimEndingDirectorySeparator(Path.GetFullPath(left));
            string b = Path.TrimEndingDirectorySeparator(Path.GetFullPath(right));
            return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsLowerHex64(string value)
        {
            if (value is null || value.Length != 64) return false;
            foreach (char c in value)
            {
                if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))) return false;
            }
            return true;
        }

        private static bool SetEquals(string[] actual, string[] expected)
        {
            var set = new HashSet<string>(actual, StringComparer.OrdinalIgnoreCase);
            if (set.Count != actual.Length || actual.Length != expected.Length) return false;
            foreach (string item in expected)
            {
                if (!set.Contains(item)) return false;
            }
            return true;
        }

        private static string PackageEntryNames(string packageDir)
        {
            Check(Directory.Exists(packageDir), "包目录不存在：" + packageDir);
            return string.Join(",", Directory.GetFileSystemEntries(packageDir)
                .Select(p => Path.GetFileName(p) ?? "")
                .OrderBy(n => n, StringComparer.Ordinal));
        }

        private static void AssertTempEmpty(Layout l, string label)
        {
            if (!Directory.Exists(l.Temp)) return;
            string[] entries = Directory.GetFileSystemEntries(l.Temp);
            Check(entries.Length == 0, label + "，但临时目录残留：" + string.Join("，", entries));
        }

        private static string DescribeFindings(IEnumerable<Finding>? findings)
        {
            if (findings is null) return "(null)";
            string[] items = findings
                .Where(f => f is not null)
                .Select(f => (f.Level ?? "") + ":" + (f.Code ?? "") + ":" + (f.Message ?? ""))
                .ToArray();
            return items.Length == 0 ? "(none)" : string.Join(" | ", items);
        }

        private static bool HasFinding(IEnumerable<Finding>? findings, string code, string? level)
        {
            if (findings is null) return false;
            foreach (Finding item in findings)
            {
                if (item is null) continue;
                if (!string.Equals(item.Code ?? "", code, StringComparison.Ordinal)) continue;
                if (level is not null && !string.Equals(item.Level ?? "", level, StringComparison.OrdinalIgnoreCase)) continue;
                return true;
            }
            return false;
        }

        private static void Check(bool condition, string message)
        {
            if (!condition) throw new TestFailure(message);
        }

        private static void Equal(string expected, string actual, string label)
        {
            if (!string.Equals(expected, actual, StringComparison.Ordinal))
                throw new TestFailure(label + "：期望“" + expected + "”，实际“" + actual + "”");
        }

        private static T Throws<T>(Action action, string label, string? messagePart = null) where T : Exception
        {
            try
            {
                action();
            }
            catch (T ex)
            {
                if (!string.IsNullOrEmpty(messagePart) && !ex.Message.Contains(messagePart!, StringComparison.Ordinal))
                    throw new TestFailure(label + "：异常消息应包含“" + messagePart + "”，实际为“" + ex.Message + "”");
                return ex;
            }
            catch (Exception ex)
            {
                throw new TestFailure(label + "：期望抛出 " + typeof(T).Name + "，实际抛出 " + ex.GetType().Name + "：" + ex.Message);
            }
            throw new TestFailure(label + "：期望抛出 " + typeof(T).Name + "，但未抛出异常");
        }

        // -----------------------------------------------------------------
        // 覆盖项
        // -----------------------------------------------------------------

        private static void TestFsName()
        {
            Equal("Mod_1.2.3", Fs.Name("Mod_1.2.3"), "合法名称应原样返回");
            Equal("中文 名称", Fs.Name("中文 名称"), "合法 Unicode 名称应原样返回");

            string? nullValue = null;
            Throws<InvalidOperationException>(() => Fs.Name(nullValue!), "Fs.Name(null) 应拒绝", "不能为空");

            string[] bad =
            {
                "", ".", "..", "a/b", "a\\b", "bad<name", "bad:name", "bad|name",
                "bad*name", "bad?name", "bad\"name", "trail.", "trail ", "CON",
                "nul.txt", "COM1", new string('a', 256)
            };
            foreach (string value in bad)
                Throws<InvalidOperationException>(() => Fs.Name(value), "非法名称应拒绝：" + value, "名称");
        }

        private static void TestFsBasics(string root)
        {
            string caseDir = NewCase(root, "fs");
            string dir = Path.Combine(caseDir, "tree");
            Directory.CreateDirectory(Path.Combine(dir, "sub"));
            Directory.CreateDirectory(Path.Combine(dir, "empty"));
            File.WriteAllText(Path.Combine(dir, "a.txt"), "alpha", Utf8NoBom);
            File.WriteAllText(Path.Combine(dir, "sub", "b.bin"), "beta", Utf8NoBom);

            string tree1 = Fs.Tree(dir);
            string tree2 = Fs.Tree(dir);
            Check(IsLowerHex64(tree1), "Fs.Tree 应返回 64 位小写十六进制摘要：" + tree1);
            Equal(tree1, tree2, "Fs.Tree 应对同一目录保持确定性");

            string[] files = Fs.Files(dir);
            Check(files.Length == 2, "Fs.Files 应递归返回 2 个文件，实际 " + files.Length);
            Check(files.All(Path.IsPathFullyQualified), "Fs.Files 应返回完整绝对路径");
            Check(files.Any(f => f.EndsWith("a.txt", StringComparison.OrdinalIgnoreCase)), "Fs.Files 缺少 a.txt");
            Check(files.Any(f => f.EndsWith("b.bin", StringComparison.OrdinalIgnoreCase)), "Fs.Files 缺少 sub/b.bin");

            string copy = Path.Combine(caseDir, "copy");
            Fs.Copy(dir, copy);
            Equal(tree1, Fs.Tree(copy), "Fs.Copy 复制后树摘要应与源一致");
            Check(Directory.Exists(Path.Combine(copy, "empty")), "Fs.Copy 应保留空目录");
            Throws<InvalidOperationException>(() => Fs.Copy(dir, copy), "复制到非空目标应拒绝", "必须不存在或为空");

            string jsonPath = Path.Combine(caseDir, "data", "settings.json");
            string fixtureGame = Path.Combine(root, "fs-game");
            string fixtureSaves = Path.Combine(root, "fs-saves");
            var settings = new Settings { Game = fixtureGame, Saves = fixtureSaves, ForceCopy = true };
            Fs.Write(jsonPath, settings);
            string raw = File.ReadAllText(jsonPath);
            Check(raw.Contains("\"game\"", StringComparison.Ordinal), "Fs.Write 应使用 camelCase 字段 game：" + raw);
            Check(raw.Contains("\"forceCopy\"", StringComparison.Ordinal), "Fs.Write 应使用 camelCase 字段 forceCopy：" + raw);
            Settings back = Fs.Read<Settings>(jsonPath);
            Equal(fixtureGame, back.Game, "Fs.Read 回读 Game 不符");
            Equal(fixtureSaves, back.Saves, "Fs.Read 回读 Saves 不符");
            Check(back.ForceCopy, "Fs.Read 回读 ForceCopy 不符");

            string hash = Fs.Hash(Path.Combine(dir, "a.txt"));
            string expectedHash = Convert.ToHexString(SHA256.HashData(Utf8NoBom.GetBytes("alpha"))).ToLowerInvariant();
            Equal(expectedHash, hash, "Fs.Hash 应为小写 SHA256");
            Check(Fs.Exists(jsonPath), "Fs.Exists 应对已存在文件返回 true");
            Check(!Fs.Exists(Path.Combine(caseDir, "missing.txt")), "Fs.Exists 应对不存在路径返回 false");
            Throws<InvalidOperationException>(() => Fs.Separate(dir, Path.Combine(dir, "sub")), "Fs.Separate 应拒绝嵌套路径", "不能相同或互相嵌套");
            Fs.Guard(dir);
            Fs.Guard(Path.Combine(caseDir, "not-created", "file.txt"));
        }

        private static void TestZipSlip(string root)
        {
            string caseDir = NewCase(root, "zipslip");
            Layout l = NewLayout(caseDir);

            string zip1 = Path.Combine(caseDir, "traversal.zip");
            CreateZip(zip1, ("../escape.dll", Utf8NoBom.GetBytes("evil")));
            Throws<InvalidOperationException>(() => Packages.Inspect(l, zip1), "ZipSlip ../ 条目应拒绝", "非法路径段");
            Check(!File.Exists(Path.Combine(caseDir, "escape.dll")), "ZipSlip 不应写出到案例目录");
            Check(!File.Exists(Path.Combine(l.Root, "escape.dll")), "ZipSlip 不应写出到布局根");
            Check(!File.Exists(Path.Combine(l.Temp, "escape.dll")), "ZipSlip 不应写出到临时目录");
            AssertTempEmpty(l, "ZipSlip 拒绝后应清理临时包目录");

            string zip2 = Path.Combine(caseDir, "backslash.zip");
            CreateZip(zip2, ("..\\escape2.dll", Utf8NoBom.GetBytes("evil2")));
            Throws<InvalidOperationException>(() => Packages.Inspect(l, zip2), "ZipSlip 反斜杠条目应拒绝", "非法路径段");
            Check(!File.Exists(Path.Combine(caseDir, "escape2.dll")), "反斜杠 ZipSlip 不应写出到案例目录");
            Check(!File.Exists(Path.Combine(l.Root, "escape2.dll")), "反斜杠 ZipSlip 不应写出到布局根");
            AssertTempEmpty(l, "反斜杠 ZipSlip 拒绝后应清理临时包目录");

            string zip3 = Path.Combine(caseDir, "absolute.zip");
            CreateZip(zip3, ("/abs.dll", Utf8NoBom.GetBytes("abs")));
            Throws<InvalidOperationException>(() => Packages.Inspect(l, zip3), "绝对路径条目应拒绝", "绝对路径");
            Check(!File.Exists(Path.Combine(l.Root, "abs.dll")), "绝对路径条目不应写出");
            Check(!File.Exists(Path.Combine(caseDir, "abs.dll")), "绝对路径条目不应写出到案例目录");
            AssertTempEmpty(l, "绝对路径拒绝后应清理临时包目录");
        }

        private static void TestSplitInstaller(string root)
        {
            var dir = NewCase(root, "split-installer");
            var layout = NewLayout(dir);
            var dll = File.ReadAllBytes(CopyDll(dir, "SamplePlugin.dll", core: false));
            Preview Preview(string key, string translation)
            {
                string zip = Path.Combine(dir, key + ".zip");
                CreateZip(zip, ("Wrapped/Release/Payload/Plugin/JP.dll", dll),
                    ("Wrapped/Release/Payload/Plugin/Fonts/main.ttf", new byte[] { 1 }),
                    ("Wrapped/Release/Payload/BepInEx/BepInEx/core/0Harmony.dll", dll),
                    ("Wrapped/Release/Payload/BepInEx/winhttp.dll", dll),
                    ("Wrapped/Release/Installer.exe", dll),
                    ("Wrapped/Release/Translation/main.tsv", Encoding.UTF8.GetBytes(translation)));
                return Packages.Inspect(layout, zip);
            }
            var first = Preview("first", "one");
            Check(first.Files.ToHashSet().SetEquals(new[] { "JP.dll", "Fonts/main.ttf", "Translation/main.tsv" }),
                "仅保留插件、字体和配套翻译");
            var a = Packages.Commit(layout, first);
            var second = Preview("second", "two");
            Check(second.Mod.Version.StartsWith(a.Version + "+dmm.", StringComparison.Ordinal), "同版本不同内容应分开存储");
            var b = Packages.Commit(layout, second);
            Check(a.Sha256 != b.Sha256 && Fs.Tree(Path.Combine(layout.Package(a), "payload")) == a.Sha256,
                "并存构建不得修改旧包");
            var repeat = Packages.Commit(layout, Preview("repeat", "two"));
            Check(repeat.Version == b.Version && Packages.List(layout).Count == 2, "重复导入不得制造额外版本");
            string nested = Path.Combine(dir, "nested.zip");
            CreateZip(nested, ("folder/Real.dll", dll), ("folder/BepInEx/core/Other.dll", dll),
                ("folder/BepInEx/patchers/Patch.dll", dll), ("folder/BepInEx/config/test.cfg", dll));
            Check(Packages.Inspect(layout, nested).Files.SequenceEqual(new[] { "folder/Real.dll" }),
                "深层运行库与加载器配置不得混入插件");
        }

        private static void TestArchiveAndFolderImport(string root)
        {
            string caseDir = NewCase(root, "import");
            Layout l = NewLayout(caseDir);
            string sampleDll = CopyDll(caseDir, "SamplePlugin.dll", core: false);

            string srcFolder = Path.Combine(caseDir, "sources", "folder-mod");
            string folderPlugins = Path.Combine(srcFolder, "BepInEx", "plugins");
            Directory.CreateDirectory(Path.Combine(folderPlugins, "sub"));
            File.Copy(sampleDll, Path.Combine(folderPlugins, "SamplePlugin.dll"), true);
            File.WriteAllText(Path.Combine(folderPlugins, "sub", "data.txt"), "payload-data", Utf8NoBom);

            Preview folderPreview = Packages.Inspect(l, srcFolder);
            Check(Directory.Exists(folderPreview.Folder), "Preview.Folder 应存在：" + folderPreview.Folder);
            Check(SamePath(Path.GetDirectoryName(folderPreview.Folder)!, l.Temp), "Preview.Folder 必须是 l.Temp 的直接子目录");
            string folderPayload = Path.Combine(folderPreview.Folder, "payload");
            Check(Directory.Exists(folderPayload), "Preview.Folder 内应有 payload 子目录");
            Check(!folderPreview.NeedsMapping, "带 BepInPlugin 元数据的无 manifest 包不应需要映射");
            Equal(SamplePluginInfo.Guid, folderPreview.Mod.Id, "文件夹导入 Id 应由元数据推断");
            Equal(SamplePluginInfo.Name, folderPreview.Mod.Name, "文件夹导入 Name 应由元数据推断");
            Equal(SamplePluginInfo.Version, folderPreview.Mod.Version, "文件夹导入 Version 应由元数据推断");
            Equal(Fs.Tree(folderPayload), folderPreview.Mod.Sha256, "Preview.Mod.Sha256 应等于 payload 树摘要");
            Check(SetEquals(folderPreview.Files, new[] { "SamplePlugin.dll", "sub/data.txt" }),
                "文件夹导入文件清单不符：" + string.Join(",", folderPreview.Files));
            Check(folderPreview.Hint.Contains("未找到 mod.json", StringComparison.Ordinal), "无 manifest 提示缺失：" + folderPreview.Hint);
            Check(folderPreview.Hint.Contains("唯一 GUID", StringComparison.Ordinal), "唯一 GUID 推断提示缺失：" + folderPreview.Hint);
            Check(folderPreview.Hint.Contains("插件来源：plugins。", StringComparison.Ordinal), "来源提示缺失：" + folderPreview.Hint);

            Mod committedFolder = Packages.Commit(l, folderPreview);
            Equal("mod.json,original,payload", PackageEntryNames(l.Package(committedFolder)), "文件夹包目录应仅含 mod.json + original + payload");
            Check(Directory.Exists(Path.Combine(l.Package(committedFolder), "original")), "文件夹包应保存 original 目录");
            Check(Directory.Exists(l.Payload(committedFolder)), "文件夹包 payload 目录缺失");
            Equal(committedFolder.Sha256, Fs.Tree(l.Payload(committedFolder)), "提交后 payload 树摘要应保持不变");
            Check(File.Exists(Path.Combine(l.Payload(committedFolder), "SamplePlugin.dll")), "payload 应包含 SamplePlugin.dll");
            Check(File.Exists(Path.Combine(l.Payload(committedFolder), "sub", "data.txt")), "payload 应保留子目录文件");

            string zipPath = Path.Combine(caseDir, "zip-mod.zip");
            byte[] dllBytes = File.ReadAllBytes(sampleDll);
            CreateZip(zipPath,
                ("PkgRoot/BepInEx/plugins/SamplePlugin.dll", dllBytes),
                ("PkgRoot/BepInEx/plugins/sub/data.txt", Utf8NoBom.GetBytes("payload-data")));
            Preview zipPreview = Packages.Inspect(l, zipPath);
            Check(SamePath(zipPreview.Source, zipPath), "Zip Preview.Source 应为压缩包完整路径");
            Check(SamePath(Path.GetDirectoryName(zipPreview.Folder)!, l.Temp), "Zip Preview.Folder 必须是 l.Temp 的直接子目录");
            Check(Directory.Exists(Path.Combine(zipPreview.Folder, "payload")), "Zip Preview 应含 payload 目录");
            Check(File.Exists(Path.Combine(zipPreview.Folder, "original.zip")), "Zip Preview 应含 original.zip");
            Check(!zipPreview.NeedsMapping, "Zip 无 manifest 但元数据完整时不应需要映射");
            Check(zipPreview.Hint.Contains("已剥离单根目录", StringComparison.Ordinal), "Zip 单根剥离提示缺失：" + zipPreview.Hint);
            Check(SetEquals(zipPreview.Files, new[] { "SamplePlugin.dll", "sub/data.txt" }),
                "Zip 文件清单不符：" + string.Join(",", zipPreview.Files));

            Mod zipMod = CloneMod(zipPreview.Mod);
            zipMod.Id = "zip.sample";
            zipMod.Name = "Zip Sample";
            zipMod.Version = "2.0.0";
            Mod committedZip = Packages.Commit(l, zipPreview with { Mod = zipMod });
            Equal("mod.json,original.zip,payload", PackageEntryNames(l.Package(committedZip)), "Zip 包目录应仅含 mod.json + original.zip + payload");
            Check(File.Exists(Path.Combine(l.Package(committedZip), "original.zip")), "Zip 包应保存 original.zip");
            Check(Directory.Exists(l.Payload(committedZip)), "Zip 包 payload 目录缺失");
            Check(!Directory.Exists(Path.Combine(l.Package(committedZip), "original")), "Zip 包不应同时出现 original 目录");

            List<Mod> listed = Packages.List(l);
            Check(listed.Count == 2, "Packages.List 应返回 2 个已提交包，实际 " + listed.Count);
            Check(listed.Any(m => m.Id == SamplePluginInfo.Guid && m.Version == SamplePluginInfo.Version), "Packages.List 缺少文件夹导入包");
            Check(listed.Any(m => m.Id == "zip.sample" && m.Version == "2.0.0"), "Packages.List 缺少 Zip 导入包");

            // 社区实包回归：压缩包只有单个插件文件夹（内含 DLL 与配套资源，并非 BepInEx/plugins 包装层）时，
            // 必须保留该文件夹名，不能剥平层级而破坏插件按 Paths.PluginPath/<文件夹名> 定位资源。
            string singleRootSrc = Path.Combine(caseDir, "sources", "single-root-plugin");
            string singleRootFolder = Path.Combine(singleRootSrc, "SingleRootPlugin");
            Directory.CreateDirectory(singleRootFolder);
            File.Copy(sampleDll, Path.Combine(singleRootFolder, "SamplePlugin.dll"), true);
            File.WriteAllText(Path.Combine(singleRootFolder, "data.txt"), "single-root-data", Utf8NoBom);
            Preview singleRootPreview = Packages.Inspect(l, singleRootSrc);
            Check(!singleRootPreview.Hint.Contains("已剥离单根目录", StringComparison.Ordinal),
                "单根插件文件夹不应被当作包装层剥离：" + singleRootPreview.Hint);
            Check(SetEquals(singleRootPreview.Files, new[] { "SingleRootPlugin/SamplePlugin.dll", "SingleRootPlugin/data.txt" }),
                "单根插件文件夹应保留目录名与相对路径，实际：" + string.Join(",", singleRootPreview.Files));
        }

        private static void TestMetadataScan(string root)
        {
            string caseDir = NewCase(root, "metadata");
            string sampleDll = CopyDll(caseDir, "SamplePlugin.dll", core: false);
            PluginInfo[] infos = Metadata.Scan(sampleDll);
            Check(infos.Length == 1, "测试程序集应扫描到 1 个 BepInPlugin 样本，实际 " + infos.Length);
            Equal(SamplePluginInfo.Guid, infos[0].Guid, "Metadata.Scan Guid 不符");
            Equal(SamplePluginInfo.Name, infos[0].Name, "Metadata.Scan Name 不符");
            Equal(SamplePluginInfo.Version, infos[0].Version, "Metadata.Scan Version 不符");

            string coreDll = CopyDll(caseDir, "Dmm.Core.dll", core: true);
            PluginInfo[] none = Metadata.Scan(coreDll);
            Check(none.Length == 0, "无 BepInPlugin 的测试 DLL 应返回空数组，实际 " + none.Length);
        }

        private static void TestNoManifestAdaptation(string root)
        {
            string caseDir = NewCase(root, "nomanifest");
            Layout l = NewLayout(caseDir);
            string sampleDll = CopyDll(caseDir, "SamplePlugin.dll", core: false);
            Preview samplePreview = InspectWithDll(l, caseDir, "meta-mod", sampleDll, "SamplePlugin.dll");
            Check(!samplePreview.NeedsMapping, "有 BepInPlugin 元数据时不需要手动映射");
            Equal(SamplePluginInfo.Guid, samplePreview.Mod.Id, "无 manifest 推断 Id 不符");
            Equal(SamplePluginInfo.Name, samplePreview.Mod.Name, "无 manifest 推断 Name 不符");
            Equal(SamplePluginInfo.Version, samplePreview.Mod.Version, "无 manifest 推断 Version 不符");
            Check(samplePreview.Hint.Contains("未找到 mod.json", StringComparison.Ordinal), "缺少无 manifest 提示：" + samplePreview.Hint);
            string samplePayload = Path.Combine(samplePreview.Folder, "payload");
            Check(Directory.Exists(samplePayload), "预览 payload 目录缺失");
            Equal(Fs.Tree(samplePayload), samplePreview.Mod.Sha256, "推断模组 Sha256 应等于 payload 树摘要");

            string coreDll = CopyDll(caseDir, "Dmm.Core.dll", core: true);
            Preview manualPreview = InspectWithDll(l, caseDir, "manual-mod", coreDll, "NoMeta.dll");
            Check(manualPreview.NeedsMapping, "无 GUID 的 DLL 包应要求手动映射");
            Equal("", manualPreview.Mod.Id, "无 GUID 时 Id 应为空");
            Equal("", manualPreview.Mod.Version, "无 GUID 时 Version 应为空");
            Check(manualPreview.Hint.Contains("未发现插件 GUID", StringComparison.Ordinal), "缺少无 GUID 提示：" + manualPreview.Hint);
            Check(SetEquals(manualPreview.Files, new[] { "NoMeta.dll" }), "无 manifest 文件清单不符");
            Throws<InvalidOperationException>(() => Packages.Commit(l, manualPreview), "缺少映射的预览不得提交", "缺少模组 ID");

            Mod manual = CommitMapped(l, manualPreview, "manual.mod", "Manual Mod", "1.0.0");
            Equal("manual.mod", manual.Id, "映射提交返回 Id 不符");
            Equal("Manual Mod", manual.Name, "映射提交返回 Name 不符");
            Equal("1.0.0", manual.Version, "映射提交返回 Version 不符");
            Mod stored = Fs.Read<Mod>(Path.Combine(l.Package(manual), "mod.json"));
            Equal("manual.mod", stored.Id, "store mod.json Id 不符");
            Equal("Manual Mod", stored.Name, "store mod.json Name 不符");
            Equal("1.0.0", stored.Version, "store mod.json Version 不符");
            Check(Packages.List(l).Any(m => m.Id == "manual.mod" && m.Version == "1.0.0"), "Packages.List 缺少映射提交的包");
        }

        private static void TestWrongHash(string root)
        {
            string caseDir = NewCase(root, "badhash");
            Layout l = NewLayout(caseDir);
            string sampleDll = CopyDll(caseDir, "SamplePlugin.dll", core: false);
            Preview preview = InspectWithDll(l, caseDir, "badhash-mod", sampleDll, "SamplePlugin.dll");
            string payloadDir = Path.Combine(preview.Folder, "payload");

            Mod wrong = CloneMod(preview.Mod);
            wrong.Sha256 = new string('0', 64);
            Throws<InvalidOperationException>(() => Packages.Commit(l, preview with { Mod = wrong }), "错误哈希提交应拒绝", "哈希");
            Check(!Directory.Exists(l.Package(wrong)), "错误哈希不应在 store 创建包目录");

            File.AppendAllText(Path.Combine(payloadDir, "SamplePlugin.dll"), "tampered");
            Throws<InvalidOperationException>(() => Packages.Commit(l, preview), "预览 payload 被改动后提交应拒绝", "哈希");
            Check(Packages.List(l).Count == 0, "错误哈希场景不应提交任何包");
        }

        private static void TestStoreTamperDetected(string root)
        {
            string caseDir = NewCase(root, "storetamper");
            Layout l = NewLayout(caseDir);
            string sampleDll = CopyDll(caseDir, "SamplePlugin.dll", core: false);
            Preview preview = InspectWithDll(l, caseDir, "tamper-mod", sampleDll, "SamplePlugin.dll");
            Mod mod = CommitMapped(l, preview, "tamper.mod", "Tamper Mod", "1.0.0");
            var profile = new Profile { Name = "tamper-profile", Mods = new List<Mod> { mod } };

            List<Finding> before = Checks.Validate(l, profile);
            Check(!before.Any(f => f.Level == "error"), "篡改前 Validate 不应有错误：" + DescribeFindings(before));

            File.AppendAllText(Path.Combine(l.Payload(mod), "SamplePlugin.dll"), "tamper");
            List<Finding> after = Checks.Validate(l, profile);
            Check(HasFinding(after, "sha-mismatch", "error"), "篡改 store 载荷后 Validate 应报告 sha-mismatch：" + DescribeFindings(after));
        }

        private static void TestSpecialPackages(string root)
        {
            string c = NewCase(root, "special");
            Layout l = NewLayout(c);
            void Reject(string path, string reason)
            {
                try { Packages.Inspect(l, path); }
                catch (InvalidOperationException ex) when (ex.Message.Contains(reason, StringComparison.Ordinal)) { return; }
                throw new Exception("Expected a package warning for " + reason);
            }
            var game = Directory.CreateDirectory(Path.Combine(c, "game-copy")).FullName;
            Check(GameOverhaul.Detect(game) == "unrecognized", "Missing files must not identify RN");
            var rootFiles = Directory.CreateDirectory(Path.Combine(c, "root-files")).FullName;
            File.WriteAllText(Path.Combine(rootFiles, "Assembly-CSharp.dll"), "test");
            File.WriteAllText(Path.Combine(rootFiles, "Resources.assets"), "test");
            Reject(rootFiles, "overhaul");
            var preloader = Path.Combine(c, "preloader");
            var dir = Directory.CreateDirectory(Path.Combine(preloader, "BepInEx", "patchers"));
            File.WriteAllText(Path.Combine(dir.FullName, "StartupProfiler.dll"), "test");
            Reject(preloader, "Preloader");
        }

        private static void TestConflicts(string root)
        {
            string caseDir = NewCase(root, "conflicts");
            Layout l = NewLayout(caseDir);
            string sampleDll = CopyDll(caseDir, "SamplePlugin.dll", core: false);
            string coreDll = CopyDll(caseDir, "Dmm.Core.dll", core: true);

            Preview previewA = InspectWithDll(l, caseDir, "conflict-a", sampleDll, "SamplePlugin.dll");
            Mod modA = CommitMapped(l, previewA, "conflict.a", "Conflict A", "1.0.0", m => m.Conflicts = new[] { "conflict.b" });
            Preview previewB = InspectWithDll(l, caseDir, "conflict-b", coreDll, "CoreLib.dll");
            Mod modB = CommitMapped(l, previewB, "conflict.b", "Conflict B", "1.0.0");

            var both = new Profile { Name = "conflict-profile", Mods = new List<Mod> { modA, modB } };
            List<Finding> findings = Checks.Validate(l, both);
            Check(HasFinding(findings, "conflict", "error"), "应检出冲突（conflict）：" + DescribeFindings(findings));
            Check(findings.Any(f => f.Code == "conflict"
                && f.Message.Contains("conflict.a", StringComparison.Ordinal)
                && f.Message.Contains("conflict.b", StringComparison.Ordinal)),
                "冲突消息应包含双方 ID：" + DescribeFindings(findings));

            Mod modBDisabled = CloneMod(modB);
            modBDisabled.Enabled = false;
            var onlyA = new Profile { Name = "conflict-profile", Mods = new List<Mod> { modA, modBDisabled } };
            List<Finding> clean = Checks.Validate(l, onlyA);
            Check(!clean.Any(f => f.Level == "error"), "禁用冲突方后不应有错误：" + DescribeFindings(clean));
        }

        private static void TestDependencies(string root)
        {
            string caseDir = NewCase(root, "dependencies");
            Layout l = NewLayout(caseDir);
            string sampleDll = CopyDll(caseDir, "SamplePlugin.dll", core: false);
            string coreDll = CopyDll(caseDir, "Dmm.Core.dll", core: true);

            Preview previewB090 = InspectWithDll(l, caseDir, "dep-b-090", coreDll, "DepLib.dll");
            Mod modB090 = CommitMapped(l, previewB090, "dep.b", "Dep B", "0.9.0");
            Preview previewA = InspectWithDll(l, caseDir, "dep-a", sampleDll, "SamplePlugin.dll");
            Mod modA = CommitMapped(l, previewA, "dep.a", "Dep A", "1.0.0",
                m => m.Dependencies = new Dictionary<string, string> { ["dep.b"] = ">=1.0.0" });

            var onlyA = new Profile { Name = "dep-profile", Mods = new List<Mod> { modA } };
            List<Finding> missing = Checks.Validate(l, onlyA);
            Check(HasFinding(missing, "missing-dependency", "error"), "应检出缺失依赖（missing-dependency）：" + DescribeFindings(missing));

            var oldB = new Profile { Name = "dep-profile", Mods = new List<Mod> { modA, modB090 } };
            List<Finding> version = Checks.Validate(l, oldB);
            Check(HasFinding(version, "dependency-version", "error"), "应检出版本不满足（dependency-version）：" + DescribeFindings(version));
            Check(!HasFinding(version, "missing-dependency", null), "依赖存在时不应报 missing-dependency：" + DescribeFindings(version));

            Preview previewB100 = InspectWithDll(l, caseDir, "dep-b-100", coreDll, "DepLib.dll");
            Mod modB100 = CommitMapped(l, previewB100, "dep.b", "Dep B", "1.0.0");
            var good = new Profile { Name = "dep-profile", Mods = new List<Mod> { modA, modB100 } };
            List<Finding> ok = Checks.Validate(l, good);
            Check(!ok.Any(f => f.Level == "error"), "依赖满足时不应有错误：" + DescribeFindings(ok));
        }

        private static void TestLockConsistency(string root)
        {
            string caseDir = NewCase(root, "lock");
            Layout l = NewLayout(caseDir);
            string sampleDll = CopyDll(caseDir, "SamplePlugin.dll", core: false);
            string coreDll = CopyDll(caseDir, "Dmm.Core.dll", core: true);

            Preview previewA = InspectWithDll(l, caseDir, "lock-a", sampleDll, "SamplePlugin.dll");
            Mod modA = CommitMapped(l, previewA, "lock.a", "Lock A", "1.0.0");
            Preview previewB = InspectWithDll(l, caseDir, "lock-b", coreDll, "CoreLib.dll");
            Mod modB = CommitMapped(l, previewB, "lock.b", "Lock B", "0.5.0");

            var profile = new Profile { Name = "lock-profile", Mods = new List<Mod> { modB, modA } };
            string lockJson = Checks.Lock(profile);
            Check(!string.IsNullOrWhiteSpace(lockJson), "Checks.Lock 不应返回空");
            Check(lockJson.Contains("\"mods\"", StringComparison.Ordinal), "lock JSON 应包含 mods：" + lockJson);
            Check(lockJson.Contains("lock.a", StringComparison.Ordinal) && lockJson.Contains("lock.b", StringComparison.Ordinal),
                "lock JSON 应包含所有已启用模组：" + lockJson);
            Check(lockJson.IndexOf("lock.a", StringComparison.Ordinal) < lockJson.IndexOf("lock.b", StringComparison.Ordinal),
                "lock JSON 应按 id 规范排序：" + lockJson);

            Profiles.Create(l, "lock-profile", null);
            string lockPath = Path.Combine(l.ProfileDir("lock-profile"), "lock.json");
            File.WriteAllText(lockPath, lockJson, Utf8NoBom);
            string diskLock = File.ReadAllText(lockPath);
            Check(Checks.SameLock(lockJson, diskLock), "直接写入 profile/lock.json 后 SameLock 应为 true");

            JsonNode? parsed = JsonNode.Parse(lockJson);
            if (parsed is null) throw new TestFailure("无法解析 Checks.Lock 输出");
            string pretty = parsed.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
            Check(Checks.SameLock(lockJson, pretty), "等价但空白不同的 lock JSON 应 SameLock=true");

            var tamperedVersion = JsonNode.Parse(lockJson)!.AsObject();
            tamperedVersion["mods"]!.AsArray()[0]!.AsObject()["version"] = "9.9.9";
            Check(!Checks.SameLock(lockJson, tamperedVersion.ToJsonString()), "版本被篡改时 SameLock 应为 false");

            var tamperedSha = JsonNode.Parse(lockJson)!.AsObject();
            tamperedSha["mods"]!.AsArray()[0]!.AsObject()["sha256"] = new string('0', 64);
            Check(!Checks.SameLock(lockJson, tamperedSha.ToJsonString()), "哈希被篡改时 SameLock 应为 false");

            var extraField = JsonNode.Parse(lockJson)!.AsObject();
            extraField["mods"]!.AsArray()[0]!.AsObject()["extra"] = "x";
            Check(!Checks.SameLock(lockJson, extraField.ToJsonString()), "出现额外字段时 SameLock 应为 false");

            Check(!Checks.SameLock(lockJson, "{bad-json"), "非法 JSON 时 SameLock 应为 false");
            Check(!Checks.SameLock(lockJson, "{\"mods\":[]}"), "模组列表不同时 SameLock 应为 false");

            Mod disabledB = CloneMod(modB);
            disabledB.Enabled = false;
            var profile2 = new Profile { Name = "lock-profile", Mods = new List<Mod> { modA, disabledB } };
            string lock2 = Checks.Lock(profile2);
            Check(!lock2.Contains("lock.b", StringComparison.Ordinal), "禁用的模组不应出现在 lock：" + lock2);
            Check(!Checks.SameLock(lockJson, lock2), "禁用模组后 SameLock 应为 false");
        }

        private static void TestAssembleAndDrift(string root)
        {
            string caseDir = NewCase(root, "assemble");
            Layout l = NewLayout(caseDir);
            string sampleDll = CopyDll(caseDir, "SamplePlugin.dll", core: false);
            Preview preview = InspectWithDll(l, caseDir, "assemble-mod", sampleDll, "SamplePlugin.dll");
            Mod mod = CommitMapped(l, preview, "drift.mod", "Drift Mod", "1.0.0");
            var profile = new Profile { Name = "drift-profile", Mods = new List<Mod> { mod } };
            Check(!Checks.Validate(l, profile).Any(f => f.Level == "error"), "准备数据 Validate 不应有错误");

            string target = Path.Combine(caseDir, "plugins");
            Checks.Assemble(l, profile, target);
            string assembled = Path.Combine(target, "SamplePlugin.dll");
            Check(File.Exists(assembled), "Checks.Assemble 应复制 SamplePlugin.dll");
            Equal(Fs.Hash(Path.Combine(l.Payload(mod), "SamplePlugin.dll")), Fs.Hash(assembled), "Assemble 复制内容哈希应一致");

            List<Finding> drift0 = Checks.Drift(l, profile, target);
            Check(drift0.Count == 0, "刚组装完成时 Drift 应为空：" + DescribeFindings(drift0));

            File.WriteAllText(Path.Combine(target, "notes.txt"), "unknown", Utf8NoBom);
            List<Finding> driftUnknown = Checks.Drift(l, profile, target);
            Check(HasFinding(driftUnknown, "unknown-file", "warning"), "未知文件应产生 warning unknown-file：" + DescribeFindings(driftUnknown));
            Check(!driftUnknown.Any(f => f.Level == "error"), "单个未知非 DLL 文件不应产生错误：" + DescribeFindings(driftUnknown));
            File.Delete(Path.Combine(target, "notes.txt"));

            File.WriteAllText(Path.Combine(target, "Evil.dll"), "not-a-real-dll", Utf8NoBom);
            List<Finding> driftExtraDll = Checks.Drift(l, profile, target);
            Check(HasFinding(driftExtraDll, "extra-dll", "error"), "额外 DLL 应报错 extra-dll：" + DescribeFindings(driftExtraDll));
            File.Delete(Path.Combine(target, "Evil.dll"));

            string target2 = Path.Combine(caseDir, "plugins2");
            Checks.Assemble(l, profile, target2);
            File.AppendAllText(Path.Combine(target2, "SamplePlugin.dll"), "x");
            List<Finding> driftTampered = Checks.Drift(l, profile, target2);
            Check(HasFinding(driftTampered, "tampered", "error"), "篡改插件文件应报错 tampered：" + DescribeFindings(driftTampered));
            File.Delete(Path.Combine(target2, "SamplePlugin.dll"));
            List<Finding> driftMissing = Checks.Drift(l, profile, target2);
            Check(HasFinding(driftMissing, "missing-file", "error"), "缺失插件文件应报错 missing-file：" + DescribeFindings(driftMissing));

            Throws<InvalidOperationException>(() => Checks.Assemble(l, profile, target), "组装目标非空时应拒绝", "必须为空");
        }

        private static void TestVaultSnapshotAndRestore(string root)
        {
            string caseDir = NewCase(root, "vault");
            Layout l = NewLayout(caseDir);
            string saves = Path.Combine(caseDir, "DarkwoodSaves");
            Directory.CreateDirectory(Path.Combine(saves, "sub"));
            File.WriteAllText(Path.Combine(saves, "a.sav"), "alpha", Utf8NoBom);
            File.WriteAllText(Path.Combine(saves, "sub", "b.sav"), "beta", Utf8NoBom);
            string originalTree = Fs.Tree(saves);

            Snapshot first = Vault.Take(l, saves, "初始快照");
            Equal("初始快照", first.Reason, "快照原因不符");
            Check(first.Count == 2, "快照文件数应为 2，实际 " + first.Count);
            Check(first.Bytes == 9, "快照字节数应为 9，实际 " + first.Bytes);
            string firstData = Path.Combine(l.SavesDir, first.Id, "data");
            Check(Directory.Exists(firstData), "快照应包含 data 目录");
            Equal(originalTree, Fs.Tree(firstData), "快照副本树应与源存档一致");
            Check(File.Exists(Path.Combine(l.SavesDir, first.Id, "snapshot.json")), "快照应包含 snapshot.json");

            List<Snapshot> list1 = Vault.List(l);
            Check(list1.Count == 1 && list1[0].Id == first.Id, "Vault.List 应返回初始快照");

            File.WriteAllText(Path.Combine(saves, "a.sav"), "modified-state", Utf8NoBom);
            File.WriteAllText(Path.Combine(saves, "new.sav"), "gamma", Utf8NoBom);
            File.Delete(Path.Combine(saves, "sub", "b.sav"));
            string modifiedTree = Fs.Tree(saves);
            long modifiedBytes = new FileInfo(Path.Combine(saves, "a.sav")).Length
                + new FileInfo(Path.Combine(saves, "new.sav")).Length;

            Vault.Restore(l, saves, first.Id);
            Equal(originalTree, Fs.Tree(saves), "恢复后存档树应与目标快照一致");
            Equal("alpha", File.ReadAllText(Path.Combine(saves, "a.sav")), "恢复后 a.sav 内容不符");
            Equal("beta", File.ReadAllText(Path.Combine(saves, "sub", "b.sav")), "恢复后 b.sav 内容不符");
            Check(!File.Exists(Path.Combine(saves, "new.sav")), "恢复后不应残留 new.sav");

            List<Snapshot> list2 = Vault.List(l);
            Check(list2.Count == 2, "恢复后应有两个快照（含恢复前备份），实际 " + list2.Count);
            Snapshot? backup = list2.FirstOrDefault(s => !string.Equals(s.Id, first.Id, StringComparison.Ordinal));
            if (backup is null) throw new TestFailure("恢复前未生成“恢复前备份”快照");
            Equal("恢复前备份", backup.Reason, "自动备份快照原因应为“恢复前备份”");
            string backupData = Path.Combine(l.SavesDir, backup.Id, "data");
            Check(Directory.Exists(backupData), "自动备份快照应包含 data 目录");
            Equal(modifiedTree, Fs.Tree(backupData), "恢复前备份快照应完整保存被覆盖状态");
            Check(backup.Count == 2, "恢复前备份文件数应为 2，实际 " + backup.Count);
            Check(backup.Bytes == modifiedBytes, "恢复前备份字节数不符：期望 " + modifiedBytes + "，实际 " + backup.Bytes);
        }

        private static void TestVaultTamperRejected(string root)
        {
            string caseDir = NewCase(root, "vaulttamper");
            Layout l = NewLayout(caseDir);
            string saves = Path.Combine(caseDir, "Saves");
            Directory.CreateDirectory(saves);
            File.WriteAllText(Path.Combine(saves, "one.sav"), "v1", Utf8NoBom);
            Snapshot good = Vault.Take(l, saves, "完整性");

            string dataFile = Path.Combine(l.SavesDir, good.Id, "data", "one.sav");
            File.WriteAllText(dataFile, "tampered", Utf8NoBom);
            int before = Vault.List(l).Count;
            Throws<InvalidOperationException>(() => Vault.Restore(l, saves, good.Id), "篡改快照数据后恢复应拒绝", "篡改");
            Equal("v1", File.ReadAllText(Path.Combine(saves, "one.sav")), "拒绝恢复后现有存档不应被改动");
            Check(Vault.List(l).Count == before, "拒绝恢复不应新增备份快照");

            Snapshot good2 = Vault.Take(l, saves, "元数据完整性");
            string metaPath = Path.Combine(l.SavesDir, good2.Id, "snapshot.json");
            JsonObject? meta = JsonNode.Parse(File.ReadAllText(metaPath)) as JsonObject;
            if (meta is null) throw new TestFailure("无法解析 snapshot.json");
            meta["id"] = "tampered-id";
            File.WriteAllText(metaPath, meta.ToJsonString(), Utf8NoBom);
            Throws<InvalidOperationException>(() => Vault.Restore(l, saves, good2.Id), "篡改快照元数据后恢复应拒绝", "篡改");
            Equal("v1", File.ReadAllText(Path.Combine(saves, "one.sav")), "元数据篡改拒绝后存档不应被改动");
        }

        private static void TestVaultZeroSnapshot(string root)
        {
            string caseDir = NewCase(root, "vaultzero");
            Layout l = NewLayout(caseDir);
            string saves = Path.Combine(caseDir, "SavesNotCreated");

            Snapshot zero = Vault.Take(l, saves, "首次零文件快照");
            Check(zero.Count == 0 && zero.Bytes == 0, "零文件快照应为 0 文件 0 字节");
            Check(!Directory.Exists(saves), "零文件快照不应创建源存档目录");
            Check(Directory.Exists(Path.Combine(l.SavesDir, zero.Id, "data")), "零文件快照应包含 data 目录");
            Check(Vault.List(l).Count == 1, "零文件快照应可被 Vault.List 列出");

            Throws<InvalidOperationException>(() => Vault.Take(l, saves, "第二次零文件快照"), "已有快照时不得再创建空快照", "已有快照");

            Directory.CreateDirectory(saves);
            File.WriteAllText(Path.Combine(saves, "keep.sav"), "keep-me", Utf8NoBom);
            Throws<InvalidOperationException>(() => Vault.Restore(l, saves, zero.Id), "空快照不得覆盖现有存档", "空快照");
            Equal("keep-me", File.ReadAllText(Path.Combine(saves, "keep.sav")), "拒绝覆盖后现有存档应保持原样");
        }

        private static void TestProfilesSoftDelete(string root)
        {
            string caseDir = NewCase(root, "softdelete");
            Layout l = NewLayout(caseDir);
            var settings = new Settings { Active = "keep" };
            Profiles.Create(l, "keep", null);
            Profiles.Create(l, "gone", null);
            string goneDir = l.ProfileDir("gone");
            string goneConfig = Path.Combine(goneDir, "config");
            Directory.CreateDirectory(goneConfig);
            File.WriteAllText(Path.Combine(goneConfig, "game.cfg"), "cfg-value", Utf8NoBom);
            string nested = Path.Combine(goneDir, "plugins", "nested");
            Directory.CreateDirectory(nested);
            File.WriteAllText(Path.Combine(nested, "data.bin"), "nested-data", Utf8NoBom);
            string goneTree = Fs.Tree(goneDir);

            Throws<InvalidOperationException>(() => Profiles.Delete(l, settings, "keep"), "不能软删当前活动配置", "当前配置或上一配置");
            Check(Directory.Exists(l.ProfileDir("keep")), "受保护的当前配置不应被移动");

            Profiles.Delete(l, settings, "gone");
            Check(!Directory.Exists(goneDir) && !Fs.Exists(goneDir), "软删后原配置目录应从 profiles 移走");
            List<Profile> afterDelete = Profiles.List(l);
            Check(afterDelete.Count == 1 && afterDelete[0].Name == "keep", "软删后 Profiles.List 应只剩 keep");

            List<ProfileBackup> history = Profiles.History(l);
            Check(history.Count == 1, "软删应生成 1 条备份历史，实际 " + history.Count);
            ProfileBackup entry = history[0];
            Equal("gone", entry.Name, "备份元数据名称应为 gone");
            string backupDir = Profiles.BackupPath(l, entry.Id);
            Check(Directory.Exists(backupDir), "BackupPath 应返回存在的备份目录");
            Check(File.Exists(Path.Combine(backupDir, "profile.json")), "备份目录缺少 profile.json");
            Check(Directory.Exists(Path.Combine(backupDir, "config")), "备份目录缺少 config");
            Check(Directory.Exists(Path.Combine(backupDir, "plugins")), "备份目录缺少 plugins");
            Check(File.Exists(Path.Combine(backupDir, "lock.json")), "备份目录缺少 lock.json");
            Equal(goneTree, Fs.Tree(backupDir), "备份目录应与原配置完整一致（软删保全）");
            Equal("cfg-value", File.ReadAllText(Path.Combine(backupDir, "config", "game.cfg")), "备份应保留 config 文件内容");

            Profile restored = Profiles.FromBackup(l, entry.Id);
            Equal("gone", restored.Name, "FromBackup 恢复名称不符");
            Check(Directory.Exists(goneDir), "FromBackup 应恢复配置目录");
            Equal(goneTree, Fs.Tree(goneDir), "FromBackup 恢复的树应与备份一致");
            Equal("cfg-value", File.ReadAllText(Path.Combine(goneDir, "config", "game.cfg")), "恢复后 config 内容不符");
            Throws<InvalidOperationException>(() => Profiles.FromBackup(l, entry.Id), "目标已存在时 FromBackup 应拒绝覆盖", "已存在");

            ProfileBackup keepBackup = Profiles.Backup(l, "keep");
            Equal("keep", keepBackup.Name, "Profiles.Backup 返回名称应为 keep");
            string keepBackupDir = Profiles.BackupPath(l, keepBackup.Id);
            Check(Directory.Exists(keepBackupDir), "BackupPath 应返回存在的 keep 备份目录");
            Equal(Fs.Tree(l.ProfileDir("keep")), Fs.Tree(keepBackupDir), "Backup 副本树应与 keep 配置一致");
            Check(Profiles.History(l).Count == 2, "History 应包含 2 条备份");
        }

        private static void TestLogAppend(string root)
        {
            string caseDir = NewCase(root, "log");
            Layout l = NewLayout(caseDir);
            string logPath = Path.Combine(l.Logs, "dmm.log");
            Check(!File.Exists(logPath), "初始不应存在 dmm.log");

            Fs.Log(l, "first-line");
            Fs.Log(l, "second-line");
            Check(File.Exists(logPath), "Fs.Log 应创建 logs/dmm.log");
            string text = File.ReadAllText(logPath);
            Check(text.Contains("first-line", StringComparison.Ordinal) && text.Contains("second-line", StringComparison.Ordinal),
                "日志应包含两条内容：" + text);
            string[] lines = text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
            Check(lines.Length == 2 && lines[0].TrimEnd('\r') == "first-line" && lines[1].TrimEnd('\r') == "second-line",
                "日志应按追加顺序逐行记录：" + text);
            Check(text.EndsWith("\n", StringComparison.Ordinal), "日志每条应以换行结尾");

            Fs.Log(l, "third-line");
            string text2 = File.ReadAllText(logPath);
            Check(text2.StartsWith(text, StringComparison.Ordinal), "Fs.Log 应追加而不是覆盖");
            Check(text2.Contains("third-line", StringComparison.Ordinal), "追加日志内容缺失");
        }

        private static void TestJunction(string root)
        {
            string caseDir = NewCase(root, "junction");
            string target = Path.Combine(caseDir, "target");
            Directory.CreateDirectory(Path.Combine(target, "nested"));
            File.WriteAllText(Path.Combine(target, "keep.txt"), "target-data", Utf8NoBom);
            File.WriteAllText(Path.Combine(target, "nested", "inside.txt"), "inside", Utf8NoBom);
            string targetTree = Fs.Tree(target);
            string link = Path.Combine(caseDir, "link");

            Check(Links.Target(target) is null, "普通目录 Target 应为 null");
            Check(!Links.Matches(target, target), "普通目录 Matches 应为 false");
            Check(Links.Target(Path.Combine(caseDir, "missing")) is null, "不存在路径 Target 应为 null");

            Links.Create(link, target);
            string? actualTarget = Links.Target(link);
            Check(actualTarget != null && SamePath(actualTarget, target),
                "junction 创建后 Target 应指向目标，实际：" + (actualTarget ?? "(null)"));
            Check(Links.Matches(link, target), "junction 的 Matches 应为 true");
            Check(Directory.Exists(link), "junction 路径应可访问");
            Equal("target-data", File.ReadAllText(Path.Combine(link, "keep.txt")), "通过 junction 读取目标文件内容不符");
            Check(Fs.Exists(link), "Fs.Exists 应报告 junction 存在");
            Throws<InvalidOperationException>(() => Fs.Guard(link), "Fs.Guard 应拒绝 junction", "重解析点");
            Throws<InvalidOperationException>(() => Links.Create(link, target), "已存在路径不得覆盖创建 junction", "已存在");

            Links.Remove(link);
            Check(!Directory.Exists(link) && !Fs.Exists(link), "Remove 后 junction 路径应消失");
            Check(Links.Target(link) is null, "Remove 后 Target 应为 null");
            Check(Directory.Exists(target), "Remove junction 不得删除目标目录");
            Equal(targetTree, Fs.Tree(target), "Remove junction 后目标目录内容应完整保留");
            Equal("target-data", File.ReadAllText(Path.Combine(target, "keep.txt")), "目标文件内容应保留");
            Check(Links.Target(target) is null, "目标目录不应变成 junction");

            string plain = Path.Combine(caseDir, "plain");
            Directory.CreateDirectory(plain);
            File.WriteAllText(Path.Combine(plain, "data.txt"), "plain-data", Utf8NoBom);
            Throws<InvalidOperationException>(() => Links.Remove(plain), "移除普通目录应拒绝", "不是 junction");
            Check(File.Exists(Path.Combine(plain, "data.txt")), "拒绝移除后普通目录文件应保留");
            Throws<InvalidOperationException>(() => Links.Remove(Path.Combine(caseDir, "missing")), "移除不存在路径应拒绝", "不存在");
        }
    }
}
