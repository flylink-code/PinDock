using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace PinDock.Desktop;

public sealed record SystemDesktopIconDescriptor(
    SystemDesktopIconKind Kind,
    string ShellClsidPath,
    string LaunchTarget,
    string DefaultZhName,
    string DefaultEnName);

/// <summary>
/// 管理系统级桌面虚拟图标（此电脑、回收站、用户文件夹、控制面板、网络）：
/// - 提取原生高清 Shell 图标（自动反映回收站空/满状态）；
/// - 启动与清空回收站；
/// - 只读读取原生桌面 SysListView32 图标坐标，以便隐藏原生桌面图标时将系统图标留在原位不动。
/// </summary>
public static class DesktopSystemIconsService
{
    public static readonly IReadOnlyList<SystemDesktopIconDescriptor> AllDescriptors =
    [
        new(SystemDesktopIconKind.ThisPc, "::{20D04FE0-3AEA-1069-A2D8-08002B30309D}", "shell:MyComputerFolder", "此电脑", "This PC"),
        new(SystemDesktopIconKind.RecycleBin, "::{645FF040-5081-101B-9F08-00AA002F954E}", "shell:RecycleBinFolder", "回收站", "Recycle Bin"),
        new(SystemDesktopIconKind.UserFiles, "::{59031A47-3F72-44A7-89C5-5595FE6B30EE}", Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), Environment.UserName, Environment.UserName),
        new(SystemDesktopIconKind.ControlPanel, "::{26EE0668-A00A-44D7-9371-BEB064C98683}", "shell:ControlPanelFolder", "控制面板", "Control Panel"),
        new(SystemDesktopIconKind.Network, "::{F02C1A0D-BE21-4350-88B0-7367FC96EF3C}", "shell:NetworkPlacesFolder", "网络", "Network")
    ];

    public static SystemDesktopIconDescriptor GetDescriptor(SystemDesktopIconKind kind) =>
        AllDescriptors.First(d => d.Kind == kind);

    public static string GetDisplayName(SystemDesktopIconKind kind, bool isEnglish)
    {
        var desc = GetDescriptor(kind);
        if (kind == SystemDesktopIconKind.UserFiles)
            return string.IsNullOrWhiteSpace(Environment.UserName) ? (isEnglish ? "User" : "用户") : Environment.UserName;

        // 优先尝试读取系统原生本地化显示名（如“此电脑”/“This PC”），失败回退默认中英文
        if (TryParseDisplayName(desc.ShellClsidPath, out IntPtr pidl))
        {
            try
            {
                var info = new ShFileInfo();
                IntPtr res = SHGetFileInfo(pidl, 0, ref info, (uint)Marshal.SizeOf<ShFileInfo>(), ShgfiPidl | ShgfiDisplayName);
                if (res != IntPtr.Zero && !string.IsNullOrWhiteSpace(info.szDisplayName))
                    return info.szDisplayName;
            }
            finally
            {
                CoTaskMemFree(pidl);
            }
        }

        return isEnglish ? desc.DefaultEnName : desc.DefaultZhName;
    }

    public static ImageSource? LoadSystemIcon(SystemDesktopIconKind kind)
    {
        var desc = GetDescriptor(kind);
        if (!TryParseDisplayName(desc.ShellClsidPath, out IntPtr pidl))
            return null;

        try
        {
            var info = new ShFileInfo();
            IntPtr res = SHGetFileInfo(pidl, 0, ref info, (uint)Marshal.SizeOf<ShFileInfo>(), ShgfiPidl | ShgfiIcon | ShgfiLargeIcon);
            if (res == IntPtr.Zero || info.hIcon == IntPtr.Zero)
                return null;

            try
            {
                var bitmap = Imaging.CreateBitmapSourceFromHIcon(
                    info.hIcon,
                    Int32Rect.Empty,
                    BitmapSizeOptions.FromWidthAndHeight(48, 48));
                bitmap.Freeze();
                return bitmap;
            }
            finally
            {
                DestroyIcon(info.hIcon);
            }
        }
        finally
        {
            CoTaskMemFree(pidl);
        }
    }

    public static long QueryRecycleBinItemCount()
    {
        var query = new ShQueryRbInfo { cbSize = Marshal.SizeOf<ShQueryRbInfo>() };
        int hr = SHQueryRecycleBin(null, ref query);
        return hr == 0 ? query.i64NumItems : 0;
    }

    public static void EmptyRecycleBin(IntPtr ownerHwnd)
    {
        _ = SHEmptyRecycleBin(ownerHwnd, null, 0);
    }

    public static void Launch(SystemDesktopIconKind kind)
    {
        var desc = GetDescriptor(kind);
        string target = desc.LaunchTarget;
        Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
    }

    public static void OpenSystemProperties()
    {
        Process.Start(new ProcessStartInfo("ms-settings:about") { UseShellExecute = true });
    }

    /// <summary>
    /// 只读查询当前原生桌面（SysListView32）中各系统图标的真实屏幕像素坐标。
    /// 若在非交互会话或权限受限环境下读取失败，返回空字典由调用方按默认网格排布。
    /// </summary>
    public static Dictionary<SystemDesktopIconKind, DesktopIconPosition> TryReadNativeSystemIconPositions()
    {
        var result = new Dictionary<SystemDesktopIconKind, DesktopIconPosition>();
        var handles = DesktopHostService.FindDesktopShellHandles();
        if (handles.ListView == IntPtr.Zero)
            return result;

        int count = (int)SendMessage(handles.ListView, LvmGetItemCount, IntPtr.Zero, IntPtr.Zero);
        if (count <= 0 || count > 2048)
            return result;

        _ = GetWindowThreadProcessId(handles.ListView, out uint pid);
        if (pid == 0)
            return result;

        IntPtr hProcess = OpenProcess(ProcessVmOperation | ProcessVmRead | ProcessVmWrite, false, pid);
        if (hProcess == IntPtr.Zero)
            return result;

        // 预先构建每个系统图标的可能显示名映射（系统当前本地化名 + 中英文兜底名）
        var nameLookup = BuildSystemIconNameLookup();

        GetWindowRect(handles.ListView, out var listViewRect);
        const int maxChars = 260;
        int lvItemSize = Marshal.SizeOf<LvItemW>();
        int pointSize = Marshal.SizeOf<NativePoint>();
        int textBytes = maxChars * 2;
        IntPtr remoteMem = VirtualAllocEx(hProcess, IntPtr.Zero, (nuint)(lvItemSize + pointSize + textBytes), MemCommit | MemReserve, PageReadWrite);
        if (remoteMem == IntPtr.Zero)
        {
            CloseHandle(hProcess);
            return result;
        }

        try
        {
            IntPtr remoteLvItem = remoteMem;
            IntPtr remotePoint = IntPtr.Add(remoteMem, lvItemSize);
            IntPtr remoteText = IntPtr.Add(remotePoint, pointSize);

            byte[] textBuffer = new byte[textBytes];
            byte[] pointBuffer = new byte[pointSize];

            for (int i = 0; i < count; i++)
            {
                var lvItem = new LvItemW
                {
                    mask = LvifText,
                    iItem = i,
                    iSubItem = 0,
                    pszText = remoteText,
                    cchTextMax = maxChars
                };

                byte[] itemBytes = StructToBytes(lvItem);
                if (!WriteProcessMemory(hProcess, remoteLvItem, itemBytes, (nuint)itemBytes.Length, out _))
                    continue;

                int charsCopied = (int)SendMessage(handles.ListView, LvmGetItemTextW, (IntPtr)i, remoteLvItem);
                if (charsCopied <= 0)
                    continue;

                if (!ReadProcessMemory(hProcess, remoteText, textBuffer, (nuint)Math.Min(textBytes, (charsCopied + 1) * 2), out _))
                    continue;

                string label = System.Text.Encoding.Unicode.GetString(textBuffer, 0, charsCopied * 2).TrimEnd('\0').Trim();
                if (!nameLookup.TryGetValue(label, out var kind) || result.ContainsKey(kind))
                    continue;

                if (SendMessage(handles.ListView, LvmGetItemPosition, (IntPtr)i, remotePoint) == IntPtr.Zero)
                    continue;

                if (!ReadProcessMemory(hProcess, remotePoint, pointBuffer, (nuint)pointSize, out _))
                    continue;

                var pt = BytesToStruct<NativePoint>(pointBuffer);
                result[kind] = new DesktopIconPosition
                {
                    X = listViewRect.Left + pt.X,
                    Y = listViewRect.Top + pt.Y
                };

                if (result.Count == AllDescriptors.Count)
                    break;
            }
        }
        finally
        {
            VirtualFreeEx(hProcess, remoteMem, 0, MemRelease);
            CloseHandle(hProcess);
        }

        return result;
    }

    public static DesktopIconPosition GetDefaultPosition(SystemDesktopIconKind kind, ScreenRect workArea)
    {
        int index = 0;
        for (int i = 0; i < AllDescriptors.Count; i++)
        {
            if (AllDescriptors[i].Kind == kind)
            {
                index = i;
                break;
            }
        }
        return new DesktopIconPosition
        {
            X = workArea.X + 14,
            Y = workArea.Y + 14 + index * 102
        };
    }

    private static Dictionary<string, SystemDesktopIconKind> BuildSystemIconNameLookup()
    {
        var map = new Dictionary<string, SystemDesktopIconKind>(StringComparer.OrdinalIgnoreCase);
        foreach (var desc in AllDescriptors)
        {
            map[desc.DefaultZhName] = desc.Kind;
            map[desc.DefaultEnName] = desc.Kind;
            string nativeName = GetDisplayName(desc.Kind, isEnglish: false);
            if (!string.IsNullOrWhiteSpace(nativeName))
                map[nativeName] = desc.Kind;
        }
        map["我的电脑"] = SystemDesktopIconKind.ThisPc;
        map["计算机"] = SystemDesktopIconKind.ThisPc;
        map["Computer"] = SystemDesktopIconKind.ThisPc;
        return map;
    }

    private static bool TryParseDisplayName(string displayName, out IntPtr pidl)
    {
        int hr = SHParseDisplayName(displayName, IntPtr.Zero, out pidl, 0, out _);
        return hr == 0 && pidl != IntPtr.Zero;
    }

    private static byte[] StructToBytes<T>(T value) where T : struct
    {
        int size = Marshal.SizeOf<T>();
        byte[] bytes = new byte[size];
        IntPtr ptr = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(value, ptr, false);
            Marshal.Copy(ptr, bytes, 0, size);
            return bytes;
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    private static T BytesToStruct<T>(byte[] bytes) where T : struct
    {
        IntPtr ptr = Marshal.AllocHGlobal(bytes.Length);
        try
        {
            Marshal.Copy(bytes, 0, ptr, bytes.Length);
            return Marshal.PtrToStructure<T>(ptr);
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    private const uint ShgfiPidl = 0x000000008;
    private const uint ShgfiIcon = 0x000000100;
    private const uint ShgfiDisplayName = 0x000000200;
    private const uint ShgfiLargeIcon = 0x000000000;

    private const uint ProcessVmOperation = 0x0008;
    private const uint ProcessVmRead = 0x0010;
    private const uint ProcessVmWrite = 0x0020;
    private const uint MemCommit = 0x1000;
    private const uint MemReserve = 0x2000;
    private const uint MemRelease = 0x8000;
    private const uint PageReadWrite = 0x04;

    private const int LvmFirst = 0x1000;
    private const int LvmGetItemCount = LvmFirst + 4;
    private const int LvmGetItemPosition = LvmFirst + 16;
    private const int LvmGetItemTextW = LvmFirst + 115;
    private const uint LvifText = 0x0001;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShFileInfo
    {
        public IntPtr hIcon;
        public int iIcon;
        public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
        public string szTypeName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ShQueryRbInfo
    {
        public int cbSize;
        public long i64Size;
        public long i64NumItems;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LvItemW
    {
        public uint mask;
        public int iItem;
        public int iSubItem;
        public uint state;
        public uint stateMask;
        public IntPtr pszText;
        public int cchTextMax;
        public int iImage;
        public IntPtr lParam;
        public int iIndent;
        public int iGroupId;
        public uint cColumns;
        public IntPtr puColumns;
        public IntPtr piColFmt;
        public int iGroup;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHParseDisplayName(string pszName, IntPtr pbc, out IntPtr ppidl, uint sfgaoIn, out uint psfgaoOut);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfo(IntPtr pidl, uint dwFileAttributes, ref ShFileInfo psfi, uint cbFileInfo, uint uFlags);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHQueryRecycleBin(string? pszRootPath, ref ShQueryRbInfo pSHQueryRBInfo);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHEmptyRecycleBin(IntPtr hwnd, string? pszRootPath, uint dwFlags);

    [DllImport("ole32.dll")]
    private static extern void CoTaskMemFree(IntPtr pv);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hWnd, out Rect rect);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr VirtualAllocEx(IntPtr hProcess, IntPtr lpAddress, nuint dwSize, uint flAllocationType, uint flProtect);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool VirtualFreeEx(IntPtr hProcess, IntPtr lpAddress, nuint dwSize, uint dwFreeType);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WriteProcessMemory(IntPtr hProcess, IntPtr lpBaseAddress, byte[] lpBuffer, nuint nSize, out nuint lpNumberOfBytesWritten);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReadProcessMemory(IntPtr hProcess, IntPtr lpBaseAddress, byte[] lpBuffer, nuint nSize, out nuint lpNumberOfBytesRead);
}
