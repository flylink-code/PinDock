#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <shobjidl.h>
#include <shlwapi.h>
#include <shlobj.h>
#include <knownfolders.h>
#include <objbase.h>
#include <atomic>
#include <string>
#include <vector>

#pragma comment(lib, "ole32.lib")
#pragma comment(lib, "shell32.lib")
#pragma comment(lib, "shlwapi.lib")
#pragma comment(lib, "user32.lib")

// {6C7A3B21-8E4F-4A9D-B5C1-9E2F4A7B1D01} - PinDock 桌面整理级联菜单 (DesktopBackground)
static const GUID CLSID_PinDockDesktopMenu =
    { 0x6c7a3b21, 0x8e4f, 0x4a9d, { 0xb5, 0xc1, 0x9e, 0x2f, 0x4a, 0x7b, 0x1d, 0x01 } };

// {6C7A3B21-8E4F-4A9D-B5C1-9E2F4A7B1D02} - 添加到 PinDock (*, Directory, Directory\Background, Drive)
static const GUID CLSID_PinDockAddItem =
    { 0x6c7a3b21, 0x8e4f, 0x4a9d, { 0xb5, 0xc1, 0x9e, 0x2f, 0x4a, 0x7b, 0x1d, 0x02 } };

static HMODULE g_module = nullptr;
static std::atomic<long> g_dllRefCount{ 0 };

static bool IsChineseUi()
{
    LANGID lang = GetUserDefaultUILanguage();
    return PRIMARYLANGID(lang) == LANG_CHINESE;
}

static std::wstring GetAppDirectory()
{
    wchar_t buffer[MAX_PATH] = {};
    DWORD len = GetModuleFileNameW(g_module, buffer, MAX_PATH);
    if (len == 0 || len >= MAX_PATH)
        return L"";

    PathRemoveFileSpecW(buffer);
    std::wstring path(buffer);
    if (!path.empty() && path.back() != L'\\')
        path.push_back(L'\\');
    return path;
}

static std::wstring GetPinDockExePath()
{
    std::wstring dir = GetAppDirectory();
    return dir.empty() ? L"" : dir + L"PinDock.exe";
}

// Win11 XAML 右键菜单优先使用 PNG 图标路径（经 WIC 正确做 Premultiplied Alpha，避免红黄彩虹边）
static std::wstring GetPinDockMenuIconSpec()
{
    std::wstring dir = GetAppDirectory();
    if (dir.empty()) return L"";

    std::wstring png = dir + L"Assets\\Square44x44Logo.png";
    if (GetFileAttributesW(png.c_str()) != INVALID_FILE_ATTRIBUTES)
        return png;

    return dir + L"PinDock.exe,0";
}

static HRESULT AllocCoTaskString(const std::wstring& value, PWSTR* outStr)
{
    if (!outStr) return E_POINTER;
    size_t bytes = (value.size() + 1) * sizeof(wchar_t);
    PWSTR copy = static_cast<PWSTR>(CoTaskMemAlloc(bytes));
    if (!copy) return E_OUTOFMEMORY;
    memcpy(copy, value.c_str(), bytes);
    *outStr = copy;
    return S_OK;
}

static std::wstring NormalizeDirPath(std::wstring path)
{
    while (path.size() > 3 && (path.back() == L'\\' || path.back() == L'/'))
        path.pop_back();
    return path;
}

static std::wstring TryGetBackgroundFolderPathFromSite(IUnknown* site)
{
    if (!site) return L"";
    IServiceProvider* sp = nullptr;
    if (FAILED(site->QueryInterface(IID_PPV_ARGS(&sp))) || !sp)
        return L"";

    std::wstring result;
    IFolderView* fv = nullptr;
    if (SUCCEEDED(sp->QueryService(SID_SFolderView, IID_PPV_ARGS(&fv))) && fv)
    {
        IPersistFolder2* pf = nullptr;
        if (SUCCEEDED(fv->GetFolder(IID_PPV_ARGS(&pf))) && pf)
        {
            PIDLIST_ABSOLUTE pidl = nullptr;
            if (SUCCEEDED(pf->GetCurFolder(&pidl)) && pidl)
            {
                wchar_t path[MAX_PATH] = {};
                if (SHGetPathFromIDListW(pidl, path))
                    result = path;
                CoTaskMemFree(pidl);
            }
            pf->Release();
        }
        fv->Release();
    }
    sp->Release();
    return result;
}

