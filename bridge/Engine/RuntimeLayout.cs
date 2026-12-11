using System.Text;
using System.Text.RegularExpressions;

namespace RoutingStudio;

internal static class RuntimeLayout
{
    private const int MaxNameSize = 80;

    internal static string Pointer(string application) => Path.Combine(application, ".runtime", "current-ui.txt");

    internal static string CurrentDirectory(string application)
    {
        application = UpdateFiles.RegularDirectory(application);
        string pointer = Pointer(application);
        string runtime = Path.GetDirectoryName(pointer)!;
        if (!RequireRegularPath(runtime, directory: true, allowMissing: true) ||
            !RequireRegularPath(pointer, directory: false, allowMissing: true))
            return null;

        // 按原始字节校验，与启动器一样拒绝 BOM 及非 ASCII 内容。
        using var input = new FileStream(pointer, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        Span<byte> bytes = stackalloc byte[MaxNameSize + 3];
        int size = input.ReadAtLeast(bytes, bytes.Length, false);
        string name = Encoding.Latin1.GetString(bytes[..size]).TrimEnd('\r', '\n');
        if (size == bytes.Length || name.Length > MaxNameSize ||
            !Regex.IsMatch(name, @"\A[0-9]+\.[0-9]+\.[0-9]+-[0-9A-F]{16}\z"))
            throw new InvalidDataException("当前运行版本记录无效，请保留更新事务供检查。");

        string versions = Path.Combine(runtime, "versions");
        string current = Path.Combine(versions, name);
        RequireRegularPath(versions, directory: true);
        RequireRegularPath(current, directory: true);
        return current;
    }

    internal static void VerifyCurrentDirectory(string application, string expected)
    {
        if (!string.Equals(CurrentDirectory(application), expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("磁盘上的版本指针与当前运行版本不一致。");
        if (expected != null) VerifyEntries(expected);
    }

    internal static string CoreAssembly(string application) => CurrentDirectory(application) is { } current
        ? VerifyEntries(current) : null;

    private static string VerifyEntries(string directory)
    {
        string bridge = Path.Combine(directory, "bridge");
        string core = Path.Combine(bridge, "RoutingBridge.dll");
        RequireRegularPath(Path.Combine(directory, "RoutingStudio.exe"), directory: false);
        RequireRegularPath(bridge, directory: true);
        RequireRegularPath(core, directory: false);
        return core;
    }

    private static bool RequireRegularPath(string path, bool directory, bool allowMissing = false)
    {
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (FileNotFoundException) when (allowMissing) { return false; }
        catch (FileNotFoundException error) { throw new InvalidDataException("更新路径不存在。", error); }
        if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 ||
            ((attributes & FileAttributes.Directory) != 0) != directory)
            throw new InvalidDataException("更新路径类型不符或经过重解析点。");
        return true;
    }
}
