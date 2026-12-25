// Пункт «Убрать в сейф» для нового меню Windows 11: туда пускают только команды из пакета приложения.
// Живёт в отдельном dllhost, а не в самом Проводнике. Ничего не переносит: отдаёт список файлов окну Pawsoff,
// и оно спрашивает человека. Надпись и значок берёт из ветки реестра старого меню (SafeMenu.cs):
// нет ветки, значит нет сейфа, и пункт скрыт.
#include <windows.h>
#include <shobjidl.h>
#include <shlwapi.h>
#include <new>
#include <string>

#pragma comment(lib, "shlwapi")
#pragma comment(lib, "ole32")
#pragma comment(lib, "user32")
#pragma comment(lib, "advapi32")

// {5B8F3C52-0B0E-4A53-8C5B-7D0E9B1F6A34}, тот же номер в AppxManifest.xml.
static const CLSID Id = { 0x5b8f3c52, 0x0b0e, 0x4a53, { 0x8c, 0x5b, 0x7d, 0x0e, 0x9b, 0x1f, 0x6a, 0x34 } };
static const wchar_t Verb[] = L"Software\\Classes\\AllFilesystemObjects\\shell\\PawsOff.Safe";
static const wchar_t WindowName[] = L"PawsOff.OpenRequest";
static const size_t MostBytes = 8 << 20;
static long alive = 0;

static HRESULT Setting(const wchar_t* name, LPWSTR* text)
{
    *text = nullptr;
    wchar_t value[1024];
    DWORD size = sizeof value;
    if (RegGetValueW(HKEY_CURRENT_USER, Verb, name, RRF_RT_REG_SZ, nullptr, value, &size) != ERROR_SUCCESS)
        return E_NOTIMPL;
    return SHStrDupW(value, text);
}

static HRESULT Send(const std::wstring& files)
{
    HWND window = FindWindowW(nullptr, WindowName);
    size_t bytes = files.size() * sizeof(wchar_t);
    if (!window || !bytes || bytes > MostBytes)
        return E_FAIL;
    DWORD pid = 0;
    GetWindowThreadProcessId(window, &pid);
    AllowSetForegroundWindow(pid);
    COPYDATASTRUCT data = { RegisterWindowMessageW(WindowName), static_cast<DWORD>(bytes), const_cast<wchar_t*>(files.data()) };
    DWORD_PTR taken = 0;
    return SendMessageTimeoutW(window, WM_COPYDATA, 0, reinterpret_cast<LPARAM>(&data), SMTO_ABORTIFHUNG, 5000, &taken) && taken ? S_OK : E_FAIL;
}

class Command final : public IExplorerCommand
{
    long refs = 1;

public:
    Command() { InterlockedIncrement(&alive); }
    ~Command() { InterlockedDecrement(&alive); }

    IFACEMETHODIMP QueryInterface(REFIID wanted, void** made) override
    {
        static const QITAB table[] = { QITABENT(Command, IExplorerCommand), { 0 } };
        return QISearch(this, table, wanted, made);
    }
    IFACEMETHODIMP_(ULONG) AddRef() override { return InterlockedIncrement(&refs); }
    IFACEMETHODIMP_(ULONG) Release() override
    {
        long left = InterlockedDecrement(&refs);
        if (!left)
            delete this;
        return left;
    }

    IFACEMETHODIMP GetTitle(IShellItemArray*, LPWSTR* text) override { return Setting(L"MUIVerb", text); }
    IFACEMETHODIMP GetIcon(IShellItemArray*, LPWSTR* icon) override { return Setting(L"Icon", icon); }
    IFACEMETHODIMP GetToolTip(IShellItemArray*, LPWSTR* text) override { *text = nullptr; return E_NOTIMPL; }
    IFACEMETHODIMP GetCanonicalName(GUID* name) override { *name = Id; return S_OK; }
    IFACEMETHODIMP GetFlags(EXPCMDFLAGS* flags) override { *flags = ECF_DEFAULT; return S_OK; }
    IFACEMETHODIMP EnumSubCommands(IEnumExplorerCommand** list) override { *list = nullptr; return E_NOTIMPL; }
    IFACEMETHODIMP GetState(IShellItemArray*, BOOL, EXPCMDSTATE* state) override
    {
        *state = RegGetValueW(HKEY_CURRENT_USER, Verb, L"MUIVerb", RRF_RT_REG_SZ, nullptr, nullptr, nullptr) == ERROR_SUCCESS ? ECS_ENABLED : ECS_HIDDEN;
        return S_OK;
    }

    IFACEMETHODIMP Invoke(IShellItemArray* items, IBindCtx*) override
    {
        DWORD count = 0;
        if (!items || FAILED(items->GetCount(&count)))
            return E_INVALIDARG;
        try
        {
            std::wstring files;
            for (DWORD i = 0; i < count; i++)
            {
                IShellItem* item = nullptr;
                LPWSTR path = nullptr;
                if (SUCCEEDED(items->GetItemAt(i, &item)))
                {
                    // У вещей без места на диске (телефон, «Этот компьютер») пути нет, их пропускаем.
                    if (SUCCEEDED(item->GetDisplayName(SIGDN_FILESYSPATH, &path)))
                    {
                        if (!files.empty())
                            files += L'\0';
                        files += path;
                        CoTaskMemFree(path);
                    }
                    item->Release();
                }
            }
            return Send(files);
        }
        catch (const std::bad_alloc&)
        {
            return E_OUTOFMEMORY;
        }
    }
};

class Factory final : public IClassFactory
{
public:
    IFACEMETHODIMP QueryInterface(REFIID wanted, void** made) override
    {
        static const QITAB table[] = { QITABENT(Factory, IClassFactory), { 0 } };
        return QISearch(this, table, wanted, made);
    }
    // Одна на всю библиотеку, лежит в статической памяти.
    IFACEMETHODIMP_(ULONG) AddRef() override { return 2; }
    IFACEMETHODIMP_(ULONG) Release() override { return 1; }
    IFACEMETHODIMP CreateInstance(IUnknown* outer, REFIID wanted, void** made) override
    {
        *made = nullptr;
        if (outer)
            return CLASS_E_NOAGGREGATION;
        Command* command = new (std::nothrow) Command();
        if (!command)
            return E_OUTOFMEMORY;
        HRESULT result = command->QueryInterface(wanted, made);
        command->Release();
        return result;
    }
    IFACEMETHODIMP LockServer(BOOL on) override
    {
        on ? InterlockedIncrement(&alive) : InterlockedDecrement(&alive);
        return S_OK;
    }
};

STDAPI DllGetClassObject(REFCLSID id, REFIID wanted, void** made)
{
    static Factory factory;
    *made = nullptr;
    return id == Id ? factory.QueryInterface(wanted, made) : CLASS_E_CLASSNOTAVAILABLE;
}

STDAPI DllCanUnloadNow() { return alive ? S_FALSE : S_OK; }
