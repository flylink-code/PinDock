using Microsoft.Win32;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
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
    private const string RecycleBinClsid = "{645FF040-5081-101B-9F08-00AA002F954E}";
    private const string RecycleBinUserDefaultIconSubKey = $@"Software\Microsoft\Windows\CurrentVersion\Explorer\CLSID\{RecycleBinClsid}\DefaultIcon";
    private const string RecycleBinClassesDefaultIconSubKey = $@"CLSID\{RecycleBinClsid}\DefaultIcon";

    private static readonly string? CurrentUserSid = ResolveCurrentUserSid();
    private static readonly EnumerationOptions RecycleBinEnumOptions = new()
    {
        AttributesToSkip = FileAttributes.None,
        IgnoreInaccessible = true
    };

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
        if (kind == SystemDesktopIconKind.RecycleBin)
            return LoadRecycleBinIcon(HasRecycleBinItems());

        return LoadSystemIconFromShell(GetDescriptor(kind));
    }

    /// <summary>
    /// 按回收站空/满状态直接从系统 DefaultIcon 注册表项提取图标，避免触发 Shell 对 $RECYCLE.BIN 的枚举或文件读取。
    /// </summary>
    public static ImageSource? LoadRecycleBinIcon(bool hasItems)
    {
        string valueName = hasItems ? "Full" : "Empty";
        string? iconSpec = ReadRecycleBinIconSpec(valueName);
        if (!string.IsNullOrWhiteSpace(iconSpec))
        {
            var icon = LoadIconFromLocation(iconSpec, 48);
            if (icon is not null)
                return icon;
        }

        return LoadSystemIconFromShell(GetDescriptor(SystemDesktopIconKind.RecycleBin));
    }

    /// <summary>
    /// 仅通过只读目录项枚举检查各本地固定磁盘 $RECYCLE.BIN 中是否存在 $I* 元数据条目：
    /// 不打开任何 $I* 文件内容，避免触发绿盾等加密/DLP 驱动对受控扩展名（.py/.md/.txt 等）的文件打开拦截。
    /// </summary>
    public static bool HasRecycleBinItems() =>
        HasRecycleBinItemsInDirectories(GetCandidateRecycleBinDirectories());

    public static bool HasRecycleBinItemsInDirectories(IEnumerable<string> directories)
    {
        foreach (string dir in directories)
        {
            if (!Directory.Exists(dir))
                continue;

            try
            {
                using var enumerator = Directory.EnumerateFiles(dir, "$I*", RecycleBinEnumOptions).GetEnumerator();
                if (enumerator.MoveNext())
                    return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        return false;
    }

    public static uint RegisterRecycleBinChangeNotification(IntPtr hwnd, uint callbackMessage)
    {
        var desc = GetDescriptor(SystemDesktopIconKind.RecycleBin);
        if (!TryParseDisplayName(desc.ShellClsidPath, out IntPtr pidl))
            return 0;

        try
        {
            var entry = new ShChangeNotifyEntry
            {
                pidl = pidl,
                fRecursive = true
            };
            return SHChangeNotifyRegister(
                hwnd,
                ShcnrfShellLevel | ShcnrfNewDelivery,
                RecycleNotifyEvents,
                callbackMessage,
                1,
                ref entry);
        }
        finally
        {
            CoTaskMemFree(pidl);
        }
    }

    public static void AcknowledgeShellChangeNotification(IntPtr wParam, IntPtr lParam)
    {
        IntPtr hLock = SHChangeNotification_Lock(wParam, unchecked((uint)lParam.ToInt64()), out _, out _);
        if (hLock != IntPtr.Zero)
            SHChangeNotification_Unlock(hLock);
    }

    public static void UnregisterChangeNotification(uint notifyId)
    {
        if (notifyId != 0)
            _ = SHChangeNotifyDeregister(notifyId);
    }

    private static ImageSource? LoadSystemIconFromShell(SystemDesktopIconDescriptor desc)
    {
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
                return CreateFrozenBitmapFromHIcon(info.hIcon, 48);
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

    private static ImageSource CreateFrozenBitmapFromHIcon(IntPtr hIcon, int size)
    {
        var bitmap = Imaging.CreateBitmapSourceFromHIcon(
            hIcon,
            Int32Rect.Empty,
            BitmapSizeOptions.FromWidthAndHeight(size, size));
        bitmap.Freeze();
        return bitmap;
    }

    private static string? ReadRecycleBinIconSpec(string valueName)
    {
        using (var userKey = Registry.CurrentUser.OpenSubKey(RecycleBinUserDefaultIconSubKey))
        {
            if (userKey?.GetValue(valueName) is string userVal && !string.IsNullOrWhiteSpace(userVal))
                return userVal;
        }

        using var classesKey = Registry.ClassesRoot.OpenSubKey(RecycleBinClassesDefaultIconSubKey);
        return classesKey?.GetValue(valueName) is string classesVal && !string.IsNullOrWhiteSpace(classesVal)
            ? classesVal
            : null;
    }

    private static ImageSource? LoadIconFromLocation(string iconSpec, int size)
    {
        var buffer = new StringBuilder(iconSpec.Trim(), Math.Max(260, iconSpec.Length + 16));
        int iconIndex = PathParseIconLocation(buffer);
        string iconPath = Environment.ExpandEnvironmentVariables(buffer.ToString().Trim());
        if (string.IsNullOrWhiteSpace(iconPath))
            return null;

        var icons = new IntPtr[1];
        var iconIds = new uint[1];
        uint extracted = PrivateExtractIcons(iconPath, iconIndex, size, size, icons, iconIds, 1, 0);
        if (extracted == 0 || icons[0] == IntPtr.Zero)
            return null;

        try
        {
            return CreateFrozenBitmapFromHIcon(icons[0], size);
        }
        finally
        {
            DestroyIcon(icons[0]);
        }
    }

    private static IEnumerable<string> GetCandidateRecycleBinDirectories()
    {
        DriveInfo[] drives;
        try
        {
            drives = DriveInfo.GetDrives();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            yield break;
        }

        foreach (var drive in drives)
        {
            string? candidate = null;
            try
            {
                if (drive.DriveType != DriveType.Fixed || !drive.IsReady)
                    continue;

                string recycleRoot = Path.Combine(drive.RootDirectory.FullName, "$RECYCLE.BIN");
                if (!string.IsNullOrEmpty(CurrentUserSid))
                {
                    string userDir = Path.Combine(recycleRoot, CurrentUserSid);
                    if (Directory.Exists(userDir))
                        candidate = userDir;
                    else if (Directory.Exists(recycleRoot))
                        candidate = recycleRoot;
                }
                else if (Directory.Exists(recycleRoot))
                {
                    candidate = recycleRoot;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }

            if (candidate is not null)
                yield return candidate;
        }
    }

    private static string? ResolveCurrentUserSid()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return identity.User?.Value;
    }

    private static int emptyRecycleBinInProgress;

    public static bool IsEmptyingRecycleBin => Volatile.Read(ref emptyRecycleBinInProgress) != 0;

    /// <summary>
    /// 在独立后台 STA 线程执行清空回收站（以 IntPtr.Zero 作为 owner），
    /// 避免 Windows 确认/进度对话框模态锁定或阻塞 PinDock 主 UI 线程。
    /// </summary>
    public static Task<bool> EmptyRecycleBinAsync()
    {
        if (Interlocked.CompareExchange(ref emptyRecycleBinInProgress, 1, 0) != 0)
            return Task.FromResult(false);

        return RunOnStaThreadAsync(() =>
        {
            try
            {
                _ = SHEmptyRecycleBin(IntPtr.Zero, null, 0);
                return true;
            }
            finally
            {
                Volatile.Write(ref emptyRecycleBinInProgress, 0);
            }
        });
    }

    /// <summary>
    /// 在独立后台 STA 线程将单个文件或目录移入回收站，避免大目录删除进度框阻塞 PinDock UI。
    /// </summary>
    public static Task SendToRecycleBinAsync(string path) =>
        RunOnStaThreadAsync(() =>
        {
            if (Directory.Exists(path))
            {
                Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(
                    path,
                    Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                    Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
            }
            else if (File.Exists(path))
            {
                Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(
                    path,
                    Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                    Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
            }
            return true;
        });

    /// <summary>
    /// 在独立后台 STA 线程批量将拖入的文件/目录移入回收站。
    /// </summary>
    public static Task SendToRecycleBinAsync(IReadOnlyList<string> paths) =>
        RunOnStaThreadAsync(() =>
        {
            foreach (string path in paths)
            {
                try
                {
                    if (Directory.Exists(path))
                    {
                        Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(
                            path,
                            Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                            Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                    }
                    else if (File.Exists(path))
                    {
                        Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(
                            path,
                            Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                            Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
                {
                }
            }
            return true;
        });

    public static Task<T> RunOnStaThreadAsync<T>(Func<T> work)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                tcs.SetResult(work());
            }
            catch (Exception ex)
            {
                tcs.SetException(ex);
            }
        })
        {
            IsBackground = true,
            Name = "PinDock.ShellStaWorker"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return tcs.Task;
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

    private const int ShcnrfShellLevel = 0x0002;
    private const int ShcnrfNewDelivery = 0x8000;
    private const int ShcneRenameItem = 0x00000001;
    private const int ShcneCreate = 0x00000002;
    private const int ShcneDelete = 0x00000004;
    private const int ShcneMkdir = 0x00000008;
    private const int ShcneRmdir = 0x00000010;
    private const int ShcneUpdateDir = 0x00001000;
    private const int ShcneUpdateItem = 0x00002000;
    private const int ShcneUpdateImage = 0x00008000;
    private const int ShcneRenameFolder = 0x00020000;
    private const int RecycleNotifyEvents =
        ShcneRenameItem | ShcneCreate | ShcneDelete | ShcneMkdir | ShcneRmdir |
        ShcneUpdateDir | ShcneUpdateItem | ShcneUpdateImage | ShcneRenameFolder;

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
    private struct ShChangeNotifyEntry
    {
        public IntPtr pidl;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fRecursive;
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
    private static extern int SHEmptyRecycleBin(IntPtr hwnd, string? pszRootPath, uint dwFlags);

    [DllImport("shell32.dll")]
    private static extern uint SHChangeNotifyRegister(
        IntPtr hwnd,
        int fSources,
        int fEvents,
        uint wMsg,
        int cEntries,
        ref ShChangeNotifyEntry pfsne);

    [DllImport("shell32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SHChangeNotifyDeregister(uint ulID);

    [DllImport("shell32.dll")]
    private static extern IntPtr SHChangeNotification_Lock(
        IntPtr hChange,
        uint dwProcId,
        out IntPtr pppidl,
        out int plEvent);

    [DllImport("shell32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SHChangeNotification_Unlock(IntPtr hLock);

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    private static extern int PathParseIconLocation(StringBuilder pszIconFile);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint PrivateExtractIcons(
        string szFileName,
        int nIconIndex,
        int cxIcon,
        int cyIcon,
        [Out] IntPtr[] phicon,
        [Out] uint[] piconid,
        uint nIcons,
        uint flags);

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
