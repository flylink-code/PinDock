using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Win32;

namespace PinDock;

public static class ExplorerMenuService
{
    public const string CmdDesktopOrganize = "--desktop-organize";
    public const string CmdDesktopToggle = "--desktop-toggle";
    public const string CmdDesktopAnchorRight = "--desktop-anchor-right";
    public const string CmdDesktopAnchorTop = "--desktop-anchor-top";
    public const string CmdDesktopAnchorBottom = "--desktop-anchor-bottom";
    public const string CmdDesktopAnchorLeft = "--desktop-anchor-left";
    public const string CmdDesktopArrange = "--desktop-arrange";
    public const string CmdDesktopSortName = "--desktop-sort-name";
    public const string CmdDesktopSortCount = "--desktop-sort-count";
    public const string CmdDesktopAddFolder = "--desktop-add-folder";
    public const string CmdDesktopAddCollection = "--desktop-add-collection";
    public const string CmdDesktopSettings = "--desktop-settings";

    private const string DirectoryShellKey = @"Software\Classes\Directory\shell\PinDock";
    private const string DirectoryBgShellKey = @"Software\Classes\Directory\Background\shell\PinDock";
    private const string DirectoryBgDesktopMenuKey = @"Software\Classes\Directory\Background\shell\PinDockDesktop";
    private const string DriveShellKey = @"Software\Classes\Drive\shell\PinDock";
    private const string FileShellKey = @"Software\Classes\*\shell\PinDock";
    private const string DesktopBgShellKey = @"Software\Classes\DesktopBackground\Shell\PinDockDesktop";
    private const string Win11ClassicClsidKey = @"Software\Classes\CLSID\{86ca1aa0-34aa-4e8b-a509-50c905bae2a2}";
    private const string Win11ClassicInprocKey = Win11ClassicClsidKey + @"\InprocServer32";
    private const string SparsePackageIdentityPrefix = "flylink.PinDock.ShellMenu_";
    private const string MenuTextZh = "添加到 PinDock";
    private const string MenuTextEn = "Add to PinDock";

    public static bool IsDesktopActionToken(string? token) => token?.ToLowerInvariant() is
        CmdDesktopOrganize or CmdDesktopToggle or CmdDesktopAnchorRight or CmdDesktopAnchorTop or CmdDesktopAnchorBottom or CmdDesktopAnchorLeft or
        CmdDesktopArrange or CmdDesktopSortName or CmdDesktopSortCount or
        CmdDesktopAddFolder or CmdDesktopAddCollection or CmdDesktopSettings;

    public static string? TryExtractDesktopAction(IReadOnlyList<string> args)
    {
        foreach (string arg in args)
        {
            if (IsDesktopActionToken(arg))
                return arg.ToLowerInvariant();
        }
        return null;
    }

    public static bool IsDesktopBackgroundRegistered()
    {
        using var key = Registry.CurrentUser.OpenSubKey(DirectoryBgDesktopMenuKey + @"\shell\01_Organize\command");
        return key?.GetValue(null) is string cmd && cmd.Contains(CmdDesktopOrganize, StringComparison.OrdinalIgnoreCase);
    }

    public static void SetDesktopBackgroundRegistered(bool enabled, string? executablePath = null, bool english = false)
    {
        if (enabled)
            RegisterDesktopBackground(executablePath ?? Environment.ProcessPath ?? throw new InvalidOperationException("无法确定当前程序路径。"), english);
        else
            UnregisterDesktopBackground();
    }

    public static void RegisterDesktopBackground(string executablePath, bool english = false)
    {
        // 同时写入 Directory\Background\shell 与 DesktopBackground\Shell：
        // Win11 Explorer 与 Directory Opus 等桌面外壳稳定读取 HKCU\Directory\Background\shell。
        WriteDesktopCascadeTree(DirectoryBgDesktopMenuKey, executablePath, english);
        WriteDesktopCascadeTree(DesktopBgShellKey, executablePath, english);
        NotifyShellAssociationChanged();
    }

