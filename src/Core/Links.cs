using System.ComponentModel;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Dmm;

public static class Links
{
    private const uint GENERIC_READ = 0x80000000;
    private const uint GENERIC_WRITE = 0x40000000;
    private const uint FILE_SHARE_READ = 0x00000001;
    private const uint FILE_SHARE_WRITE = 0x00000002;
    private const uint FILE_SHARE_DELETE = 0x00000004;
    private const uint OPEN_EXISTING = 3;
    private const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;
    private const uint FILE_FLAG_OPEN_REPARSE_POINT = 0x00200000;
    private const uint FILE_ATTRIBUTE_DIRECTORY = 0x00000010;
    private const uint FILE_ATTRIBUTE_REPARSE_POINT = 0x00000400;
    private const uint INVALID_FILE_ATTRIBUTES = 0xFFFFFFFF;
    private const uint FSCTL_GET_REPARSE_POINT = 0x000900A8;
    private const uint FSCTL_SET_REPARSE_POINT = 0x000900A4;
    private const uint IO_REPARSE_TAG_MOUNT_POINT = 0xA0000003;
    private const uint IO_REPARSE_TAG_SYMLINK = 0xA000000C;
    private const int ERROR_FILE_NOT_FOUND = 2;
    private const int ERROR_PATH_NOT_FOUND = 3;
    private const int ERROR_NOT_A_REPARSE_POINT = 4390;
    private const int REPARSE_BUFFER_SIZE = 16 * 1024;
    private const uint DRIVE_NO_ROOT_DIR = 1;
    private const uint DRIVE_REMOVABLE = 2;
    private const uint DRIVE_FIXED = 3;
    private const uint FILE_SUPPORTS_REPARSE_POINTS = 0x00000080;
    private const uint FILE_READ_ONLY_VOLUME = 0x00080000;