static std::wstring TryGetSingleItemPath(IShellItemArray* psiItemArray)
{
    if (!psiItemArray) return L"";
    DWORD count = 0;
    if (FAILED(psiItemArray->GetCount(&count)) || count != 1)
        return L"";

    IShellItem* item = nullptr;
    if (FAILED(psiItemArray->GetItemAt(0, &item)) || !item)
        return L"";

    std::wstring result;
    PWSTR path = nullptr;
    if (SUCCEEDED(item->GetDisplayName(SIGDN_FILESYSPATH, &path)) && path)
    {
        result = path;
        CoTaskMemFree(path);
    }
    item->Release();
    return result;
}

static bool IsDesktopPath(const std::wstring& rawPath)
{
    std::wstring norm = NormalizeDirPath(rawPath);
    if (norm.empty()) return false;

    PWSTR desktopPathRaw = nullptr;
    if (FAILED(SHGetKnownFolderPath(FOLDERID_Desktop, 0, nullptr, &desktopPathRaw)) || !desktopPathRaw)
        return false;

    std::wstring desktopPath = NormalizeDirPath(desktopPathRaw);
    CoTaskMemFree(desktopPathRaw);
    return _wcsicmp(norm.c_str(), desktopPath.c_str()) == 0;
}

static bool IsDesktopBackgroundContext(IShellItemArray* psiItemArray, IUnknown* site)
{
    std::wstring itemPath = TryGetSingleItemPath(psiItemArray);
    if (!itemPath.empty())
        return IsDesktopPath(itemPath);

    std::wstring bgPath = TryGetBackgroundFolderPathFromSite(site);
    if (!bgPath.empty())
        return IsDesktopPath(bgPath);

    return false;
}

static HRESULT LaunchPinDockWithArgs(const std::wstring& args)
{
    std::wstring exe = GetPinDockExePath();
    if (exe.empty()) return E_FAIL;

    std::wstring cmdLine = L"\"" + exe + L"\" " + args;
    std::vector<wchar_t> mutableCmd(cmdLine.begin(), cmdLine.end());
    mutableCmd.push_back(L'\0');

    STARTUPINFOW si{};
    si.cb = sizeof(si);
    PROCESS_INFORMATION pi{};
    if (!CreateProcessW(
            exe.c_str(),
            mutableCmd.data(),
            nullptr,
            nullptr,
            FALSE,
            CREATE_NO_WINDOW,
            nullptr,
            nullptr,
            &si,
            &pi))
    {
        return HRESULT_FROM_WIN32(GetLastError());
    }

    CloseHandle(pi.hThread);
    CloseHandle(pi.hProcess);
    return S_OK;
}

// 单个可执行子命令（用于桌面整理级联菜单）
class PinDockActionSubCommand final : public IExplorerCommand
{
public:
    PinDockActionSubCommand(std::wstring title, std::wstring cliArg)
        : m_title(std::move(title)), m_cliArg(std::move(cliArg))
    {
        g_dllRefCount.fetch_add(1);
    }

    ~PinDockActionSubCommand()
    {
        g_dllRefCount.fetch_sub(1);
    }

    IFACEMETHODIMP QueryInterface(REFIID riid, void** ppv) override
    {
        if (!ppv) return E_POINTER;
        if (riid == IID_IUnknown || riid == IID_IExplorerCommand)
        {
            *ppv = static_cast<IExplorerCommand*>(this);
            AddRef();
            return S_OK;
        }
        *ppv = nullptr;
        return E_NOINTERFACE;
    }