    private static void WriteDesktopCascadeTree(string rootKeyPath, string executablePath, bool english)
    {
        Registry.CurrentUser.DeleteSubKeyTree(rootKeyPath, throwOnMissingSubKey: false);

        using var rootKey = Registry.CurrentUser.CreateSubKey(rootKeyPath);
        string rootTitle = english ? "PinDock Desktop" : "PinDock 桌面整理";
        rootKey.SetValue("MUIVerb", rootTitle);
        rootKey.SetValue("Icon", $"\"{executablePath}\",0");
        rootKey.SetValue("SubCommands", "");
        rootKey.SetValue("Position", "Top");

        WriteDesktopSubVerb(rootKey, "01_Organize",
            english ? "One-Click Organize Desktop…" : "一键整理桌面…",
            executablePath, CmdDesktopOrganize);
        WriteDesktopSubVerb(rootKey, "02_AnchorRight",
            english ? "Align Mini Folders to Right" : "微缩文件夹靠右排列",
            executablePath, CmdDesktopAnchorRight);
        WriteDesktopSubVerb(rootKey, "03_AnchorTop",
            english ? "Align Mini Folders to Top Center" : "微缩文件夹顶部居中排列",
            executablePath, CmdDesktopAnchorTop);
        WriteDesktopSubVerb(rootKey, "03b_AnchorBottom",
            english ? "Align Mini Folders to Bottom Center" : "微缩文件夹底部居中排列",
            executablePath, CmdDesktopAnchorBottom);
        WriteDesktopSubVerb(rootKey, "04_AnchorLeft",
            english ? "Align Mini Folders to Left" : "微缩文件夹靠左排列",
            executablePath, CmdDesktopAnchorLeft);
        WriteDesktopSubVerb(rootKey, "05_Toggle",
            english ? "Toggle Desktop Mode" : "开启 / 关闭桌面模式",
            executablePath, CmdDesktopToggle);
        WriteDesktopSubVerb(rootKey, "06_AddFolder",
            english ? "New Folder Portal Box…" : "新建文件夹映射盒子…",
            executablePath, CmdDesktopAddFolder);
        WriteDesktopSubVerb(rootKey, "07_AddCollection",
            english ? "New Collection Box…" : "新建收藏盒子…",
            executablePath, CmdDesktopAddCollection);
        WriteDesktopSubVerb(rootKey, "08_Settings",
            english ? "Manage Desktop Boxes & Settings…" : "管理桌面盒子与设置…",
            executablePath, CmdDesktopSettings);
    }

    public static void UnregisterDesktopBackground()
    {
        Registry.CurrentUser.DeleteSubKeyTree(DirectoryBgDesktopMenuKey, throwOnMissingSubKey: false);
        Registry.CurrentUser.DeleteSubKeyTree(DesktopBgShellKey, throwOnMissingSubKey: false);
        NotifyShellAssociationChanged();
    }