    private static readonly IntPtr InvalidHandleValue = new IntPtr(-1);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern uint GetFileAttributesW(string lpFileName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern uint GetDriveTypeW(string lpRootPathName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern bool GetVolumeInformationW(
        string lpRootPathName,
        StringBuilder? lpVolumeNameBuffer,
        uint nVolumeNameSize,
        out uint lpVolumeSerialNumber,
        out uint lpMaximumComponentLength,
        out uint lpFileSystemFlags,
        StringBuilder? lpFileSystemNameBuffer,
        uint nFileSystemNameSize);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern IntPtr CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    private static extern bool DeviceIoControl(
        IntPtr hDevice,
        uint dwIoControlCode,
        byte[]? lpInBuffer,
        int nInBufferSize,
        byte[]? lpOutBuffer,
        int nOutBufferSize,
        out int lpBytesReturned,
        IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern bool CreateDirectoryW(string lpPathName, IntPtr lpSecurityAttributes);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern bool RemoveDirectoryW(string lpPathName);

    public static bool Supports(string game)
    {
        string? full = NormalizeForSupports(game);
        if (full == null) return false;
        if (!IsNtfsLocalVolume(full)) return false;

        string root = Path.GetPathRoot(full)!;
        uint rootAttrs = GetAttributes(root, out _);
        if (rootAttrs == INVALID_FILE_ATTRIBUTES
            || (rootAttrs & FILE_ATTRIBUTE_REPARSE_POINT) != 0
            || (rootAttrs & FILE_ATTRIBUTE_DIRECTORY) == 0)
            return false;

        string[] parts = full.Substring(root.Length)
            .Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        string current = root;
        foreach (string part in parts)
        {
            current = Path.Combine(current, part);
            uint attrs = GetAttributes(current, out int error);
            if (attrs == INVALID_FILE_ATTRIBUTES)
            {
                if (error == ERROR_FILE_NOT_FOUND || error == ERROR_PATH_NOT_FOUND) return true;
                return false;
            }
            if ((attrs & FILE_ATTRIBUTE_REPARSE_POINT) != 0) return false;
            if ((attrs & FILE_ATTRIBUTE_DIRECTORY) == 0) return false;
        }
        return true;
    }

    public static string? Target(string path)
    {
        string full = NormalizeLocalPath(path, "路径");
        EnsureAncestorsNoReparse(full);

        uint attrs = GetAttributes(full, out int attrError);
        if (attrs == INVALID_FILE_ATTRIBUTES)
        {
            if (attrError == ERROR_FILE_NOT_FOUND || attrError == ERROR_PATH_NOT_FOUND) return null;
            throw Fail("检查路径属性失败", attrError);
        }
        if ((attrs & FILE_ATTRIBUTE_REPARSE_POINT) == 0) return null;

        string? target = ReadMountPointTarget(full);
        if (target == null) return null;
        if ((attrs & FILE_ATTRIBUTE_DIRECTORY) == 0)
            throw new InvalidOperationException("拒绝：该重解析点不是目录 junction。");

        ValidateTargetOnDisk(target);
        return target;
    }

    public static void Create(string path, string target)
    {
        string fullPath = NormalizeLocalPath(path, "junction 路径");
        if (IsDriveRoot(fullPath))
            throw new InvalidOperationException("不能在卷根创建 junction。");
        string fullTarget = NormalizeLocalPath(target, "目标路径");

        EnsureAncestorsNoReparse(fullTarget);
        uint targetAttrs = GetAttributes(fullTarget, out int targetError);
        if (targetAttrs == INVALID_FILE_ATTRIBUTES)
        {
            if (targetError == ERROR_FILE_NOT_FOUND || targetError == ERROR_PATH_NOT_FOUND)
                throw new InvalidOperationException($"创建 junction 的目标目录不存在：{fullTarget}");
            throw Fail("检查目标目录失败", targetError);
        }
        if ((targetAttrs & FILE_ATTRIBUTE_DIRECTORY) == 0)
            throw new InvalidOperationException($"创建 junction 的目标不是目录：{fullTarget}");
        if ((targetAttrs & FILE_ATTRIBUTE_REPARSE_POINT) != 0)
            throw new InvalidOperationException($"创建 junction 的目标是重解析点（符号链接或挂载点），拒绝：{fullTarget}");
        if (!IsNtfsLocalVolume(fullTarget))
            throw new InvalidOperationException($"创建 junction 的目标不在本地 NTFS 卷上：{fullTarget}");

        EnsureAncestorsNoReparse(fullPath);
        uint existingAttrs = GetAttributes(fullPath, out int pathError);
        if (existingAttrs != INVALID_FILE_ATTRIBUTES)
            throw new InvalidOperationException($"路径已存在，拒绝覆盖：{fullPath}");
        if (pathError != ERROR_FILE_NOT_FOUND && pathError != ERROR_PATH_NOT_FOUND)
            throw Fail("检查 junction 路径失败", pathError);

        string? parent = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrEmpty(parent))
            throw new InvalidOperationException($"无法确定 junction 的父目录：{fullPath}");
        uint parentAttrs = GetAttributes(parent, out int parentError);
        if (parentAttrs == INVALID_FILE_ATTRIBUTES)
        {
            if (parentError == ERROR_FILE_NOT_FOUND || parentError == ERROR_PATH_NOT_FOUND)
                throw new InvalidOperationException($"junction 的父目录不存在：{parent}");
            throw Fail("检查 junction 父目录失败", parentError);
        }
        if ((parentAttrs & FILE_ATTRIBUTE_DIRECTORY) == 0)
            throw new InvalidOperationException($"junction 的父路径不是目录：{parent}");
        if ((parentAttrs & FILE_ATTRIBUTE_REPARSE_POINT) != 0)
            throw new InvalidOperationException($"junction 的父目录是重解析点，拒绝跟随：{parent}");
        if (!IsNtfsLocalVolume(parent))
            throw new InvalidOperationException($"junction 路径所在卷不是本地 NTFS 卷：{parent}");

        byte[] reparseData = BuildMountPointReparseData(fullTarget);

        if (!CreateDirectoryW(fullPath, IntPtr.Zero))
            throw Fail("创建 junction 目录失败", Marshal.GetLastWin32Error());

        try
        {
            IntPtr handle = CreateFileW(
                fullPath,
                GENERIC_WRITE,
                FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                IntPtr.Zero,
                OPEN_EXISTING,
                FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT,
                IntPtr.Zero);
            if (handle == InvalidHandleValue)
                throw Fail("打开新建 junction 目录失败", Marshal.GetLastWin32Error());

            bool ioOk = false;
            int ioError = 0;
            try
            {
                ioOk = DeviceIoControl(
                    handle,
                    FSCTL_SET_REPARSE_POINT,
                    reparseData,
                    reparseData.Length,
                    null,
                    0,
                    out _,
                    IntPtr.Zero);
                if (!ioOk) ioError = Marshal.GetLastWin32Error();
            }
            finally
            {
                if (!CloseHandle(handle) && ioOk)
                    throw Fail("关闭 junction 句柄失败", Marshal.GetLastWin32Error());
            }

            if (!ioOk) throw Fail("设置 junction 重解析点失败", ioError);
        }
        catch (Exception ex)
        {
            if (!TryRemoveCreatedPath(fullPath, out int cleanupError))
                throw new InvalidOperationException($"{ex.Message}；回滚删除新建目录失败（Win32 错误 {cleanupError}）。", ex);
            throw;
        }

        try
        {
            string? actual = Target(fullPath);
            if (actual == null || !string.Equals(actual, fullTarget, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"创建 junction 后回读校验失败：期望 {fullTarget}，实际 {actual ?? "null"}。");
        }
        catch (Exception ex)
        {
            if (!TryRemoveCreatedPath(fullPath, out int rollbackError))
                throw new InvalidOperationException($"{ex.Message}；回滚删除新建 junction 失败（Win32 错误 {rollbackError}）。", ex);
            throw;
        }
    }

    public static void Remove(string path)
    {
        string full = NormalizeLocalPath(path, "路径");
        if (IsDriveRoot(full))
            throw new InvalidOperationException("不能删除卷根。");

        EnsureAncestorsNoReparse(full);
        uint attrs = GetAttributes(full, out int attrError);
        if (attrs == INVALID_FILE_ATTRIBUTES)
        {
            if (attrError == ERROR_FILE_NOT_FOUND || attrError == ERROR_PATH_NOT_FOUND)
                throw new InvalidOperationException($"路径不存在，无法删除 junction：{full}");
            throw Fail("检查路径属性失败", attrError);
        }
        if ((attrs & FILE_ATTRIBUTE_DIRECTORY) == 0)
            throw new InvalidOperationException($"拒绝：目标不是目录，不能作为目录 junction 删除：{full}");
        if ((attrs & FILE_ATTRIBUTE_REPARSE_POINT) == 0)
            throw new InvalidOperationException($"拒绝：目标不是 junction，禁止删除：{full}");

        string? target = ReadMountPointTarget(full);
        if (target == null)
            throw new InvalidOperationException($"拒绝：目标不是 junction，禁止删除：{full}");

        if (!RemoveDirectoryW(full))
            throw Fail("删除 junction 失败", Marshal.GetLastWin32Error());
    }

    public static bool Matches(string path, string target)
    {
        string expected = NormalizeLocalPath(target, "目标路径");
        string? actual = Target(path);
        return actual != null && string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase);
    }

    private static string? ReadMountPointTarget(string fullPath)
    {
        IntPtr handle = CreateFileW(
            fullPath,
            GENERIC_READ,
            FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
            IntPtr.Zero,
            OPEN_EXISTING,
            FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT,
            IntPtr.Zero);
        if (handle == InvalidHandleValue)
            throw Fail("打开重解析点失败", Marshal.GetLastWin32Error());

        Exception? failure = null;
        string? result = null;
        try
        {
            byte[] buffer = new byte[REPARSE_BUFFER_SIZE];
            if (DeviceIoControl(
                    handle,
                    FSCTL_GET_REPARSE_POINT,
                    null,
                    0,
                    buffer,
                    buffer.Length,
                    out int returned,
                    IntPtr.Zero))
            {
                result = ParseReparseBuffer(buffer, returned);
            }
            else
            {
                int error = Marshal.GetLastWin32Error();
                if (error == ERROR_NOT_A_REPARSE_POINT) result = null;
                else throw Fail("读取重解析点失败", error);
            }
        }
        catch (Exception ex)
        {
            failure = ex;
        }

        int closeError = CloseHandle(handle) ? 0 : Marshal.GetLastWin32Error();
        if (failure != null) ExceptionDispatchInfo.Capture(failure).Throw();
        if (closeError != 0) throw Fail("关闭重解析点句柄失败", closeError);
        return result;
    }

    private static string? ParseReparseBuffer(byte[] buffer, int returned)
    {
        if (returned < 8)
            throw new InvalidOperationException("重解析点数据长度不足，拒绝。");

        uint tag = BitConverter.ToUInt32(buffer, 0);
        if (tag == IO_REPARSE_TAG_SYMLINK)
            throw new InvalidOperationException("拒绝：该重解析点是符号链接（IO_REPARSE_TAG_SYMLINK），不是目录 junction。");
        if (tag != IO_REPARSE_TAG_MOUNT_POINT)
            throw new InvalidOperationException($"拒绝：未知重解析点类型 0x{tag:X8}。");

        int dataLength = BitConverter.ToUInt16(buffer, 4);
        if (dataLength < 8 || 8 + dataLength > returned || 8 + dataLength > buffer.Length)
            throw new InvalidOperationException("重解析点数据不完整，拒绝。");

        int pathBufferLength = dataLength - 8;
        int substituteOffset = BitConverter.ToUInt16(buffer, 8);
        int substituteLength = BitConverter.ToUInt16(buffer, 10);
        int printOffset = BitConverter.ToUInt16(buffer, 12);
        int printLength = BitConverter.ToUInt16(buffer, 14);
        if ((substituteOffset & 1) != 0 || (substituteLength & 1) != 0
            || (printOffset & 1) != 0 || (printLength & 1) != 0)
            throw new InvalidOperationException("重解析点路径偏移无效，拒绝。");
        if (substituteLength <= 0
            || substituteOffset + substituteLength > pathBufferLength
            || printOffset + printLength > pathBufferLength
            || 16 + substituteOffset + substituteLength > buffer.Length)
            throw new InvalidOperationException("重解析点路径范围无效，拒绝。");

        string substitute = Encoding.Unicode
            .GetString(buffer, 16 + substituteOffset, substituteLength)
            .TrimEnd('\0');
        if (substitute.Length == 0)
            throw new InvalidOperationException("重解析点目标为空，拒绝。");
        return ParseLocalJunctionSubstitute(substitute);
    }

    private static string ParseLocalJunctionSubstitute(string substitute)
    {
        const string prefix = @"\??\";
        if (!substitute.StartsWith(prefix, StringComparison.Ordinal))
            throw new InvalidOperationException("拒绝：挂载点重解析数据缺少 \\??\\ 前缀。");

        string raw = substitute.Substring(prefix.Length);
        if (raw.Length == 0)
            throw new InvalidOperationException("拒绝：junction 目标为空。");
        if (raw.StartsWith("Volume{", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("拒绝：该重解析点是卷挂载点（挂载卷），不是目录 junction。");
        if (raw.StartsWith("UNC\\", StringComparison.OrdinalIgnoreCase)
            || raw.StartsWith(@"\\", StringComparison.Ordinal))
            throw new InvalidOperationException("拒绝：junction 目标不能是网络路径。");
        if (!IsDriveAbsolute(raw))
            throw new InvalidOperationException("拒绝：junction 目标不是本地盘符绝对目录路径。");
        if (HasIllegalNameChars(raw))
            throw new InvalidOperationException("拒绝：junction 目标包含非法字符。");

        string full;
        try
        {
            full = Path.GetFullPath(raw);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new InvalidOperationException("拒绝：junction 目标路径无效。", ex);
        }
        full = Path.TrimEndingDirectorySeparator(full);
        if (!IsDriveAbsolute(full) || HasIllegalNameChars(full))
            throw new InvalidOperationException("拒绝：junction 目标路径不是规范的本地盘符路径。");
        return full;
    }

    private static void ValidateTargetOnDisk(string target)
    {
        string root = Path.GetPathRoot(target)!;
        if (!IsDriveAbsolute(root))
            throw new InvalidOperationException("拒绝：junction 目标不是本地盘符路径。");

        uint driveType = GetDriveTypeW(root);
        if (driveType == DRIVE_NO_ROOT_DIR) return;
        if (!IsNtfsLocalVolume(target))
            throw new InvalidOperationException("拒绝：junction 目标不在本地 NTFS 卷上。");

        EnsureAncestorsNoReparse(target);
        uint attrs = GetAttributes(target, out int error);
        if (attrs == INVALID_FILE_ATTRIBUTES)
        {
            if (error == ERROR_FILE_NOT_FOUND || error == ERROR_PATH_NOT_FOUND) return;
            throw Fail("检查 junction 目标失败", error);
        }
        if ((attrs & FILE_ATTRIBUTE_DIRECTORY) == 0)
            throw new InvalidOperationException("拒绝：junction 目标不是目录。");
        if ((attrs & FILE_ATTRIBUTE_REPARSE_POINT) != 0)
            throw new InvalidOperationException("拒绝：junction 目标本身是重解析点（符号链接或挂载点）。");
    }

    private static byte[] BuildMountPointReparseData(string target)
    {
        string substitute = @"\??\" + target;
        int substituteBytes = Encoding.Unicode.GetByteCount(substitute);
        int printBytes = Encoding.Unicode.GetByteCount(target);
        int pathBufferBytes = substituteBytes + 2 + printBytes + 2;
        int reparseDataLength = 8 + pathBufferBytes;
        int total = 8 + reparseDataLength;
        if (substituteBytes > ushort.MaxValue
            || printBytes > ushort.MaxValue
            || substituteBytes + 2 > ushort.MaxValue
            || reparseDataLength > ushort.MaxValue
            || total > REPARSE_BUFFER_SIZE)
            throw new InvalidOperationException("junction 目标路径过长，重解析数据超出限制。");

        byte[] buffer = new byte[total];
        BitConverter.TryWriteBytes(buffer.AsSpan(0, 4), IO_REPARSE_TAG_MOUNT_POINT);
        BitConverter.TryWriteBytes(buffer.AsSpan(4, 2), (ushort)reparseDataLength);
        BitConverter.TryWriteBytes(buffer.AsSpan(6, 2), (ushort)0);
        BitConverter.TryWriteBytes(buffer.AsSpan(8, 2), (ushort)0);
        BitConverter.TryWriteBytes(buffer.AsSpan(10, 2), (ushort)substituteBytes);
        BitConverter.TryWriteBytes(buffer.AsSpan(12, 2), (ushort)(substituteBytes + 2));
        BitConverter.TryWriteBytes(buffer.AsSpan(14, 2), (ushort)printBytes);
        Encoding.Unicode.GetBytes(substitute, 0, substitute.Length, buffer, 16);
        Encoding.Unicode.GetBytes(target, 0, target.Length, buffer, 16 + substituteBytes + 2);
        return buffer;
    }

    private static void EnsureAncestorsNoReparse(string fullPath)
    {
        string? parent = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrEmpty(parent)) return;

        string root = Path.GetPathRoot(parent)!;
        uint rootAttrs = GetAttributes(root, out int rootError);
        if (rootAttrs == INVALID_FILE_ATTRIBUTES)
        {
            if (rootError == ERROR_FILE_NOT_FOUND || rootError == ERROR_PATH_NOT_FOUND) return;
            throw Fail($"无法访问卷根：{root}", rootError);
        }
        if ((rootAttrs & FILE_ATTRIBUTE_REPARSE_POINT) != 0)
            throw new InvalidOperationException($"拒绝跟随重解析点（符号链接或挂载点）：{root}");
        if ((rootAttrs & FILE_ATTRIBUTE_DIRECTORY) == 0)
            throw new InvalidOperationException($"卷根不是目录：{root}");

        string[] parts = parent.Substring(root.Length)
            .Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        string current = root;
        foreach (string part in parts)
        {
            current = Path.Combine(current, part);
            uint attrs = GetAttributes(current, out int error);
            if (attrs == INVALID_FILE_ATTRIBUTES)
            {
                if (error == ERROR_FILE_NOT_FOUND || error == ERROR_PATH_NOT_FOUND) return;
                throw Fail($"无法检查路径组件：{current}", error);
            }
            if ((attrs & FILE_ATTRIBUTE_REPARSE_POINT) != 0)
                throw new InvalidOperationException($"拒绝跟随重解析点（符号链接或挂载点）：{current}");
            if ((attrs & FILE_ATTRIBUTE_DIRECTORY) == 0)
                throw new InvalidOperationException($"路径组件不是目录：{current}");
        }
    }

    private static bool IsNtfsLocalVolume(string path)
    {
        string? root = Path.GetPathRoot(path);
        if (string.IsNullOrEmpty(root) || !IsDriveAbsolute(root) || root.Length != 3) return false;

        uint driveType = GetDriveTypeW(root);
        if (driveType != DRIVE_FIXED && driveType != DRIVE_REMOVABLE) return false;

        StringBuilder fileSystemName = new StringBuilder(64);
        if (!GetVolumeInformationW(root, null, 0, out _, out _, out uint flags, fileSystemName, 64))
            return false;
        if (!string.Equals(fileSystemName.ToString(), "NTFS", StringComparison.OrdinalIgnoreCase))
            return false;
        if ((flags & FILE_SUPPORTS_REPARSE_POINTS) == 0) return false;
        if ((flags & FILE_READ_ONLY_VOLUME) != 0) return false;
        return true;
    }

    private static string? NormalizeForSupports(string game)
    {
        if (string.IsNullOrWhiteSpace(game))
            throw new InvalidOperationException("游戏路径不能为空。");
        if (game.IndexOf('\0') >= 0)
            throw new InvalidOperationException("游戏路径包含空字符。");
        if (!Path.IsPathFullyQualified(game))
            throw new InvalidOperationException($"游戏路径必须是绝对路径：{game}");

        string full;
        try
        {
            full = Path.GetFullPath(game);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new InvalidOperationException($"游戏路径无效：{game}", ex);
        }

        full = ConvertExtendedDrivePath(full);
        if (!IsDriveAbsolute(full)) return null;
        if (HasIllegalNameChars(full))
            throw new InvalidOperationException($"游戏路径包含非法字符：{game}");
        return Path.TrimEndingDirectorySeparator(full);
    }

    private static string NormalizeLocalPath(string path, string label)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new InvalidOperationException($"{label}不能为空。");
        if (path.IndexOf('\0') >= 0)
            throw new InvalidOperationException($"{label}包含空字符。");
        if (!Path.IsPathFullyQualified(path))
            throw new InvalidOperationException($"{label}必须是绝对路径：{path}");

        string full;
        try
        {
            full = Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new InvalidOperationException($"{label}无效：{path}", ex);
        }

        full = ConvertExtendedDrivePath(full);
        if (!IsDriveAbsolute(full))
            throw new InvalidOperationException($"{label}必须是本地盘符绝对路径：{path}");
        if (HasIllegalNameChars(full))
            throw new InvalidOperationException($"{label}包含非法字符：{path}");
        return Path.TrimEndingDirectorySeparator(full);
    }

    private static string ConvertExtendedDrivePath(string full)
    {
        if (full.StartsWith(@"\\?\", StringComparison.Ordinal)
            && full.Length >= 7
            && IsAsciiLetter(full[4])
            && full[5] == ':'
            && full[6] == '\\')
            return full.Substring(4);
        return full;
    }

    private static bool IsDriveAbsolute(string path) =>
        path.Length >= 3
        && IsAsciiLetter(path[0])
        && path[1] == ':'
        && path[2] == '\\';

    private static bool IsDriveRoot(string fullPath) =>
        fullPath.Length == 3
        && IsAsciiLetter(fullPath[0])
        && fullPath[1] == ':'
        && fullPath[2] == '\\';

    private static bool IsAsciiLetter(char value) =>
        (value >= 'A' && value <= 'Z') || (value >= 'a' && value <= 'z');

    private static bool HasIllegalNameChars(string fullPath)
    {
        for (int i = 3; i < fullPath.Length; i++)
        {
            char c = fullPath[i];
            if (c < 32) return true;
            if (c == '<' || c == '>' || c == '"' || c == '|' || c == '?' || c == '*' || c == ':') return true;
        }
        return false;
    }

    private static uint GetAttributes(string path, out int error)
    {
        uint attrs = GetFileAttributesW(path);
        error = attrs == INVALID_FILE_ATTRIBUTES ? Marshal.GetLastWin32Error() : 0;
        return attrs;
    }

    private static bool TryRemoveCreatedPath(string path, out int error)
    {
        if (RemoveDirectoryW(path))
        {
            error = 0;
            return true;
        }
        error = Marshal.GetLastWin32Error();
        return error == ERROR_FILE_NOT_FOUND || error == ERROR_PATH_NOT_FOUND;
    }

    private static InvalidOperationException Fail(string message, int win32Error)
    {
        string detail = win32Error != 0
            ? $"（Win32 错误 {win32Error}：{new Win32Exception(win32Error).Message}）"
            : string.Empty;
        return new InvalidOperationException(message + detail);
    }
}