    IFACEMETHODIMP_(ULONG) AddRef() override { return static_cast<ULONG>(m_refCount.fetch_add(1) + 1); }
    IFACEMETHODIMP_(ULONG) Release() override
    {
        long count = m_refCount.fetch_sub(1) - 1;
        if (count == 0) delete this;
        return static_cast<ULONG>(count);
    }

    IFACEMETHODIMP GetTitle(IShellItemArray*, LPWSTR* ppszName) override { return AllocCoTaskString(m_title, ppszName); }
    IFACEMETHODIMP GetIcon(IShellItemArray*, LPWSTR* ppszIcon) override
    {
        std::wstring icon = GetPinDockMenuIconSpec();
        return icon.empty() ? E_NOTIMPL : AllocCoTaskString(icon, ppszIcon);
    }
    IFACEMETHODIMP GetToolTip(IShellItemArray*, LPWSTR* ppszInfotip) override
    {
        if (ppszInfotip) *ppszInfotip = nullptr;
        return E_NOTIMPL;
    }
    IFACEMETHODIMP GetCanonicalName(GUID* pguidCommandName) override
    {
        if (pguidCommandName) *pguidCommandName = GUID_NULL;
        return E_NOTIMPL;
    }
    IFACEMETHODIMP GetState(IShellItemArray*, BOOL, EXPCMDSTATE* pCmdState) override
    {
        if (!pCmdState) return E_POINTER;
        *pCmdState = ECS_ENABLED;
        return S_OK;
    }
    IFACEMETHODIMP Invoke(IShellItemArray*, IBindCtx*) override
    {
        return LaunchPinDockWithArgs(m_cliArg);
    }
    IFACEMETHODIMP GetFlags(EXPCMDFLAGS* pFlags) override
    {
        if (!pFlags) return E_POINTER;
        *pFlags = ECF_DEFAULT;
        return S_OK;
    }
    IFACEMETHODIMP EnumSubCommands(IEnumExplorerCommand** ppEnum) override
    {
        if (ppEnum) *ppEnum = nullptr;
        return E_NOTIMPL;
    }

private:
    std::atomic<long> m_refCount{ 1 };
    std::wstring m_title;
    std::wstring m_cliArg;
};

class PinDockCommandEnumerator final : public IEnumExplorerCommand
{
public:
    explicit PinDockCommandEnumerator(std::vector<IExplorerCommand*> commands)
        : m_commands(std::move(commands))
    {
        g_dllRefCount.fetch_add(1);
    }

    ~PinDockCommandEnumerator()
    {
        for (auto* cmd : m_commands)
            if (cmd) cmd->Release();
        g_dllRefCount.fetch_sub(1);
    }

    IFACEMETHODIMP QueryInterface(REFIID riid, void** ppv) override
    {
        if (!ppv) return E_POINTER;
        if (riid == IID_IUnknown || riid == IID_IEnumExplorerCommand)
        {
            *ppv = static_cast<IEnumExplorerCommand*>(this);
            AddRef();
            return S_OK;
        }
        *ppv = nullptr;
        return E_NOINTERFACE;
    }

    IFACEMETHODIMP_(ULONG) AddRef() override { return static_cast<ULONG>(m_refCount.fetch_add(1) + 1); }
    IFACEMETHODIMP_(ULONG) Release() override
    {
        long count = m_refCount.fetch_sub(1) - 1;
        if (count == 0) delete this;
        return static_cast<ULONG>(count);
    }

    IFACEMETHODIMP Next(ULONG celt, IExplorerCommand** pUICommand, ULONG* pceltFetched) override
    {
        if (!pUICommand) return E_POINTER;
        ULONG fetched = 0;
        while (fetched < celt && m_index < m_commands.size())
        {
            pUICommand[fetched] = m_commands[m_index];
            pUICommand[fetched]->AddRef();
            ++fetched;
            ++m_index;
        }
        if (pceltFetched) *pceltFetched = fetched;
        return fetched == celt ? S_OK : S_FALSE;
    }

    IFACEMETHODIMP Skip(ULONG celt) override
    {
        m_index = (m_index + celt <= m_commands.size()) ? (m_index + celt) : m_commands.size();
        return S_OK;
    }