    /// <summary>
    /// 检测当前是否以 Win11 新版原生右键面板（Package Identity + IExplorerCommand）状态运行或已注册 Sparse MSIX。
    /// </summary>
    public static bool IsWin11ModernMenuRegistered()
    {
        if (IsRunningWithPackageIdentity())
            return true;

        using var packagesKey = Registry.CurrentUser.OpenSubKey(
            @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages");
        if (packagesKey is null) return false;

        foreach (string subName in packagesKey.GetSubKeyNames())
        {
            if (subName.StartsWith(SparsePackageIdentityPrefix, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public static bool HasWin11ModernMenuPayload(string? executablePath = null)
    {
        string? dir = Path.GetDirectoryName(executablePath ?? Environment.ProcessPath);
        if (string.IsNullOrWhiteSpace(dir)) return false;
        string dllPath = Path.Combine(dir, "PinDock.ShellExtension.dll");
        if (!File.Exists(dllPath)) return false;
        return File.Exists(Path.Combine(dir, "PinDock.Sparse.msix")) ||
               File.Exists(Path.Combine(dir, "ShellMenu", "AppxManifest.xml"));
    }

    /// <summary>
    /// 注册或卸载 Win11 新版右键菜单（Sparse MSIX + 原生 IExplorerCommand COM 扩展）。
    /// 对已自签名的 PinDock.Sparse.msix，若证书尚未受信任，将触发标准 UAC 请求导入证书后部署。
    /// </summary>
    public static void SetWin11ModernMenuEnabled(bool enabled, string? executablePath = null)
    {
        if (IsRunningWithPackageIdentity())
            return;

        string exePath = executablePath ?? Environment.ProcessPath ?? throw new InvalidOperationException("无法确定当前程序路径。");
        string appDir = Path.GetDirectoryName(exePath) ?? throw new InvalidOperationException("无法确定程序目录。");

        if (!enabled)
        {
            RunPowerShell(
                "Get-AppxPackage -Name 'flylink.PinDock.ShellMenu' | Remove-AppxPackage -ErrorAction Stop");
            NotifyShellAssociationChanged();
            return;
        }

        string dllPath = Path.Combine(appDir, "PinDock.ShellExtension.dll");
        if (!File.Exists(dllPath))
            throw new InvalidOperationException($"缺少 Win11 右键扩展组件：{dllPath}");

        string msixPath = Path.Combine(appDir, "PinDock.Sparse.msix");
        string certPath = Path.Combine(appDir, "PinDock.ShellMenu.cer");
        string manifestPath = Path.Combine(appDir, "ShellMenu", "AppxManifest.xml");
        string escapedDir = appDir.Replace("'", "''");

        // 1. 开发者模式已开启且存在松散 AppxManifest.xml 时，直接免 UAC 注册
        if (IsDeveloperModeEnabled() && File.Exists(manifestPath))
        {
            string escapedManifest = manifestPath.Replace("'", "''");
            RunPowerShell($"Add-AppxPackage -Register '{escapedManifest}' -ExternalLocation '{escapedDir}' -ForceUpdateFromAnyVersion -ErrorAction Stop");
            NotifyShellAssociationChanged();
            return;
        }

        if (!File.Exists(msixPath))
            throw new InvalidOperationException("缺少 Win11 Sparse 安装包（PinDock.Sparse.msix）。");

        // 2. 非开发者模式：确保自签名公钥证书已受本机信任（通过标准 Windows UAC 提权）
        if (File.Exists(certPath) && !IsCertificateTrustedForAppx(certPath))
        {
            TrustCertificateViaUac(certPath);
        }

        string escapedMsix = msixPath.Replace("'", "''");
        RunPowerShell($"Add-AppxPackage -Path '{escapedMsix}' -ExternalLocation '{escapedDir}' -ForceUpdateFromAnyVersion -ErrorAction Stop");
        NotifyShellAssociationChanged();
    }

    private static bool IsDeveloperModeEnabled()
    {
        using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\AppModelUnlock");
        return key?.GetValue("AllowDevelopmentWithoutDevLicense") is int val && val == 1;
    }

    private static bool IsCertificateTrustedForAppx(string certPath)
    {
        using var cert = X509CertificateLoader.LoadCertificateFromFile(certPath);
        return IsThumbprintInStore(StoreName.TrustedPeople, cert.Thumbprint) &&
               IsThumbprintInStore(StoreName.Root, cert.Thumbprint);
    }

    private static bool IsThumbprintInStore(StoreName storeName, string thumbprint)
    {
        using var store = new X509Store(storeName, StoreLocation.LocalMachine);
        store.Open(OpenFlags.ReadOnly);
        return store.Certificates.Find(X509FindType.FindByThumbprint, thumbprint, validOnly: false).Count > 0;
    }

    private static void TrustCertificateViaUac(string certPath)
    {
        string escapedCert = certPath.Replace("'", "''");
        string script = $"certutil.exe -addstore TrustedPeople '{escapedCert}' | Out-Null; if ($LASTEXITCODE -ne 0) {{ exit $LASTEXITCODE }}; certutil.exe -addstore Root '{escapedCert}' | Out-Null; exit $LASTEXITCODE";
        var psi = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden,
            Arguments = $"-NoProfile -ExecutionPolicy Bypass -Command \"{script.Replace("\"", "\\\"")}\""
        };
        try
        {
            using var proc = Process.Start(psi) ?? throw new InvalidOperationException("无法请求管理员权限以信任右键扩展签名证书。");
            proc.WaitForExit();
            if (proc.ExitCode != 0)
                throw new InvalidOperationException($"导入右键扩展签名证书失败（退出码 {proc.ExitCode}）。");
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223 /* ERROR_CANCELLED */)
        {
            throw new InvalidOperationException("您取消了管理员权限授权，未启用 Win11 新版右键菜单。", ex);
        }
    }

    public static bool IsRunningWithPackageIdentity()
    {
        uint length = 0;
        int rc = GetCurrentPackageFullName(ref length, IntPtr.Zero);
        return rc != 15700 /* APPMODEL_ERROR_NO_PACKAGE */;
    }

    public static bool IsRegistered()
    {
        using var key = Registry.CurrentUser.OpenSubKey(DirectoryShellKey + @"\command");
        return key?.GetValue(null) is string cmd && cmd.Contains("--add", StringComparison.OrdinalIgnoreCase);
    }

    public static void SetRegistered(bool enabled, string? executablePath = null, bool english = false)
    {
        if (enabled)
            Register(executablePath ?? Environment.ProcessPath ?? throw new InvalidOperationException("无法确定当前程序路径。"), english);
        else
            Unregister();
    }

    public static void Register(string executablePath, bool english = false)
    {
        string text = english ? MenuTextEn : MenuTextZh;
        WriteVerb(DirectoryShellKey, executablePath, "%1", text);
        WriteVerb(DirectoryBgShellKey, executablePath, "%V", text);
        WriteVerb(DriveShellKey, executablePath, "%1", text);
        WriteVerb(FileShellKey, executablePath, "%1", text);
        CreateSendToShortcut(executablePath);
        NotifyShellAssociationChanged();
    }

    public static void Unregister()
    {
        Registry.CurrentUser.DeleteSubKeyTree(DirectoryShellKey, throwOnMissingSubKey: false);
        Registry.CurrentUser.DeleteSubKeyTree(DirectoryBgShellKey, throwOnMissingSubKey: false);
        Registry.CurrentUser.DeleteSubKeyTree(DriveShellKey, throwOnMissingSubKey: false);
        Registry.CurrentUser.DeleteSubKeyTree(FileShellKey, throwOnMissingSubKey: false);
        RemoveSendToShortcut();
        NotifyShellAssociationChanged();
    }

    public static bool IsWin11ClassicMenuEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(Win11ClassicInprocKey);
        return key is not null && key.GetValue(null) is string val && val.Length == 0;
    }

    public static void SetWin11ClassicMenuEnabled(bool enabled, bool restartExplorer = false)
    {
        if (enabled)
        {
            using var key = Registry.CurrentUser.CreateSubKey(Win11ClassicInprocKey);
            key.SetValue(null, "");
        }
        else
        {
            Registry.CurrentUser.DeleteSubKeyTree(Win11ClassicClsidKey, throwOnMissingSubKey: false);
        }
        NotifyShellAssociationChanged();
        if (restartExplorer)
        {
            RestartExplorerProcess();
        }
    }

    public static string BuildCommand(string executablePath, string token = "%1") =>
        $"\"{executablePath}\" --add \"{token} \"";

    public static string? TryExtractAddPath(IReadOnlyList<string> args)
    {
        var all = ExtractAddPaths(args);
        return all.Count > 0 ? all[0] : null;
    }

    public static IReadOnlyList<string> ExtractAddPaths(IReadOnlyList<string> args)
    {
        var results = new List<string>();
        for (int i = 0; i < args.Count; i++)
        {
            string arg = args[i];
            if (string.Equals(arg, "--add", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 < args.Count)
                {
                    string? cleaned = CleanPathArg(args[++i]);
                    if (cleaned is not null) results.Add(cleaned);
                }
                continue;
            }
            if (arg.StartsWith("--", StringComparison.Ordinal))
                continue;
            string? pos = CleanPathArg(arg);
            if (pos is not null && (File.Exists(pos) || Directory.Exists(pos)))
                results.Add(pos);
        }
        return results;
    }

    private static string? CleanPathArg(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string s = raw.Trim().Trim('"').Trim();
        if (s.Length == 0) return null;
        if (s.Length == 2 && char.IsLetter(s[0]) && s[1] == ':')
            return s + @"\";
        return s;
    }

    private static void WriteDesktopSubVerb(RegistryKey rootKey, string subName, string title, string executablePath, string actionFlag)
    {
        using var subKey = rootKey.CreateSubKey($@"shell\{subName}");
        subKey.SetValue("MUIVerb", title);
        subKey.SetValue("Icon", $"\"{executablePath}\",0");
        using var cmdKey = subKey.CreateSubKey("command");
        cmdKey.SetValue(null, $"\"{executablePath}\" {actionFlag}");
    }

    private static void RunPowerShell(string script)
    {
        var psi = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-ExecutionPolicy");
        psi.ArgumentList.Add("Bypass");
        psi.ArgumentList.Add("-Command");
        psi.ArgumentList.Add(script);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("无法启动 PowerShell 执行注册命令。");
        string stderr = proc.StandardError.ReadToEnd();
        string stdout = proc.StandardOutput.ReadToEnd();
        if (!proc.WaitForExit(15_000))
        {
            try { proc.Kill(); }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException) { }
            throw new InvalidOperationException("PowerShell 注册超时。");
        }
        if (proc.ExitCode != 0)
        {
            string detail = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
            throw new InvalidOperationException(detail.Trim());
        }
    }

