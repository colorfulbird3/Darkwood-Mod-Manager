using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Dmm;

public static class Fs
{
    private const int MaxComponentLength = 255;
    private const int MaxPathLength = 32760;
    private const int MoveRetryTimeoutMs = 2000;
    private const int MoveRetryInitialDelayMs = 50;
    private const int MoveRetryMaxDelayMs = 250;

    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
        "CONIN$", "CONOUT$",
        "COM¹", "COM²", "COM³",
        "LPT¹", "LPT²", "LPT³"
    };

    private static readonly EnumerationOptions RawEnumeration = new()
    {
        RecurseSubdirectories = false,
        IgnoreInaccessible = false,
        AttributesToSkip = 0,
        ReturnSpecialDirectories = false,
        MatchType = MatchType.Simple
    };

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static readonly JsonSerializerOptions JsonWriteOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly JsonSerializerOptions JsonReadOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    public static string Name(string value)
    {
        if (value is null) throw new InvalidOperationException("名称不能为空。");
        ValidateSegment(value, "名称");
        return value;
    }

    public static void Guard(string path)
    {
        string full = NormalizePath(path);
        string root = full.Substring(0, 3);
        EntryInfo rootInfo = ProbeEntry(root);
        // 不存在可接受：卷根不可用时同样不存在可被跟随的重解析点。
        if (!rootInfo.Exists) return;
        if (rootInfo.IsReparsePoint)
            throw new InvalidOperationException("拒绝重解析点（符号链接或 junction）：" + root);
        if (!rootInfo.IsDirectory)
            throw new InvalidOperationException("卷根不是目录：" + root);
        if (full.Length == 3) return;

        string[] parts = full.Substring(3).Split(new[] { '\\' }, StringSplitOptions.None);
        string current = root;
        for (int i = 0; i < parts.Length; i++)
        {
            current = i == 0 ? root + parts[i] : current + "\\" + parts[i];
            EntryInfo info = ProbeEntry(current);
            if (!info.Exists) return;
            if (info.IsReparsePoint)
                throw new InvalidOperationException("拒绝重解析点（符号链接或 junction）：" + current);
            if (i < parts.Length - 1 && !info.IsDirectory)
                throw new InvalidOperationException("路径组件不是目录：" + current);
        }
    }

    public static void Separate(params string[] paths)
    {
        if (paths is null) throw new InvalidOperationException("路径集合不能为空引用。");
        var roots = new List<string>(paths.Length);
        foreach (string path in paths)
        {
            string full = NormalizePath(path);
            Guard(full);
            roots.Add(full);
        }

        for (int i = 0; i < roots.Count; i++)
        {
            for (int j = i + 1; j < roots.Count; j++)
            {
                if (IsSameOrUnder(roots[i], roots[j]) || IsSameOrUnder(roots[j], roots[i]))
                    throw new InvalidOperationException("各路径根不能相同或互相嵌套：" + roots[i] + " 与 " + roots[j]);
            }
        }
    }

    public static string[] Files(string dir)
    {
        string root = RequireDirectory(dir);
        List<TreeEntry> entries = CollectTree(root);
        var files = new List<string>();
        foreach (TreeEntry entry in entries)
        {
            if (!entry.IsDirectory) files.Add(entry.FullPath);
        }
        return files.ToArray();
    }

    public static void Copy(string from, string to)
    {
        string src = NormalizePath(from);
        string dst = NormalizePath(to);
        Guard(src);
        Guard(dst);

        EntryInfo source = ProbeEntry(src);
        if (!source.Exists) throw new InvalidOperationException("复制源不存在：" + src);
        if (source.IsReparsePoint) throw new InvalidOperationException("拒绝复制重解析点（符号链接或 junction）：" + src);

        EntryInfo dest = ProbeEntry(dst);
        if (dest.Exists && dest.IsReparsePoint)
            throw new InvalidOperationException("拒绝写入重解析点（符号链接或 junction）：" + dst);

        if (source.IsDirectory)
        {
            if (IsSameOrUnder(dst, src))
                throw new InvalidOperationException("目标目录不能与源目录相同或位于源目录内：" + dst);
            if (dest.Exists)
            {
                if (!dest.IsDirectory)
                    throw new InvalidOperationException("目标是已存在文件，不能覆盖：" + dst);
                EnsureDirectoryEmpty(dst);
            }

            List<TreeEntry> entries = CollectTree(src);
            var plan = new List<KeyValuePair<TreeEntry, string>>(entries.Count);
            foreach (TreeEntry entry in entries)
            {
                string relative = entry.RelativePath.Replace('/', '\\');
                string target = NormalizePath(Path.Combine(dst, relative));
                if (!IsStrictlyUnder(target, dst))
                    throw new InvalidOperationException("复制目标相对路径越界：" + entry.RelativePath);
                plan.Add(new KeyValuePair<TreeEntry, string>(entry, target));
            }

            if (!dest.Exists)
            {
                try
                {
                    Directory.CreateDirectory(dst);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
                {
                    throw new InvalidOperationException("创建目标目录失败：" + dst, ex);
                }
                Guard(dst);
                EntryInfo created = ProbeEntry(dst);
                if (!created.Exists || created.IsReparsePoint || !created.IsDirectory)
                    throw new InvalidOperationException("目标目录创建后校验失败：" + dst);
            }

            foreach (KeyValuePair<TreeEntry, string> item in plan)
            {
                TreeEntry entry = item.Key;
                string target = item.Value;
                Guard(target);
                EntryInfo targetInfo = ProbeEntry(target);
                if (targetInfo.Exists)
                    throw new InvalidOperationException("复制目标已存在，不覆盖：" + target);
                if (entry.IsDirectory)
                {
                    try
                    {
                        Directory.CreateDirectory(target);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
                    {
                        throw new InvalidOperationException("创建目标子目录失败：" + target, ex);
                    }
                    EntryInfo made = ProbeEntry(target);
                    if (!made.Exists || made.IsReparsePoint || !made.IsDirectory)
                        throw new InvalidOperationException("目标子目录创建后校验失败：" + target);
                }
                else
                {
                    CopyFileCore(entry.FullPath, target);
                }
            }
        }
        else
        {
            if (dest.Exists)
            {
                if (dest.IsDirectory)
                    throw new InvalidOperationException("目标是已存在目录，不能覆盖：" + dst);
                throw new InvalidOperationException("目标文件已存在，不覆盖：" + dst);
            }
            string? parent = Path.GetDirectoryName(dst);
            if (string.IsNullOrEmpty(parent))
                throw new InvalidOperationException("目标路径无效：" + dst);
            EnsureDirectoryPath(parent);
            Guard(dst);
            CopyFileCore(src, dst);
        }
    }

    // 同卷目录发布：只使用 Directory.Move，不复制、不覆盖；对 Windows 短暂占用
    // （HResult 5/32/33）在 2 秒内退避重试，每次重试前重新核验源与目标路径安全。
    public static void MoveDir(string from, string to)
    {
        string src = NormalizePath(from);
        string dst = NormalizePath(to);
        if (src.Length <= 3)
            throw new InvalidOperationException("不能移动卷根目录：" + src);
        if (IsSameOrUnder(dst, src))
            throw new InvalidOperationException("移动目标不能与源目录相同或位于源目录内：" + dst);

        string srcRoot = Path.GetPathRoot(src) ?? "";
        string dstRoot = Path.GetPathRoot(dst) ?? "";
        if (srcRoot.Length == 0 || !string.Equals(srcRoot, dstRoot, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("只支持同卷普通目录移动：" + src + " -> " + dst);

        ValidateMovePreconditions(src, dst);
        var watch = new System.Diagnostics.Stopwatch();
        watch.Start();
        int delayMs = MoveRetryInitialDelayMs;
        while (true)
        {
            try
            {
                Directory.Move(src, dst);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                int code = MoveErrorCode(ex);
                if (!IsTransientMoveError(code))
                    throw new InvalidOperationException(
                        "移动目录失败（永久错误 " + code + "）：" + src + " -> " + dst + "：" + ex.Message, ex);

                if (watch.ElapsedMilliseconds >= MoveRetryTimeoutMs)
                    throw new InvalidOperationException(
                        "移动目录失败（重试超时，错误 " + code + "）：" + src + " -> " + dst + "：" + ex.Message, ex);

                int remaining = MoveRetryTimeoutMs - (int)watch.ElapsedMilliseconds;
                int delay = Math.Min(delayMs, remaining);
                if (delay > 0) System.Threading.Thread.Sleep(delay);
                delayMs = Math.Min(delayMs * 2, MoveRetryMaxDelayMs);
                if (watch.ElapsedMilliseconds >= MoveRetryTimeoutMs)
                    throw new InvalidOperationException(
                        "移动目录失败（重试超时，错误 " + code + "）：" + src + " -> " + dst + "：" + ex.Message, ex);

                // 重试前必须重新确认：源仍是普通目录且无重解析点、目标仍不存在、父路径安全。
                ValidateMovePreconditions(src, dst);
                if (watch.ElapsedMilliseconds >= MoveRetryTimeoutMs)
                    throw new InvalidOperationException(
                        "移动目录失败（重试超时，错误 " + code + "）：" + src + " -> " + dst + "：" + ex.Message, ex);
            }
        }
    }

    public static void Write<T>(string path, T value)
    {
        string full = NormalizePath(path);
        RequireWritableJsonTarget(full);
        string? dir = Path.GetDirectoryName(full);
        if (string.IsNullOrEmpty(dir))
            throw new InvalidOperationException("目标路径无效：" + full);
        EnsureDirectoryPath(dir);
        Guard(full);

        byte[] payload;
        try
        {
            payload = JsonSerializer.SerializeToUtf8Bytes<T>(value, JsonWriteOptions);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or ArgumentException or InvalidOperationException)
        {
            throw new InvalidOperationException("序列化 JSON 失败：" + full, ex);
        }

        string temp = CreateTempFilePath(dir);
        bool tempCreated = false;
        bool replaced = false;
        try
        {
            Guard(temp);
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.SequentialScan))
            {
                tempCreated = true;
                stream.Write(payload, 0, payload.Length);
                stream.Flush(flushToDisk: true);
            }

            RequireWritableJsonTarget(full);
            File.Move(temp, full, overwrite: true);
            replaced = true;
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            throw new InvalidOperationException("原子写入 JSON 失败：" + full, ex);
        }
        finally
        {
            if (!replaced && tempCreated)
                TryDeleteTempFile(temp);
        }
    }

    public static T Read<T>(string path)
    {
        string full = NormalizePath(path);
        Guard(full);
        EntryInfo info = ProbeEntry(full);
        if (!info.Exists) throw new InvalidOperationException("JSON 文件不存在：" + full);
        if (info.IsReparsePoint) throw new InvalidOperationException("拒绝读取重解析点（符号链接或 junction）：" + full);
        if (info.IsDirectory) throw new InvalidOperationException("目标路径是目录，不能读取 JSON：" + full);

        byte[] bytes;
        try
        {
            using var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.SequentialScan);
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            bytes = buffer.ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            throw new InvalidOperationException("读取 JSON 失败：" + full, ex);
        }

        int offset = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
        ReadOnlySpan<byte> json = new ReadOnlySpan<byte>(bytes, offset, bytes.Length - offset);
        T result;
        try
        {
            result = JsonSerializer.Deserialize<T>(json, JsonReadOptions)!;
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException("解析 JSON 失败：" + full, ex);
        }
        catch (NotSupportedException ex)
        {
            throw new InvalidOperationException("解析 JSON 失败：" + full, ex);
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidOperationException("解析 JSON 失败：" + full, ex);
        }
        if (result is null) throw new InvalidOperationException("JSON 内容为空：" + full);
        return result;
    }

    public static string Hash(string file)
    {
        string full = NormalizePath(file);
        Guard(full);
        EntryInfo info = ProbeEntry(full);
        if (!info.Exists) throw new InvalidOperationException("文件不存在：" + full);
        if (info.IsReparsePoint) throw new InvalidOperationException("拒绝重解析点（符号链接或 junction）：" + full);
        if (info.IsDirectory) throw new InvalidOperationException("路径不是文件：" + full);
        return Convert.ToHexString(ComputeFileHash(full)).ToLowerInvariant();
    }

    // 树摘要格式：按相对路径 StringComparer.Ordinal 排序；每个条目由三个
    // “4 字节大端长度 + 数据”字段组成：[类型(1字节), UTF-8 相对路径, 内容摘要]。
    // 目录的摘要字段长度为 0，文件的摘要字段固定为 32 字节原始 SHA-256。
    public static string Tree(string dir)
    {
        string root = RequireDirectory(dir);
        List<TreeEntry> entries = CollectTree(root);
        byte[] dirKind = { 1 };
        byte[] fileKind = { 2 };
        byte[] empty = Array.Empty<byte>();

        using (IncrementalHash hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
        {
            foreach (TreeEntry entry in entries)
            {
                AppendFramedField(hasher, entry.IsDirectory ? dirKind : fileKind);
                AppendFramedField(hasher, Encoding.UTF8.GetBytes(entry.RelativePath));
                AppendFramedField(hasher, entry.IsDirectory ? empty : ComputeFileHash(entry.FullPath));
            }
            return Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
        }
    }

    // Same framing and ordering as Tree, using the already checked flat file list.
    internal static string FlatDigest(Dictionary<string,string> files)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var pair in files.OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            AppendFramedField(hash, new byte[] { 2 });
            AppendFramedField(hash, Encoding.UTF8.GetBytes(pair.Key));
            AppendFramedField(hash, Convert.FromHexString(pair.Value));
        }
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    public static void Log(Layout l, string text)
    {
        try
        {
            if (l is null) return;
            string logsDir = NormalizePath(l.Logs);
            Guard(logsDir);
            EntryInfo dirInfo = ProbeEntry(logsDir);
            if (!dirInfo.Exists)
            {
                Directory.CreateDirectory(logsDir);
                Guard(logsDir);
                dirInfo = ProbeEntry(logsDir);
            }
            if (!dirInfo.Exists || dirInfo.IsReparsePoint || !dirInfo.IsDirectory) return;

            string logFile = NormalizePath(Path.Combine(logsDir, "dmm.log"));
            Guard(logFile);
            EntryInfo fileInfo = ProbeEntry(logFile);
            if (fileInfo.Exists && (fileInfo.IsReparsePoint || fileInfo.IsDirectory)) return;

            string bodyText = text is null ? string.Empty : text;
            if (bodyText.Length == 0 || bodyText[bodyText.Length - 1] != '\n')
                bodyText += Environment.NewLine;
            byte[] bytes = Utf8NoBom.GetBytes(bodyText);
            using var stream = new FileStream(logFile, FileMode.Append, FileAccess.Write, FileShare.ReadWrite, 4096, FileOptions.None);
            stream.Write(bytes, 0, bytes.Length);
        }
        catch
        {
            // 日志只是旁路记录，任何故障都不得影响事务。
        }
    }

    public static bool Exists(string path)
    {
        string full = NormalizePath(path);
        return ProbeEntry(full).Exists;
    }

    private static string NormalizePath(string path)
    {
        if (string.IsNullOrEmpty(path)) throw new InvalidOperationException("路径不能为空。");
        if (path.Length > MaxPathLength) throw new InvalidOperationException("路径过长：" + path);
        for (int i = 0; i < path.Length; i++)
        {
            if (char.IsControl(path[i]))
                throw new InvalidOperationException("路径包含控制字符：" + path);
        }
        if (path.StartsWith("\\\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal))
            throw new InvalidOperationException("不支持 UNC、设备路径或扩展路径：" + path);
        if (path.Length < 3 || !IsAsciiLetter(path[0]) || path[1] != ':' || !IsSeparator(path[2]))
            throw new InvalidOperationException("路径必须是带盘符的本地绝对路径：" + path);

        char drive = path[0];
        var segments = new List<string>();
        int start = 3;
        for (int i = 3; i <= path.Length; i++)
        {
            if (i == path.Length || IsSeparator(path[i]))
            {
                if (i > start)
                {
                    string segment = path.Substring(start, i - start);
                    ValidateSegment(segment, "路径");
                    segments.Add(segment);
                }
                else if (i != path.Length)
                {
                    throw new InvalidOperationException("路径包含空段或重复分隔符：" + path);
                }
                start = i + 1;
            }
        }

        string result = drive + ":\\";
        for (int i = 0; i < segments.Count; i++)
        {
            if (i > 0) result += "\\";
            result += segments[i];
        }
        return result;
    }

    private static bool IsAsciiLetter(char c)
    {
        return (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z');
    }

    private static bool IsSeparator(char c)
    {
        return c == '\\' || c == '/';
    }

    private static void ValidateSegment(string segment, string context)
    {
        if (segment.Length == 0)
            throw new InvalidOperationException(context + "不能为空。");
        if (segment.Length > MaxComponentLength)
            throw new InvalidOperationException(context + "长度不能超过 255：" + segment);
        if (segment == "." || segment == "..")
            throw new InvalidOperationException(context + "不能包含相对路径段“.”或“..”：" + segment);
        char last = segment[segment.Length - 1];
        if (last == ' ' || last == '.')
            throw new InvalidOperationException(context + "不能以空格或点结尾：" + segment);
        foreach (char c in segment)
        {
            if (c < 32 || c == 127 || c == '<' || c == '>' || c == ':' || c == '"' || c == '|'
                || c == '?' || c == '*' || c == '/' || c == '\\' || char.IsControl(c))
            {
                throw new InvalidOperationException(context + "包含 Windows 非法字符：" + segment);
            }
        }
        if (IsReservedName(segment))
            throw new InvalidOperationException(context + "使用了 Windows 保留设备名：" + segment);
    }

    private static bool IsReservedName(string segment)
    {
        int dot = segment.IndexOf('.');
        string stem = dot >= 0 ? segment.Substring(0, dot) : segment;
        stem = stem.TrimEnd(' ', '.');
        return stem.Length > 0 && ReservedNames.Contains(stem);
    }

    private static string RequireDirectory(string dir)
    {
        string root = NormalizePath(dir);
        Guard(root);
        EntryInfo info = ProbeEntry(root);
        if (!info.Exists) throw new InvalidOperationException("目录不存在：" + root);
        if (info.IsReparsePoint) throw new InvalidOperationException("拒绝重解析点（符号链接或 junction）：" + root);
        if (!info.IsDirectory) throw new InvalidOperationException("路径不是目录：" + root);
        return root;
    }

    private static void RequireWritableJsonTarget(string full)
    {
        Guard(full);
        EntryInfo info = ProbeEntry(full);
        if (!info.Exists) return;
        if (info.IsReparsePoint) throw new InvalidOperationException("拒绝沿重解析点写入：" + full);
        if (info.IsDirectory) throw new InvalidOperationException("目标路径是目录，不能写入 JSON：" + full);
    }

    private static void EnsureDirectoryPath(string dir)
    {
        string full = NormalizePath(dir);
        Guard(full);
        EntryInfo info = ProbeEntry(full);
        if (info.Exists)
        {
            if (info.IsReparsePoint) throw new InvalidOperationException("拒绝重解析点（符号链接或 junction）：" + full);
            if (!info.IsDirectory) throw new InvalidOperationException("路径组件不是目录：" + full);
            return;
        }

        try
        {
            Directory.CreateDirectory(full);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            throw new InvalidOperationException("创建目录失败：" + full, ex);
        }
        Guard(full);
        info = ProbeEntry(full);
        if (!info.Exists || info.IsReparsePoint || !info.IsDirectory)
            throw new InvalidOperationException("目录创建后校验失败：" + full);
    }

    private static void EnsureDirectoryEmpty(string dir)
    {
        bool hasEntry;
        try
        {
            using var enumerator = Directory.EnumerateFileSystemEntries(dir, "*", RawEnumeration).GetEnumerator();
            hasEntry = enumerator.MoveNext();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            throw new InvalidOperationException("无法检查目标目录是否为空：" + dir, ex);
        }
        if (hasEntry) throw new InvalidOperationException("目标目录必须不存在或为空：" + dir);
    }

    private static List<TreeEntry> CollectTree(string root)
    {
        var entries = new List<TreeEntry>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        CollectDirectory(root, "", entries, visited);
        entries.Sort((a, b) => string.CompareOrdinal(a.RelativePath, b.RelativePath));
        return entries;
    }

    private static void CollectDirectory(string fullDir, string relPrefix, List<TreeEntry> entries, HashSet<string> visited)
    {
        if (!visited.Add(fullDir))
            throw new InvalidOperationException("检测到目录循环：" + fullDir);

        var children = new List<string>();
        try
        {
            foreach (string child in Directory.EnumerateFileSystemEntries(fullDir, "*", RawEnumeration))
                children.Add(child);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            throw new InvalidOperationException("无法枚举目录：" + fullDir, ex);
        }

        children.Sort((a, b) => string.CompareOrdinal(Path.GetFileName(a), Path.GetFileName(b)));
        foreach (string child in children)
        {
            EntryInfo info = ProbeEntry(child);
            if (!info.Exists)
                throw new InvalidOperationException("目录项在遍历期间不可读取：" + child);
            if (info.IsReparsePoint)
                throw new InvalidOperationException("拒绝跟随重解析点（符号链接或 junction）：" + child);

            string name = Path.GetFileName(child);
            string rel = relPrefix.Length == 0 ? name : relPrefix + "/" + name;
            if (info.IsDirectory)
            {
                entries.Add(new TreeEntry(rel, child, true));
                CollectDirectory(child, rel, entries, visited);
            }
            else
            {
                entries.Add(new TreeEntry(rel, child, false));
            }
        }
    }

    private static void CopyFileCore(string sourceFile, string destFile)
    {
        EntryInfo source = ProbeEntry(sourceFile);
        if (!source.Exists) throw new InvalidOperationException("复制源文件不存在：" + sourceFile);
        if (source.IsReparsePoint) throw new InvalidOperationException("拒绝复制重解析点（符号链接或 junction）：" + sourceFile);
        if (source.IsDirectory) throw new InvalidOperationException("复制源不是文件：" + sourceFile);

        EntryInfo dest = ProbeEntry(destFile);
        if (dest.Exists) throw new InvalidOperationException("复制目标已存在，不覆盖：" + destFile);
        Guard(destFile);

        bool created = false;
        try
        {
            using var input = new FileStream(sourceFile, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.SequentialScan);
            using (var output = new FileStream(destFile, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.SequentialScan))
            {
                created = true;
                input.CopyTo(output, 81920);
                output.Flush(flushToDisk: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            if (created)
            {
                try
                {
                    EntryInfo partial = ProbeEntry(destFile);
                    if (partial.Exists && !partial.IsReparsePoint && !partial.IsDirectory)
                        File.Delete(destFile);
                }
                catch
                {
                    // 清理失败不得覆盖原始复制失败。
                }
            }
            throw new InvalidOperationException("复制文件失败：" + sourceFile + " -> " + destFile, ex);
        }
    }

    private static string CreateTempFilePath(string dir)
    {
        for (int i = 0; i < 32; i++)
        {
            string name = ".dmm-" + Guid.NewGuid().ToString("N") + ".tmp";
            string candidate = NormalizePath(Path.Combine(dir, name));
            if (!ProbeEntry(candidate).Exists) return candidate;
        }
        throw new InvalidOperationException("无法生成唯一的临时文件：" + dir);
    }

    private static void TryDeleteTempFile(string temp)
    {
        try
        {
            EntryInfo info = ProbeEntry(temp);
            if (info.Exists && !info.IsReparsePoint && !info.IsDirectory)
                File.Delete(temp);
        }
        catch
        {
            // 清理失败不得覆盖原始异常。
        }
    }

    private static byte[] ComputeFileHash(string file)
    {
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.SequentialScan);
            using var sha = SHA256.Create();
            return sha.ComputeHash(stream);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            throw new InvalidOperationException("计算文件哈希失败：" + file, ex);
        }
    }

    private static void AppendFramedField(IncrementalHash hasher, byte[] data)
    {
        byte[] length = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(length, data.Length);
        hasher.AppendData(length);
        hasher.AppendData(data);
    }

    private static bool IsSameOrUnder(string candidate, string ancestor)
    {
        if (string.Equals(candidate, ancestor, StringComparison.OrdinalIgnoreCase)) return true;
        string prefix = ancestor[ancestor.Length - 1] == '\\' ? ancestor : ancestor + "\\";
        return candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsStrictlyUnder(string candidate, string root)
    {
        if (string.Equals(candidate, root, StringComparison.OrdinalIgnoreCase)) return false;
        return IsSameOrUnder(candidate, root);
    }

    private static void ValidateMovePreconditions(string src, string dst)
    {
        Guard(src);
        Guard(dst);

        EntryInfo source = ProbeEntry(src);
        if (!source.Exists)
            throw new InvalidOperationException("移动源目录不存在：" + src);
        if (source.IsReparsePoint)
            throw new InvalidOperationException("拒绝移动重解析点（符号链接或 junction）：" + src);
        if (!source.IsDirectory)
            throw new InvalidOperationException("移动源不是普通目录：" + src);

        EntryInfo target = ProbeEntry(dst);
        if (target.Exists)
            throw new InvalidOperationException("移动目标已存在，拒绝覆盖：" + dst);

        string? parent = Path.GetDirectoryName(dst);
        if (string.IsNullOrEmpty(parent))
            throw new InvalidOperationException("移动目标缺少父目录：" + dst);
        Guard(parent);
        EntryInfo parentInfo = ProbeEntry(parent);
        if (!parentInfo.Exists)
            throw new InvalidOperationException("移动目标父目录不存在：" + parent);
        if (parentInfo.IsReparsePoint)
            throw new InvalidOperationException("拒绝写入重解析点（符号链接或 junction）：" + parent);
        if (!parentInfo.IsDirectory)
            throw new InvalidOperationException("移动目标父路径不是目录：" + parent);
    }

    private static int MoveErrorCode(Exception ex)
    {
        int code = ex.HResult & 0xFFFF;
        if (code != 0) return code;
        for (Exception? inner = ex.InnerException; inner is not null; inner = inner.InnerException)
        {
            code = inner.HResult & 0xFFFF;
            if (code != 0) return code;
        }
        return 0;
    }

    private static bool IsTransientMoveError(int code)
    {
        return code == 5 || code == 32 || code == 33;
    }

    private static EntryInfo ProbeEntry(string fullPath)
    {
        try
        {
            return FromAttributes(File.GetAttributes(fullPath));
        }
        catch (PathTooLongException ex)
        {
            throw new InvalidOperationException("路径过长：" + fullPath, ex);
        }
        catch (FileNotFoundException)
        {
            return ProbeEntryByParent(fullPath);
        }
        catch (DirectoryNotFoundException)
        {
            return ProbeEntryByParent(fullPath);
        }
        catch (IOException)
        {
            return ProbeEntryByParent(fullPath);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new InvalidOperationException("无法访问路径：" + fullPath, ex);
        }
        catch (NotSupportedException ex)
        {
            throw new InvalidOperationException("路径格式无效：" + fullPath, ex);
        }
        catch (ArgumentException ex)
        {
            throw new InvalidOperationException("路径格式无效：" + fullPath, ex);
        }
    }

    // 不依赖 File.Exists/Directory.Exists：后两者会把坏链接报告为不存在。
    // 属性查询失败时回退为枚举父目录项；只要目录项存在，即便属性不可读也按
    // 重解析点（坏链接）处理，从而让 Guard 拒绝、Exists 返回 true。
    private static EntryInfo ProbeEntryByParent(string fullPath)
    {
        string? parent = Path.GetDirectoryName(fullPath);
        string name = Path.GetFileName(fullPath);
        if (string.IsNullOrEmpty(parent) || name.Length == 0) return default;

        try
        {
            foreach (string entry in Directory.EnumerateFileSystemEntries(parent, "*", RawEnumeration))
            {
                if (!string.Equals(Path.GetFileName(entry), name, StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    return FromAttributes(File.GetAttributes(entry));
                }
                catch (PathTooLongException ex)
                {
                    throw new InvalidOperationException("路径过长：" + fullPath, ex);
                }
                catch (UnauthorizedAccessException ex)
                {
                    throw new InvalidOperationException("无法访问路径：" + fullPath, ex);
                }
                catch (Exception ex) when (ex is IOException or NotSupportedException or ArgumentException)
                {
                    return new EntryInfo(true, false, true);
                }
            }
            return default;
        }
        catch (DirectoryNotFoundException)
        {
            return default;
        }
        catch (FileNotFoundException)
        {
            return default;
        }
        catch (PathTooLongException ex)
        {
            throw new InvalidOperationException("路径过长：" + fullPath, ex);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new InvalidOperationException("无法访问路径：" + fullPath, ex);
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or ArgumentException)
        {
            throw new InvalidOperationException("无法检查路径是否存在：" + fullPath, ex);
        }
    }

    private static EntryInfo FromAttributes(FileAttributes attributes)
    {
        return new EntryInfo(
            true,
            (attributes & FileAttributes.Directory) != 0,
            (attributes & FileAttributes.ReparsePoint) != 0);
    }

    private readonly struct EntryInfo
    {
        public EntryInfo(bool exists, bool isDirectory, bool isReparsePoint)
        {
            Exists = exists;
            IsDirectory = isDirectory;
            IsReparsePoint = isReparsePoint;
        }

        public bool Exists { get; }
        public bool IsDirectory { get; }
        public bool IsReparsePoint { get; }
    }

    private sealed class TreeEntry
    {
        public TreeEntry(string relativePath, string fullPath, bool isDirectory)
        {
            RelativePath = relativePath;
            FullPath = fullPath;
            IsDirectory = isDirectory;
        }

        public string RelativePath { get; }
        public string FullPath { get; }
        public bool IsDirectory { get; }
    }
}
