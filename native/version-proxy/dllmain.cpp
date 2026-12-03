// Discord Proxifier's own version.dll (v4), written from scratch; MIT licence like the app.
//
// Discord loads "version.dll" from its app-x.y.z folder before System32 (DLL search order).
// This DLL, placed there by Discord Proxifier:
//   1. Forwards the 17 real version.dll functions to %SystemRoot%\System32\version.dll
//      (exports.def + stubs), so nothing that uses them notices a difference.
//   2. Reads the proxy from this process's command line (--proxy-server=...) only; no file next to
//      the DLL (such as proxy.ini) is read. Without it the DLL installs no hooks and does nothing else.
//   3. Hooks GetEnvironmentVariableW: when HTTP_PROXY / HTTPS_PROXY are not set, the proxy is
//      returned. Discord's updater (updater.node) only honours these variables; without them it
//      hangs on "Checking for updates". The real environment block is not changed, so programs
//      Discord starts (a browser, for example) don't inherit a proxy setting.
//   4. Hooks CreateProcessW: when Discord restarts itself (Discord, PTB, Canary, Development) the
//      proxy flag is added again (Squirrel's Update.exe gets it as --a=--proxy-server=...), and
//      this DLL copies itself into a new app-* folder after a Discord update.
// Hooks use Microsoft Detours (MIT, ../third_party/detours).

#include <windows.h>
#include <string>
#include <vector>
#include "../third_party/detours/detours.h"

// ---------------------------------------------------------------- forwarding

// Filled at load; the export stubs jump through these (index = position in exports.def).
extern "C" FARPROC real_exports[17] = {};

static const char* const export_names[17] = {
    "GetFileVersionInfoA", "GetFileVersionInfoByHandle", "GetFileVersionInfoExA", "GetFileVersionInfoExW",
    "GetFileVersionInfoSizeA", "GetFileVersionInfoSizeExA", "GetFileVersionInfoSizeExW", "GetFileVersionInfoSizeW",
    "GetFileVersionInfoW", "VerFindFileA", "VerFindFileW", "VerInstallFileA", "VerInstallFileW",
    "VerLanguageNameA", "VerLanguageNameW", "VerQueryValueA", "VerQueryValueW",
};

static void LoadRealVersionDll()
{
    wchar_t path[MAX_PATH];
    UINT n = GetSystemDirectoryW(path, MAX_PATH);
    if (n == 0 || n > MAX_PATH - 14)
        return;
    wcscat_s(path, L"\\version.dll");
    HMODULE real = LoadLibraryW(path);
    if (!real)
        return;
    for (int i = 0; i < 17; i++)
        real_exports[i] = GetProcAddress(real, export_names[i]);
}

#if defined(_M_IX86)
// x86: naked jumps (x64 uses stubs_x64.asm, MSVC has no inline assembly there).
#define STUB(i, name) \
    extern "C" __declspec(naked) void __cdecl stub_##name() { __asm { jmp dword ptr [real_exports + (i) * 4] } }
STUB(0, GetFileVersionInfoA)
STUB(1, GetFileVersionInfoByHandle)
STUB(2, GetFileVersionInfoExA)
STUB(3, GetFileVersionInfoExW)
STUB(4, GetFileVersionInfoSizeA)
STUB(5, GetFileVersionInfoSizeExA)
STUB(6, GetFileVersionInfoSizeExW)
STUB(7, GetFileVersionInfoSizeW)
STUB(8, GetFileVersionInfoW)
STUB(9, VerFindFileA)
STUB(10, VerFindFileW)
STUB(11, VerInstallFileA)
STUB(12, VerInstallFileW)
STUB(13, VerLanguageNameA)
STUB(14, VerLanguageNameW)
STUB(15, VerQueryValueA)
STUB(16, VerQueryValueW)
#endif

// ---------------------------------------------------------------- the proxy