    private static void WriteVerb(string subKeyPath, string executablePath, string token, string menuText)
    {
        using var verbKey = Registry.CurrentUser.CreateSubKey(subKeyPath);
        verbKey.SetValue(null, menuText);
        verbKey.SetValue("MUIVerb", menuText);
        verbKey.SetValue("Icon", $"\"{executablePath}\",0");
        verbKey.SetValue("Position", "Top");
        using var commandKey = verbKey.CreateSubKey("command");
        commandKey.SetValue(null, BuildCommand(executablePath, token));
    }

    private static void CreateSendToShortcut(string executablePath)
    {
        try
        {
            string sendToDir = Environment.GetFolderPath(Environment.SpecialFolder.SendTo);
            if (string.IsNullOrWhiteSpace(sendToDir) || !Directory.Exists(sendToDir)) return;
            string shortcutPath = Path.Combine(sendToDir, "PinDock.lnk");
            Type? shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType is null) return;
            dynamic shell = Activator.CreateInstance(shellType)!;
            dynamic shortcut = shell.CreateShortcut(shortcutPath);
            shortcut.TargetPath = executablePath;
            shortcut.WorkingDirectory = Path.GetDirectoryName(executablePath) ?? "";
            shortcut.Description = "添加到 PinDock / Add to PinDock";
            shortcut.IconLocation = $"{executablePath},0";
            shortcut.Save();
        }
        catch (Exception ex) when (
            ex is UnauthorizedAccessException or IOException or InvalidOperationException or Win32Exception or
            System.Security.SecurityException or COMException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
        {
            CrashLog.Report("ExplorerMenu.CreateSendToShortcut", ex);
        }
    }

