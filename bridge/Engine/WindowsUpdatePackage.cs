using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace RoutingStudio;

internal static class WindowsUpdatePackage
{
    private const string UpgradeCode = "{4D417A20-1621-4F11-B7D1-4C52660AB5C4}";
    private static readonly string[] Required =
    [
        "RoutingStudio.exe", "flutter_windows.dll", "file_selector_windows_plugin.dll",
        "data/app.so", "data/icudtl.dat", "data/flutter_assets/AssetManifest.bin",
        "data/flutter_assets/FontManifest.json", "data/flutter_assets/NativeAssetsManifest.json",
        "data/flutter_assets/NOTICES.Z", "data/flutter_assets/fonts/MaterialIcons-Regular.otf",
        "data/flutter_assets/shaders/ink_sparkle.frag", "data/flutter_assets/shaders/stretch_effect.frag",
        "bridge/RoutingBridge.exe", "bridge/RoutingBridge.dll", "bridge/RoutingBridge.deps.json",
        "bridge/RoutingBridge.runtimeconfig.json", "bridge/createdump.exe", "bridge/coreclr.dll",
        "bridge/hostfxr.dll", "bridge/hostpolicy.dll", "bridge/native/wintun.dll",
        "bridge/native/WinDivert.dll", "bridge/native/WinDivert64.sys", "LICENSE",
        "licenses/.NET-LICENSE.TXT", "licenses/.NET-THIRD-PARTY-NOTICES.TXT",
        "licenses/Wintun-Prebuilt-LICENSE.txt", "licenses/WinDivert-2.2.2-LICENSE.txt",
        "licenses/WinDivert-2.2.2-SOURCE.md"
    ];

    internal static bool IsRuntimePath(string path) =>
        Required.Contains(path, StringComparer.Ordinal) ||
        Regex.IsMatch(path, @"\Abridge/[A-Za-z0-9][A-Za-z0-9._-]*\.dll\z") &&
        !Regex.IsMatch(path, "mihomo|clash|univpn|wintun|windivert", RegexOptions.IgnoreCase);

