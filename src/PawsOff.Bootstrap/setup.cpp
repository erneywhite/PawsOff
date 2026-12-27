// Пускач установщика. Распаковывает себя в C:\Program Files\PawsOff.Setup, куда без прав администратора никто
// не пишет, запускает оттуда окно и убирает папку, когда оно закрылось.
// Он же без файлов внутри лежит рядом с программой как Uninstall.exe: копирует туда саму программу и запускает удаление,
// потому что удалить папку, из которой работаешь, нельзя.
#include <windows.h>
#include <compressapi.h>
#include <shellapi.h>
#include <sddl.h>
#include <shlobj.h>
#include <userenv.h>
#include <algorithm>
#include <atomic>
#include <string>
#include <thread>
#include <vector>
#include "payload.h"

using std::wstring;

static bool russian() { return PRIMARYLANGID(GetUserDefaultUILanguage()) == LANG_RUSSIAN; }

static int say(const wchar_t* ru, const wchar_t* en, DWORD code = 0)
{
    wstring text = russian() ? ru : en;
    if (code)
        text += (russian() ? L"\n\nКод " : L"\n\nCode ") + std::to_wstring(code);
    MessageBoxW(nullptr, text.c_str(), L"Pawsoff", MB_ICONWARNING | MB_SETFOREGROUND);
    return 1;
}

static bool supported()
{
    USHORT process, machine;
    if (!IsWow64Process2(GetCurrentProcess(), &process, &machine) || machine != IMAGE_FILE_MACHINE_AMD64)
        return false;
    using Version = LONG(WINAPI*)(OSVERSIONINFOW*);
    auto version = reinterpret_cast<Version>(GetProcAddress(GetModuleHandleW(L"ntdll"), "RtlGetVersion"));
    OSVERSIONINFOW info{ sizeof info };
    return version && version(&info) == 0 && info.dwBuildNumber >= 19041;
}

static wstring known(REFKNOWNFOLDERID id)
{
    PWSTR path = nullptr;
    wstring result = SUCCEEDED(SHGetKnownFolderPath(id, 0, nullptr, &path)) ? path : L"";
    CoTaskMemFree(path);
    return result;
}

// По ссылкам внутрь не заходим: снимаем саму ссылку.
static bool wipe(const wstring& folder)
{
    WIN32_FIND_DATAW found;
    auto search = FindFirstFileW((folder + L"\\*").c_str(), &found);
    if (search != INVALID_HANDLE_VALUE)
    {
        do
        {
            wstring name = found.cFileName, path = folder + L"\\" + name;
            if (name == L"." || name == L"..")
                continue;
            if (!(found.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY))
            {
                SetFileAttributesW(path.c_str(), FILE_ATTRIBUTE_NORMAL);
                DeleteFileW(path.c_str());
            }
            else if (found.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT)
                RemoveDirectoryW(path.c_str());
            else
                wipe(path);
        } while (FindNextFileW(search, &found));
        FindClose(search);
    }
    return RemoveDirectoryW(folder.c_str()) || GetLastError() == ERROR_FILE_NOT_FOUND || GetLastError() == ERROR_PATH_NOT_FOUND;
}

template <class F> static bool parallel(size_t count, F work)
{
    std::atomic<size_t> next = 0;
    std::atomic<DWORD> error = 0;
    std::vector<std::thread> workers;
    for (unsigned i = 0; i < std::clamp(std::thread::hardware_concurrency(), 1u, 8u); i++)
        workers.emplace_back([&] {
            for (size_t n; !error && (n = next++) < count;)
                if (!work(n))
                {
                    auto code = GetLastError();
                    error = code ? code : ERROR_INVALID_DATA;
                }
        });
    for (auto& worker : workers)
        worker.join();
    SetLastError(error);
    return !error;
}