    private static void RemoveSendToShortcut()
    {
        try
        {
            string sendToDir = Environment.GetFolderPath(Environment.SpecialFolder.SendTo);
            if (string.IsNullOrWhiteSpace(sendToDir)) return;
            string shortcutPath = Path.Combine(sendToDir, "PinDock.lnk");
            if (File.Exists(shortcutPath)) File.Delete(shortcutPath);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            CrashLog.Report("ExplorerMenu.RemoveSendToShortcut", ex);
        }
    }

    private static void NotifyShellAssociationChanged()
    {
        try
        {
            SHChangeNotify(0x08000000 /* SHCNE_ASSOCCHANGED */, 0x0000 /* SHCNF_IDLIST */, IntPtr.Zero, IntPtr.Zero);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            CrashLog.Report("ExplorerMenu.NotifyShell", ex);
        }
    }

    private static void RestartExplorerProcess()
    {
        try
        {
            foreach (var proc in Process.GetProcessesByName("explorer"))
            {
                try { proc.Kill(); proc.WaitForExit(2000); }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException) { }
                finally { proc.Dispose(); }
            }
            Process.Start(new ProcessStartInfo("explorer.exe") { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or System.Security.SecurityException)
        {
            CrashLog.Report("ExplorerMenu.RestartExplorer", ex);
        }
    }

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(int wEventId, uint uFlags, IntPtr dwItem1, IntPtr dwItem2);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetCurrentPackageFullName(ref uint packageFullNameLength, IntPtr packageFullName);
}