    internal static void AssertLayout(string[] paths)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string path in paths)
        {
            UpdateFiles.Child(Path.GetTempPath(), path);
            if (!names.Add(path) || !IsRuntimePath(path))
                throw new InvalidDataException("更新包包含重复文件或运行范围之外的文件。");
        }
        if (Required.Any(path => !names.Contains(path)))
            throw new InvalidDataException("更新包缺少必要运行文件。");
    }

    internal static UpdatePayloadFile[] Extract(string package, string payload, Version version, CancellationToken cancellation)
    {
        UpdateFiles.RegularFile(package);
        UpdateFiles.RegularDirectory(payload);
        uint database = 0;
        string cabinet = Path.Combine(Directory.GetParent(payload)!.FullName, "payload.cab");
        try
        {
            Check(MsiOpenDatabase(package, IntPtr.Zero, out database));
            uint summary = 0;
            try
            {
                Check(MsiGetSummaryInformation(database, null, 0, out summary));
                var template = new StringBuilder(1024);
                uint length = (uint)template.Capacity;
                Check(MsiSummaryInfoGetProperty(summary, 7, out _, out _, out _, template, ref length));
                if (!template.ToString().StartsWith("x64;", StringComparison.Ordinal))
                    throw new InvalidDataException("更新包不是 Windows x64。");
            }
            finally { if (summary != 0) MsiCloseHandle(summary); }
            var properties = Rows(database, "SELECT \u0060Property\u0060, \u0060Value\u0060 FROM \u0060Property\u0060", 2)
                .ToDictionary(row => row[0], row => row[1], StringComparer.Ordinal);
            if (properties.GetValueOrDefault("ProductName") != "RoutingStudio" ||
                properties.GetValueOrDefault("ProductVersion") != version.ToString(3) ||
                !string.Equals(properties.GetValueOrDefault("UpgradeCode"), UpgradeCode, StringComparison.OrdinalIgnoreCase) ||
                properties.ContainsKey("ALLUSERS"))
                throw new InvalidDataException("更新安装包的产品、版本或安装范围不符。");
            var directories = Rows(database, "SELECT \u0060Directory\u0060, \u0060Directory_Parent\u0060, \u0060DefaultDir\u0060 FROM \u0060Directory\u0060", 3)
                .ToDictionary(row => row[0], row => (Parent: row[1], Name: row[2]), StringComparer.Ordinal);
            if (!directories.TryGetValue("INSTALLFOLDER", out var install) ||
                install.Parent != "LocalAppDataFolder" || TargetName(install.Name) != "RoutingStudio")
                throw new InvalidDataException("更新安装目录不符。");
            var components = Rows(database, "SELECT \u0060Component\u0060, \u0060Directory_\u0060 FROM \u0060Component\u0060", 2)
                .ToDictionary(row => row[0], row => row[1], StringComparer.Ordinal);
            var files = new Dictionary<string, (string Path, long Size)>(StringComparer.Ordinal);
            long total = 0;
            int maximumSequence = 0;
            foreach (var row in Rows(database,
                "SELECT \u0060File\u0060, \u0060Component_\u0060, \u0060FileName\u0060, \u0060FileSize\u0060, \u0060Sequence\u0060 FROM \u0060File\u0060", 5))
            {
                cancellation.ThrowIfCancellationRequested();
                if (!Regex.IsMatch(row[0], @"\A[A-Za-z_][A-Za-z0-9_.]{0,71}\z") ||
                    !long.TryParse(row[3], out long size) || size is <= 0 or > 1073741824 ||
                    !int.TryParse(row[4], out int sequence) || sequence <= 0)
                    throw new InvalidDataException("MSI 文件表无效。");
                string directory = components[row[1]];
                var parts = new List<string> { TargetName(row[2]) };
                var seen = new HashSet<string>(StringComparer.Ordinal);
                while (directory != "INSTALLFOLDER")
                {
                    if (!seen.Add(directory) || !directories.TryGetValue(directory, out var entry))
                        throw new InvalidDataException("MSI 文件不在应用目录内。");
                    string name = TargetName(entry.Name);
                    if (name != ".") parts.Insert(0, name);
                    directory = entry.Parent;
                }
                string relative = string.Join("/", parts);
                UpdateFiles.Child(payload, relative);
                files.Add(row[0], (relative, size));
                maximumSequence = Math.Max(maximumSequence, sequence);
                total = checked(total + size);
                if (total > 1024L * 1024 * 1024 || files.Count > 2000)
                    throw new InvalidDataException("展开后的更新包过大。");
            }
            AssertLayout(files.Values.Select(file => file.Path).ToArray());
            var media = Rows(database, "SELECT \u0060LastSequence\u0060, \u0060Cabinet\u0060 FROM \u0060Media\u0060", 2);
            if (media.Length != 1 || media[0][0] != maximumSequence.ToString(System.Globalization.CultureInfo.InvariantCulture) ||
                !Regex.IsMatch(media[0][1], @"\A#[A-Za-z_][A-Za-z0-9_.]{0,71}\z"))
                throw new InvalidDataException("仅接受单个内嵌 CAB 的官方更新包。");
            ExtractStream(database, media[0][1][1..], cabinet);
            ExtractCabinet(cabinet, payload, files, cancellation);
            var result = files.Values.Select(file =>
            {
                string path = UpdateFiles.RegularFile(UpdateFiles.Child(payload, file.Path));
                if (new FileInfo(path).Length != file.Size) throw new InvalidDataException("MSI 展开文件长度不符。");
                using var input = File.OpenRead(path);
                return new UpdatePayloadFile(file.Path, file.Size, Convert.ToHexString(SHA256.HashData(input)).ToLowerInvariant());
            }).ToArray();
            if (DesktopUpdate.ReadProductVersion(payload) != version)
                throw new InvalidDataException("MSI 内程序版本不符。");
            var bridge = FileVersionInfo.GetVersionInfo(Path.Combine(payload, "bridge", "RoutingBridge.exe"));
            if (DesktopUpdate.ParseVersion((bridge.ProductVersion ?? "").Split('+')[0]) != version)
                throw new InvalidDataException("更新桥接版本不符。");
            return result;
        }
        finally { if (database != 0) MsiCloseHandle(database); }
    }

    private static string TargetName(string value) => value.Split(':', 2)[0].Split('|')[^1];

    private static void ExtractStream(uint database, string name, string destination)
    {
        uint view = 0, record = 0;
        try
        {
            // name 仅来自已严格限制的 Cabinet 标识符。
            Check(MsiDatabaseOpenView(database, "SELECT \u0060Data\u0060 FROM \u0060_Streams\u0060 WHERE \u0060Name\u0060='" + name + "'", out view));
            Check(MsiViewExecute(view, 0));
            Check(MsiViewFetch(view, out record));
            using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            byte[] buffer = new byte[65536];
            long total = 0;
            while (true)
            {
                uint count = (uint)buffer.Length;
                Check(MsiRecordReadStream(record, 1, buffer, ref count));
                if (count == 0) break;
                total += count;
                if (total > 536870912) throw new InvalidDataException("内嵌 CAB 过大。");
                output.Write(buffer, 0, (int)count);
            }
            output.Flush(true);
        }
        finally
        {
            if (record != 0) MsiCloseHandle(record);
            if (view != 0) { MsiViewClose(view); MsiCloseHandle(view); }
        }
    }

    private static void ExtractCabinet(string cabinet, string payload,
        Dictionary<string, (string Path, long Size)> files, CancellationToken cancellation)
    {
        Exception failure = null;
        var extracted = new HashSet<string>(StringComparer.Ordinal);
        CabinetCallback callback = (_, notification, parameter, _) =>
        {
            try
            {
                cancellation.ThrowIfCancellationRequested();
                if (notification == 0x11)
                {
                    var entry = Marshal.PtrToStructure<FileInCabinet>(parameter);
                    if (!files.TryGetValue(entry.Name, out var expected) || entry.Size != expected.Size || !extracted.Add(entry.Name))
                        throw new InvalidDataException("CAB 包含未登记、重复或长度错误的文件。");
                    string destination = UpdateFiles.Child(payload, expected.Path);
                    if (destination.Length >= 260) throw new InvalidDataException("更新暂存路径过长。");
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    UpdateFiles.RegularDirectory(Path.GetDirectoryName(destination)!);
                    entry.Target = destination;
                    Marshal.StructureToPtr(entry, parameter, false);
                    return 1; // FILEOP_DOIT
                }
                if (notification == 0x12) throw new InvalidDataException("更新包不能引用外部 CAB。");
                if (notification == 0x13)
                {
                    var extractedFile = Marshal.PtrToStructure<FilePaths>(parameter);
                    if (extractedFile.Error != 0) throw new Win32Exception((int)extractedFile.Error);
                }
                return 0;
            }
            catch (Exception error)
            {
                // 原生回调边界不能传播托管异常；退出 SetupIterateCabinet 后按原异常失败。
                failure = error;
                return notification == 0x11 ? 0u : 13u;
            }
        };
        bool success = SetupIterateCabinet(cabinet, 0, callback, IntPtr.Zero);
        GC.KeepAlive(callback);
        if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        if (!success) throw new Win32Exception(Marshal.GetLastWin32Error());
        if (extracted.Count != files.Count) throw new InvalidDataException("CAB 未包含全部登记文件。");
    }

    internal static bool IsInstalled(string directory) => InstalledVersion(directory) != null;

    internal static string InstalledVersion(string directory)
    {
        string executable = Path.Combine(UpdateFiles.RegularDirectory(directory), "RoutingStudio.exe");
        var product = new StringBuilder(39);
        for (uint index = 0; ; index++)
        {
            uint result = MsiEnumRelatedProducts(UpgradeCode, 0, index, product);
            if (result == 259) return null;
            Check(result);
            string cached = ProductInfo(product.ToString(), "LocalPackage");
            uint database = 0;
            try
            {
                Check(MsiOpenDatabase(UpdateFiles.RegularFile(cached), IntPtr.Zero, out database));
                var rows = Rows(database,
                    "SELECT \u0060File\u0060.\u0060FileName\u0060, \u0060Component\u0060.\u0060ComponentId\u0060 FROM \u0060Component\u0060, \u0060File\u0060 " +
                    "WHERE \u0060File\u0060.\u0060Component_\u0060=\u0060Component\u0060.\u0060Component\u0060", 2);
                foreach (var row in rows)
                {
                    if (TargetName(row[0]) != "RoutingStudio.exe") continue;
                    var path = new StringBuilder(32768);
                    uint length = (uint)path.Capacity;
                    int state = MsiGetComponentPath(product.ToString(), row[1], path, ref length);
                    if (state == 3 && string.Equals(path.ToString(), executable, StringComparison.OrdinalIgnoreCase)) return ProductInfo(product.ToString(), "VersionString");
                }
            }
            finally { if (database != 0) MsiCloseHandle(database); }
        }
    }

    private static string ProductInfo(string product, string property)
    {
        var value = new StringBuilder(32768);
        uint length = (uint)value.Capacity;
        Check(MsiGetProductInfo(product, property, value, ref length));
        return value.ToString();
    }

    internal static uint BeginTransaction()
    {
        Check(MsiBeginTransaction("RoutingStudio update", 0, out uint transaction, out IntPtr ownerChanged));
        if (ownerChanged != IntPtr.Zero) CloseHandle(ownerChanged);
        return transaction;
    }

    internal static void Install(string package, string target)
    {
        target = UpdateFiles.RegularDirectory(target);
        if (target.Any(character => character is '"' or '\r' or '\n' or '\0'))
            throw new InvalidDataException("安装目录包含非法属性字符。");
        uint previous = MsiSetInternalUI(2, IntPtr.Zero);
        try { Check(MsiInstallProduct(package, "REBOOT=ReallySuppress INSTALLFOLDER=\"" + target + "\"")); }
        finally { MsiSetInternalUI(previous, IntPtr.Zero); }
    }

    internal static void EndTransaction(bool commit) => Check(MsiEndTransaction(commit ? 1u : 0u));
    internal static void Close(uint handle) => MsiCloseHandle(handle);

    private static string[][] Rows(uint database, string query, int columns)
    {
        uint view = 0;
        var rows = new List<string[]>();
        try
        {
            Check(MsiDatabaseOpenView(database, query, out view));
            Check(MsiViewExecute(view, 0));
            while (true)
            {
                uint result = MsiViewFetch(view, out uint record);
                if (result == 259) break;
                Check(result);
                try
                {
                    var row = new string[columns];
                    for (uint column = 1; column <= columns; column++)
                    {
                        var value = new StringBuilder(32768);
                        uint length = (uint)value.Capacity;
                        Check(MsiRecordGetString(record, column, value, ref length));
                        row[column - 1] = value.ToString();
                    }
                    rows.Add(row);
                    if (rows.Count > 4000) throw new InvalidDataException("MSI 数据表过大。");
                }
                finally { MsiCloseHandle(record); }
            }
            return rows.ToArray();
        }
        finally { if (view != 0) { MsiViewClose(view); MsiCloseHandle(view); } }
    }

    private static void Check(uint result)
    {
        if (result != 0) throw new Win32Exception((int)result);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct FileInCabinet
    {
        [MarshalAs(UnmanagedType.LPWStr)] internal string Name;
        internal uint Size, Error;
        internal ushort Date, Time, Attributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] internal string Target;
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct FilePaths
    {
        [MarshalAs(UnmanagedType.LPWStr)] internal string Target;
        [MarshalAs(UnmanagedType.LPWStr)] internal string Source;
        internal uint Error, Flags;
    }
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate uint CabinetCallback(IntPtr context, uint notification, IntPtr parameter1, IntPtr parameter2);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupIterateCabinet(string cabinet, uint reserved, CabinetCallback callback, IntPtr context);
    [DllImport("msi.dll", CharSet = CharSet.Unicode)] private static extern uint MsiGetSummaryInformation(uint database, string path, uint count, out uint summary);
    [DllImport("msi.dll", CharSet = CharSet.Unicode)] private static extern uint MsiSummaryInfoGetProperty(uint summary, uint property, out uint type, out int integer, out long time, StringBuilder text, ref uint length);
    [DllImport("msi.dll", CharSet = CharSet.Unicode)] private static extern uint MsiOpenDatabase(string path, IntPtr persist, out uint database);
    [DllImport("msi.dll", CharSet = CharSet.Unicode)] private static extern uint MsiDatabaseOpenView(uint database, string query, out uint view);
    [DllImport("msi.dll")] private static extern uint MsiViewExecute(uint view, uint record);
    [DllImport("msi.dll")] private static extern uint MsiViewFetch(uint view, out uint record);
    [DllImport("msi.dll")] private static extern uint MsiViewClose(uint view);
    [DllImport("msi.dll")] private static extern uint MsiCloseHandle(uint handle);
    [DllImport("msi.dll", CharSet = CharSet.Unicode)] private static extern uint MsiRecordGetString(uint record, uint field, StringBuilder value, ref uint length);
    [DllImport("msi.dll")] private static extern uint MsiRecordReadStream(uint record, uint field, byte[] value, ref uint count);
    [DllImport("msi.dll", CharSet = CharSet.Unicode)] private static extern uint MsiEnumRelatedProducts(string upgrade, uint reserved, uint index, StringBuilder product);
    [DllImport("msi.dll", CharSet = CharSet.Unicode)] private static extern uint MsiGetProductInfo(string product, string property, StringBuilder value, ref uint length);
    [DllImport("msi.dll", CharSet = CharSet.Unicode)] private static extern int MsiGetComponentPath(string product, string component, StringBuilder path, ref uint length);
    [DllImport("msi.dll", CharSet = CharSet.Unicode)] private static extern uint MsiBeginTransaction(string name, uint attributes, out uint transaction, out IntPtr ownerChanged);
    [DllImport("msi.dll")] private static extern uint MsiEndTransaction(uint state);
    [DllImport("msi.dll", CharSet = CharSet.Unicode)] private static extern uint MsiInstallProduct(string package, string properties);
    [DllImport("msi.dll")] private static extern uint MsiSetInternalUI(uint level, IntPtr window);
    [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CloseHandle(IntPtr handle);
}