    IFACEMETHODIMP Reset() override
    {
        m_index = 0;
        return S_OK;
    }

    IFACEMETHODIMP Clone(IEnumExplorerCommand** ppenum) override
    {
        if (!ppenum) return E_POINTER;
        std::vector<IExplorerCommand*> copy;
        copy.reserve(m_commands.size());
        for (auto* cmd : m_commands)
        {
            if (cmd) cmd->AddRef();
            copy.push_back(cmd);
        }
        auto* cloned = new PinDockCommandEnumerator(std::move(copy));
        cloned->m_index = m_index;
        *ppenum = cloned;
        return S_OK;
    }

private:
    std::atomic<long> m_refCount{ 1 };
    std::vector<IExplorerCommand*> m_commands;
    size_t m_index{ 0 };
};

// 顶层菜单 1：上下文感知背景菜单（绑定到 Directory\Background 单个 Verb，避免 Win11 套娃分组）：
// - 桌面空白处：显示「PinDock 桌面整理」级联菜单
// - 普通文件夹空白处：显示「添加到 PinDock」直接添加当前目录
class PinDockDesktopMenuCommand final : public IExplorerCommand, public IObjectWithSite
{
public:
    PinDockDesktopMenuCommand() { g_dllRefCount.fetch_add(1); }
    ~PinDockDesktopMenuCommand()
    {
        if (m_site) m_site->Release();
        g_dllRefCount.fetch_sub(1);
    }

    IFACEMETHODIMP QueryInterface(REFIID riid, void** ppv) override
    {
        if (!ppv) return E_POINTER;
        if (riid == IID_IUnknown || riid == IID_IExplorerCommand)
        {
            *ppv = static_cast<IExplorerCommand*>(this);
            AddRef();
            return S_OK;
        }
        if (riid == IID_IObjectWithSite)
        {
            *ppv = static_cast<IObjectWithSite*>(this);
            AddRef();
            return S_OK;
        }
        *ppv = nullptr;
        return E_NOINTERFACE;
    }

    IFACEMETHODIMP_(ULONG) AddRef() override { return static_cast<ULONG>(m_refCount.fetch_add(1) + 1); }
    IFACEMETHODIMP_(ULONG) Release() override
    {
        long count = m_refCount.fetch_sub(1) - 1;
        if (count == 0) delete this;
        return static_cast<ULONG>(count);
    }

    IFACEMETHODIMP SetSite(IUnknown* pUnkSite) override
    {
        if (m_site) m_site->Release();
        m_site = pUnkSite;
        if (m_site) m_site->AddRef();
        return S_OK;
    }

    IFACEMETHODIMP GetSite(REFIID riid, void** ppvSite) override
    {
        if (!ppvSite) return E_POINTER;
        *ppvSite = nullptr;
        return m_site ? m_site->QueryInterface(riid, ppvSite) : E_FAIL;
    }

    IFACEMETHODIMP GetTitle(IShellItemArray* psiItemArray, LPWSTR* ppszName) override
    {
        bool zh = IsChineseUi();
        if (IsRegularFolderBackground(psiItemArray))
            return AllocCoTaskString(zh ? L"\u6dfb\u52a0\u5230 PinDock" : L"Add to PinDock", ppszName);
        return AllocCoTaskString(zh ? L"PinDock \u684c\u9762\u6574\u7406" : L"PinDock Desktop", ppszName);
    }

    IFACEMETHODIMP GetIcon(IShellItemArray*, LPWSTR* ppszIcon) override
    {
        std::wstring icon = GetPinDockMenuIconSpec();
        return icon.empty() ? E_NOTIMPL : AllocCoTaskString(icon, ppszIcon);
    }

    IFACEMETHODIMP GetToolTip(IShellItemArray*, LPWSTR* ppszInfotip) override
    {
        if (ppszInfotip) *ppszInfotip = nullptr;
        return E_NOTIMPL;
    }

    IFACEMETHODIMP GetCanonicalName(GUID* pguidCommandName) override
    {
        if (!pguidCommandName) return E_POINTER;
        *pguidCommandName = CLSID_PinDockDesktopMenu;
        return S_OK;
    }