static wchar_t g_self[MAX_PATH];   // this DLL's full path
static std::wstring g_proxy;       // as given, e.g. http://127.0.0.1:42212
static std::wstring g_proxyUrl;    // with a scheme, for HTTP(S)_PROXY

static bool StartsWithI(const std::wstring& s, const wchar_t* prefix)
{
    size_t n = wcslen(prefix);
    return s.size() >= n && _wcsnicmp(s.c_str(), prefix, n) == 0;
}

static bool ContainsI(const std::wstring& s, const wchar_t* part)
{
    std::wstring a = s, b = part;
    for (auto& c : a) c = towlower(c);
    for (auto& c : b) c = towlower(c);
    return a.find(b) != std::wstring::npos;
}

static std::wstring DirOf(const std::wstring& path)
{
    size_t k = path.find_last_of(L"\\/");
    return k == std::wstring::npos ? L"" : path.substr(0, k);
}

static std::wstring NameOf(const std::wstring& path)
{
    size_t k = path.find_last_of(L"\\/");
    return k == std::wstring::npos ? path : path.substr(k + 1);
}

// --proxy-server=<value> from a command line (value may be quoted).
static std::wstring ProxyFromCommandLine(const wchar_t* cmd)
{
    if (!cmd)
        return L"";
    const wchar_t* p = wcsstr(cmd, L"--proxy-server=");
    if (!p)
        return L"";
    p += 15;
    bool quoted = *p == L'"';
    if (quoted)
        p++;
    std::wstring v;
    while (*p && (quoted ? *p != L'"' : (*p != L' ' && *p != L'\t')))
        v += *p++;
    return v;
}

// Only the command line counts. There is deliberately no file-based fallback (the original
// discord-proxy DLL read .\proxy.ini): anything able to write into Discord's folder could
// otherwise redirect Discord through a proxy of its choosing.
static std::wstring FindProxy()
{
    return ProxyFromCommandLine(GetCommandLineW());
}

// ---------------------------------------------------------------- GetEnvironmentVariableW

static DWORD(WINAPI* Real_GetEnvironmentVariableW)(LPCWSTR, LPWSTR, DWORD) = GetEnvironmentVariableW;

static DWORD WINAPI Hook_GetEnvironmentVariableW(LPCWSTR name, LPWSTR buffer, DWORD size)
{
    DWORD r = Real_GetEnvironmentVariableW(name, buffer, size);
    if (r != 0 || !name || (_wcsicmp(name, L"HTTP_PROXY") != 0 && _wcsicmp(name, L"HTTPS_PROXY") != 0))
        return r;
    // Not set in the environment: answer with ours (same contract as the real function).
    DWORD need = (DWORD)g_proxyUrl.size() + 1;
    if (!buffer || size < need)
        return need;
    wcscpy_s(buffer, size, g_proxyUrl.c_str());
    SetLastError(ERROR_SUCCESS);
    return need - 1;
}

// ---------------------------------------------------------------- CreateProcessW

static BOOL(WINAPI* Real_CreateProcessW)(LPCWSTR, LPWSTR, LPSECURITY_ATTRIBUTES, LPSECURITY_ATTRIBUTES, BOOL, DWORD,
                                         LPVOID, LPCWSTR, LPSTARTUPINFOW, LPPROCESS_INFORMATION) = CreateProcessW;

static bool IsDiscordExe(const std::wstring& name)
{
    static const wchar_t* const names[] = { L"Discord.exe", L"DiscordPTB.exe", L"DiscordCanary.exe", L"DiscordDevelopment.exe" };
    for (const wchar_t* n : names)
        if (_wcsicmp(name.c_str(), n) == 0)
            return true;
    return false;
}

// The executable a CreateProcessW call starts.
static std::wstring TargetOf(LPCWSTR app, LPCWSTR cmd)
{
    if (app && *app)
        return app;
    if (!cmd)
        return L"";
    const wchar_t* p = cmd;
    while (*p == L' ' || *p == L'\t')
        p++;
    std::wstring t;
    if (*p == L'"')
    {
        p++;
        while (*p && *p != L'"')
            t += *p++;
    }
    else
        while (*p && *p != L' ' && *p != L'\t')
            t += *p++;
    return t;
}