static bool save(const wstring& path, const char* data, uint64_t size)
{
    auto file = CreateFileW(path.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_NEW, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (file == INVALID_HANDLE_VALUE)
        return false;
    DWORD written = 0;
    auto done = WriteFile(file, data, static_cast<DWORD>(size), &written, nullptr) && written == size;
    auto code = GetLastError();
    CloseHandle(file);
    SetLastError(code);
    return done;
}

// Только Windows и администраторы. Из общей папки обычная программа могла бы запустить наше окно, внедриться в него и говорить
// со стражем от имени установщика, а открытым файлом не дать нам её убрать.
static SECURITY_ATTRIBUTES* closed()
{
    static SECURITY_ATTRIBUTES attributes{ sizeof attributes };
    if (!attributes.lpSecurityDescriptor
        && !ConvertStringSecurityDescriptorToSecurityDescriptorW(L"D:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)", SDDL_REVISION_1, &attributes.lpSecurityDescriptor, nullptr))
        return nullptr;
    return &attributes;
}

static bool unpack(const wstring& folder)
{
    auto resource = FindResourceW(nullptr, PayloadName, RT_RCDATA);
    if (!resource)
        return false;
    auto data = static_cast<const char*>(LockResource(LoadResource(nullptr, resource)));
    auto& head = *reinterpret_cast<const PayloadHead*>(data);
    if (head.magic != PayloadMagic)
    {
        SetLastError(ERROR_INVALID_DATA);
        return false;
    }

    auto sizes = reinterpret_cast<const uint32_t UNALIGNED*>(data + sizeof head);
    auto at = data + sizeof head + sizeof(uint32_t) * head.blocks;
    struct Item { wstring path; uint64_t offset, size; };
    std::vector<Item> items;
    if (!closed() || !CreateDirectoryW(folder.c_str(), closed()))
        return false;
    for (uint32_t i = 0; i < head.files; i++)
    {
        FileHead file;
        memcpy(&file, at, sizeof file);
        wstring name(file.chars, L'\0');
        memcpy(name.data(), at + sizeof file, file.chars * sizeof(wchar_t));
        at += sizeof file + file.chars * sizeof(wchar_t);
        for (size_t slash = 0; (slash = name.find(L'\\', slash)) != wstring::npos; slash++)
            CreateDirectoryW((folder + L"\\" + name.substr(0, slash)).c_str(), nullptr);
        items.push_back({ folder + L"\\" + name, file.offset, file.size });
    }

    auto stream = static_cast<char*>(VirtualAlloc(nullptr, head.total, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE));
    if (!stream)
        return false;
    std::vector<const char*> starts;
    for (uint32_t i = 0; i < head.blocks; at += sizes[i++])
        starts.push_back(at);
    return parallel(head.blocks, [&](size_t n) {
            auto size = std::min<uint64_t>(BlockSize, head.total - n * BlockSize);
            DECOMPRESSOR_HANDLE decompressor;
            if (!CreateDecompressor(COMPRESS_ALGORITHM_LZMS, nullptr, &decompressor))
                return false;
            SIZE_T made = 0;
            auto done = Decompress(decompressor, starts[n], sizes[n], stream + n * BlockSize, size, &made) && made == size;
            auto code = GetLastError();
            CloseDecompressor(decompressor);
            SetLastError(code);
            return done;
        })
        && parallel(items.size(), [&](size_t n) { return save(items[n].path, stream + items[n].offset, items[n].size); })
        && VirtualFree(stream, 0, MEM_RELEASE);
}

// Права у копий берутся от закрытой папки. Страж для удаления не нужен, поэтому его не копируем.
static bool copy(const wstring& from, const wstring& to, bool root = true)
{
    if (!CreateDirectoryW(to.c_str(), root ? closed() : nullptr))
        return false;
    WIN32_FIND_DATAW found;
    auto search = FindFirstFileW((from + L"\\*").c_str(), &found);
    if (search == INVALID_HANDLE_VALUE)
        return false;
    bool done = true;
    do
    {
        wstring name = found.cFileName;
        if (name == L"." || name == L".." || (found.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) || (root && !_wcsicmp(name.c_str(), L"Guard")))
            continue;
        done = found.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY ? copy(from + L"\\" + name, to + L"\\" + name, false)
            : CopyFileW((from + L"\\" + name).c_str(), (to + L"\\" + name).c_str(), TRUE);
    } while (done && FindNextFileW(search, &found));
    auto code = GetLastError();
    FindClose(search);
    SetLastError(code);
    return done;
}

// Только переменные самой Windows: через DOTNET_STARTUP_HOOKS из профиля человека в окно с правами администратора
// загрузили бы чужой код.
static wstring environment()
{
    wstring block;
    void* system = nullptr;
    if (CreateEnvironmentBlock(&system, nullptr, FALSE))
    {
        for (auto line = static_cast<const wchar_t*>(system); *line; line += wcslen(line) + 1)
            // Свои ниже: из двух одинаковых сработала бы первая.
            if (_wcsnicmp(line, L"USERPROFILE=", 12) && _wcsnicmp(line, L"LOCALAPPDATA=", 13) && _wcsnicmp(line, L"APPDATA=", 8))
                block.append(line).push_back(L'\0');
        DestroyEnvironmentBlock(system);
    }
    block += L"USERPROFILE=" + known(FOLDERID_Profile) + L'\0';
    block += L"LOCALAPPDATA=" + known(FOLDERID_LocalAppData) + L'\0';
    block += L"APPDATA=" + known(FOLDERID_RoamingAppData) + L'\0';
    block.push_back(L'\0');
    return block;
}

int WINAPI wWinMain(HINSTANCE, HINSTANCE, PWSTR, int)
{
    SetDefaultDllDirectories(LOAD_LIBRARY_SEARCH_SYSTEM32);
    if (!supported())
        return say(L"Нужна 64-битная Windows 10 версии 2004 или новее. На процессорах ARM я пока не работаю.",
            L"I need 64-bit Windows 10 version 2004 or later. ARM processors are not supported yet.");
    auto program = known(FOLDERID_ProgramFiles) + L"\\PawsOff", folder = program + L".Setup";
    const bool removing = !FindResourceW(nullptr, PayloadName, RT_RCDATA);
    if (removing)
    {
        wchar_t self[MAX_PATH];
        auto length = GetModuleFileNameW(nullptr, self, MAX_PATH);
        if (_wcsicmp(wstring(self, length).c_str(), (program + L"\\Uninstall.exe").c_str()))
            return say(L"Удалить Pawsoff можно в параметрах Windows, в списке программ.", L"You can remove Pawsoff in Windows Settings, in the list of apps.");
    }
    // Файл, а не мьютекс: мьютекс с таким именем заранее завела бы любая программа, и установщик не открылся бы никогда.
    auto lock = CreateFileW((folder + L".lock").c_str(), GENERIC_WRITE, 0, closed(), OPEN_ALWAYS, FILE_ATTRIBUTE_NORMAL | FILE_FLAG_DELETE_ON_CLOSE, nullptr);
    if (lock == INVALID_HANDLE_VALUE)
    {
        auto code = GetLastError();
        return code == ERROR_SHARING_VIOLATION ? say(L"Установщик уже открыт.", L"The installer is already open.")
            : say(L"Не удалось начать.", L"Could not start.", code);
    }

    if (!wipe(folder))
        return say(L"Не удалось убрать папку прошлой установки. Перезагрузи компьютер и попробуй снова.",
            L"Could not remove the folder left by the previous setup. Restart the computer and try again.", GetLastError());
    if (!(removing ? copy(program, folder) : unpack(folder)))
    {
        auto code = GetLastError();
        wipe(folder);
        if (code == ERROR_DISK_FULL)
            return say(L"На диске с Windows не хватает места.", L"There is not enough space on the Windows drive.");
        if (removing)
            return say(L"Файлы Pawsoff повреждены. Скачай установщик, поставь программу заново и потом удали.",
                L"Pawsoff files are damaged. Download the installer, install the program again and then remove it.", code);
        return say(L"Не удалось распаковать установщик. Скачай его заново.", L"Could not unpack the installer. Download it again.", code);
    }

    auto exe = folder + L"\\PawsOff.App.exe";
    auto command = L"\"" + exe + (removing ? L"\" --remove" : L"\" --setup");
    auto variables = environment();
    wchar_t windows[MAX_PATH];
    GetSystemDirectoryW(windows, MAX_PATH);
    STARTUPINFOW startup{ sizeof startup };
    PROCESS_INFORMATION process;
    // Рабочая папка не наша: открытую Windows не даст удалить.
    if (!CreateProcessW(exe.c_str(), command.data(), nullptr, nullptr, FALSE, CREATE_UNICODE_ENVIRONMENT, variables.data(), windows, &startup, &process))
    {
        auto code = GetLastError();
        wipe(folder);
        return say(L"Окно не открылось.", L"The window did not open.", code);
    }

    AllowSetForegroundWindow(process.dwProcessId);
    WaitForSingleObject(process.hProcess, INFINITE);
    DWORD result = 1;
    GetExitCodeProcess(process.hProcess, &result);
    // Антивирус держит только что запущенные файлы ещё немного.
    for (int i = 0; i < 20 && !wipe(folder); i++)
        Sleep(250);
    return static_cast<int>(result);
}