    IFACEMETHODIMP GetState(IShellItemArray*, BOOL, EXPCMDSTATE* pCmdState) override
    {
        if (!pCmdState) return E_POINTER;
        *pCmdState = ECS_ENABLED;
        return S_OK;
    }

    IFACEMETHODIMP Invoke(IShellItemArray* psiItemArray, IBindCtx*) override
    {
        if (!IsRegularFolderBackground(psiItemArray))
            return S_OK;

        std::wstring folder = ResolveBackgroundPath(psiItemArray);
        if (folder.empty())
            return S_OK;
        return LaunchPinDockWithArgs(L"--add \"" + folder + L" \"");
    }

    IFACEMETHODIMP GetFlags(EXPCMDFLAGS* pFlags) override
    {
        if (!pFlags) return E_POINTER;
        *pFlags = IsRegularFolderBackground(nullptr) ? ECF_DEFAULT : ECF_HASSUBCOMMANDS;
        return S_OK;
    }

    IFACEMETHODIMP EnumSubCommands(IEnumExplorerCommand** ppEnum) override
    {
        if (!ppEnum) return E_POINTER;
        if (IsRegularFolderBackground(nullptr))
        {
            *ppEnum = nullptr;
            return E_NOTIMPL;
        }
        bool zh = IsChineseUi();
        std::vector<IExplorerCommand*> subs = {
            new PinDockActionSubCommand(zh ? L"\u4e00\u952e\u6574\u7406\u684c\u9762\u2026" : L"One-Click Organize Desktop...", L"--desktop-organize"),
            new PinDockActionSubCommand(zh ? L"\u5fae\u7f29\u6587\u4ef6\u5939\u9760\u53f3\u6392\u5217" : L"Align Mini Folders to Right", L"--desktop-anchor-right"),
            new PinDockActionSubCommand(zh ? L"\u5fae\u7f29\u6587\u4ef6\u5939\u9876\u90e8\u5c45\u4e2d\u6392\u5217" : L"Align Mini Folders to Top Center", L"--desktop-anchor-top"),
            new PinDockActionSubCommand(zh ? L"\u5fae\u7f29\u6587\u4ef6\u5939\u9760\u5de6\u6392\u5217" : L"Align Mini Folders to Left", L"--desktop-anchor-left"),
            new PinDockActionSubCommand(zh ? L"\u5f00\u542f / \u5173\u95ed\u684c\u9762\u6a21\u5f0f" : L"Toggle Desktop Mode", L"--desktop-toggle"),
            new PinDockActionSubCommand(zh ? L"\u65b0\u5efa\u6587\u4ef6\u5939\u6620\u5c04\u76d2\u5b50\u2026" : L"New Folder Portal Box...", L"--desktop-add-folder"),
            new PinDockActionSubCommand(zh ? L"\u65b0\u5efa\u6536\u85cf\u76d2\u5b50\u2026" : L"New Collection Box...", L"--desktop-add-collection"),
            new PinDockActionSubCommand(zh ? L"\u7ba1\u7406\u684c\u9762\u76d2\u5b50\u4e0e\u8bbe\u7f6e\u2026" : L"Manage Desktop Boxes & Settings...", L"--desktop-settings")
        };
        *ppEnum = new PinDockCommandEnumerator(std::move(subs));
        return S_OK;
    }

private:
    std::wstring ResolveBackgroundPath(IShellItemArray* psiItemArray)
    {
        std::wstring path = TryGetSingleItemPath(psiItemArray);
        if (path.empty())
            path = TryGetBackgroundFolderPathFromSite(m_site);
        return path;
    }

    bool IsRegularFolderBackground(IShellItemArray* psiItemArray)
    {
        std::wstring path = ResolveBackgroundPath(psiItemArray);
        return !path.empty() && !IsDesktopPath(path);
    }

    std::atomic<long> m_refCount{ 1 };
    IUnknown* m_site{ nullptr };
};