// After a Discord update the new app-x.y.z folder has no version.dll yet: bring it along.
static void CopySelfTo(const std::wstring& dir)
{
    if (dir.empty() || !StartsWithI(NameOf(dir), L"app-") || _wcsicmp(dir.c_str(), DirOf(g_self).c_str()) == 0)
        return;
    std::wstring target = dir + L"\\version.dll";
    if (GetFileAttributesW(target.c_str()) == INVALID_FILE_ATTRIBUTES)
        CopyFileW(g_self, target.c_str(), TRUE);
}

static BOOL WINAPI Hook_CreateProcessW(LPCWSTR app, LPWSTR cmd, LPSECURITY_ATTRIBUTES pa, LPSECURITY_ATTRIBUTES ta, BOOL inherit,
                                       DWORD flags, LPVOID env, LPCWSTR cwd, LPSTARTUPINFOW si, LPPROCESS_INFORMATION pi)
{
    std::vector<wchar_t> changed;
    std::wstring target = TargetOf(app, cmd);
    std::wstring name = NameOf(target);
    std::wstring line = cmd ? cmd : (app ? L"\"" + std::wstring(app) + L"\"" : L"");
    std::wstring add;
    if (IsDiscordExe(name) && !ContainsI(line, L"--type=") && !ContainsI(line, L"--proxy-server"))
    {
        // Discord restarting itself (not one of Chromium's helper processes).
        add = L" --proxy-server=" + g_proxy;
        CopySelfTo(DirOf(target));
    }
    else if (_wcsicmp(name.c_str(), L"Update.exe") == 0 && ContainsI(line, L"--processStart") && !ContainsI(line, L"--proxy-server"))
    {
        add = L" --a=--proxy-server=" + g_proxy; // Squirrel forwards --a= arguments to the app
    }
    if (!add.empty())
    {
        line += add;
        changed.assign(line.begin(), line.end());
        changed.push_back(0);
        cmd = changed.data();
    }
    return Real_CreateProcessW(app, cmd, pa, ta, inherit, flags, env, cwd, si, pi);
}

// ---------------------------------------------------------------- entry

static bool g_hooked = false;

BOOL APIENTRY DllMain(HMODULE module, DWORD reason, LPVOID reserved)
{
    if (reason == DLL_PROCESS_ATTACH)
    {
        DisableThreadLibraryCalls(module);
        GetModuleFileNameW(module, g_self, MAX_PATH);
        LoadRealVersionDll();
        g_proxy = FindProxy();
        if (g_proxy.empty())
            return TRUE; // not started through Discord Proxifier: behave like the real version.dll
        g_proxyUrl = ContainsI(g_proxy, L"://") ? g_proxy : L"http://" + g_proxy;
        DetourTransactionBegin();
        DetourUpdateThread(GetCurrentThread());
        DetourAttach(&(PVOID&)Real_GetEnvironmentVariableW, Hook_GetEnvironmentVariableW);
        DetourAttach(&(PVOID&)Real_CreateProcessW, Hook_CreateProcessW);
        g_hooked = DetourTransactionCommit() == NO_ERROR;
    }
    else if (reason == DLL_PROCESS_DETACH && g_hooked && reserved == nullptr)
    {
        // Unloaded with FreeLibrary (not at process exit): take the hooks out again.
        DetourTransactionBegin();
        DetourUpdateThread(GetCurrentThread());
        DetourDetach(&(PVOID&)Real_GetEnvironmentVariableW, Hook_GetEnvironmentVariableW);
        DetourDetach(&(PVOID&)Real_CreateProcessW, Hook_CreateProcessW);
        DetourTransactionCommit();
    }
    return TRUE;
}