// 顶层菜单 2：添加到 PinDock（绑定到文件、文件夹、文件夹背景、驱动器）
class PinDockAddItemCommand final : public IExplorerCommand, public IObjectWithSite
{
public:
    PinDockAddItemCommand() { g_dllRefCount.fetch_add(1); }
    ~PinDockAddItemCommand()
    {
        if (m_site) m_site->Release();
        g_dllRefCount.fetch_sub(1);
    }

    IFACEMETHODIMP QueryInterface(REFIID riid, void** ppv) override
    {
        if (!ppv) return E_POINTER;
        if (riid == IID_IUnknown || riid == IID_IExplorerCommand)
        {
            *ppv = static_cast<IExplorerCommand*>(this);
            AddRef();
            return S_OK;
        }
        if (riid == IID_IObjectWithSite)
        {
            *ppv = static_cast<IObjectWithSite*>(this);
            AddRef();
            return S_OK;
        }
        *ppv = nullptr;
        return E_NOINTERFACE;
    }

    IFACEMETHODIMP_(ULONG) AddRef() override { return static_cast<ULONG>(m_refCount.fetch_add(1) + 1); }
    IFACEMETHODIMP_(ULONG) Release() override
    {
        long count = m_refCount.fetch_sub(1) - 1;
        if (count == 0) delete this;
        return static_cast<ULONG>(count);
    }

    IFACEMETHODIMP SetSite(IUnknown* pUnkSite) override
    {
        if (m_site) m_site->Release();
        m_site = pUnkSite;
        if (m_site) m_site->AddRef();
        return S_OK;
    }

    IFACEMETHODIMP GetSite(REFIID riid, void** ppvSite) override
    {
        if (!ppvSite) return E_POINTER;
        *ppvSite = nullptr;
        return m_site ? m_site->QueryInterface(riid, ppvSite) : E_FAIL;
    }

    IFACEMETHODIMP GetTitle(IShellItemArray*, LPWSTR* ppszName) override
    {
        return AllocCoTaskString(IsChineseUi() ? L"\u6dfb\u52a0\u5230 PinDock" : L"Add to PinDock", ppszName);
    }

    IFACEMETHODIMP GetIcon(IShellItemArray*, LPWSTR* ppszIcon) override
    {
        std::wstring icon = GetPinDockMenuIconSpec();
        return icon.empty() ? E_NOTIMPL : AllocCoTaskString(icon, ppszIcon);
    }

    IFACEMETHODIMP GetToolTip(IShellItemArray*, LPWSTR* ppszInfotip) override
    {
        if (ppszInfotip) *ppszInfotip = nullptr;
        return E_NOTIMPL;
    }

    IFACEMETHODIMP GetCanonicalName(GUID* pguidCommandName) override
    {
        if (!pguidCommandName) return E_POINTER;
        *pguidCommandName = CLSID_PinDockAddItem;
        return S_OK;
    }

    IFACEMETHODIMP GetState(IShellItemArray* psiItemArray, BOOL, EXPCMDSTATE* pCmdState) override
    {
        if (!pCmdState) return E_POINTER;
        if (IsDesktopBackgroundContext(psiItemArray, m_site))
        {
            *pCmdState = ECS_HIDDEN;
            return S_OK;
        }
        *pCmdState = ECS_ENABLED;
        return S_OK;
    }

    IFACEMETHODIMP Invoke(IShellItemArray* psiItemArray, IBindCtx*) override
    {
        std::wstring args;
        if (psiItemArray)
        {
            DWORD count = 0;
            if (SUCCEEDED(psiItemArray->GetCount(&count)))
            {
                for (DWORD i = 0; i < count; ++i)
                {
                    IShellItem* item = nullptr;
                    if (SUCCEEDED(psiItemArray->GetItemAt(i, &item)) && item)
                    {
                        PWSTR path = nullptr;
                        if (SUCCEEDED(item->GetDisplayName(SIGDN_FILESYSPATH, &path)) && path)
                        {
                            if (!args.empty()) args.push_back(L' ');
                            args += L"--add \"";
                            args += path;
                            args += L" \"";
                            CoTaskMemFree(path);
                        }
                        item->Release();
                    }
                }
            }
        }

        if (args.empty())
        {
            std::wstring bgFolder = TryGetBackgroundFolderPathFromSite(m_site);
            if (!bgFolder.empty())
                args = L"--add \"" + bgFolder + L" \"";
        }

        if (args.empty())
            return S_OK;

        return LaunchPinDockWithArgs(args);
    }

    IFACEMETHODIMP GetFlags(EXPCMDFLAGS* pFlags) override
    {
        if (!pFlags) return E_POINTER;
        *pFlags = ECF_DEFAULT;
        return S_OK;
    }

    IFACEMETHODIMP EnumSubCommands(IEnumExplorerCommand** ppEnum) override
    {
        if (ppEnum) *ppEnum = nullptr;
        return E_NOTIMPL;
    }

private:
    std::atomic<long> m_refCount{ 1 };
    IUnknown* m_site{ nullptr };
};

class PinDockClassFactory final : public IClassFactory
{
public:
    explicit PinDockClassFactory(REFCLSID clsid) : m_clsid(clsid) { g_dllRefCount.fetch_add(1); }
    ~PinDockClassFactory() { g_dllRefCount.fetch_sub(1); }

    IFACEMETHODIMP QueryInterface(REFIID riid, void** ppv) override
    {
        if (!ppv) return E_POINTER;
        if (riid == IID_IUnknown || riid == IID_IClassFactory)
        {
            *ppv = static_cast<IClassFactory*>(this);
            AddRef();
            return S_OK;
        }
        *ppv = nullptr;
        return E_NOINTERFACE;
    }

    IFACEMETHODIMP_(ULONG) AddRef() override { return static_cast<ULONG>(m_refCount.fetch_add(1) + 1); }
    IFACEMETHODIMP_(ULONG) Release() override
    {
        long count = m_refCount.fetch_sub(1) - 1;
        if (count == 0) delete this;
        return static_cast<ULONG>(count);
    }

    IFACEMETHODIMP CreateInstance(IUnknown* pUnkOuter, REFIID riid, void** ppv) override
    {
        if (!ppv) return E_POINTER;
        *ppv = nullptr;
        if (pUnkOuter) return CLASS_E_NOAGGREGATION;

        IUnknown* obj = nullptr;
        if (m_clsid == CLSID_PinDockDesktopMenu)
            obj = static_cast<IExplorerCommand*>(new PinDockDesktopMenuCommand());
        else if (m_clsid == CLSID_PinDockAddItem)
            obj = static_cast<IExplorerCommand*>(new PinDockAddItemCommand());
        else
            return CLASS_E_CLASSNOTAVAILABLE;

        HRESULT hr = obj->QueryInterface(riid, ppv);
        obj->Release();
        return hr;
    }

    IFACEMETHODIMP LockServer(BOOL fLock) override
    {
        if (fLock) g_dllRefCount.fetch_add(1);
        else g_dllRefCount.fetch_sub(1);
        return S_OK;
    }

private:
    std::atomic<long> m_refCount{ 1 };
    CLSID m_clsid;
};

BOOL APIENTRY DllMain(HMODULE hModule, DWORD reason, LPVOID)
{
    if (reason == DLL_PROCESS_ATTACH)
    {
        g_module = hModule;
        DisableThreadLibraryCalls(hModule);
    }
    return TRUE;
}

STDAPI DllCanUnloadNow()
{
    return g_dllRefCount.load() == 0 ? S_OK : S_FALSE;
}

STDAPI DllGetClassObject(REFCLSID rclsid, REFIID riid, void** ppv)
{
    if (!ppv) return E_POINTER;
    *ppv = nullptr;
    if (rclsid != CLSID_PinDockDesktopMenu && rclsid != CLSID_PinDockAddItem)
        return CLASS_E_CLASSNOTAVAILABLE;

    auto* factory = new PinDockClassFactory(rclsid);
    HRESULT hr = factory->QueryInterface(riid, ppv);
    factory->Release();
    return hr;
}
