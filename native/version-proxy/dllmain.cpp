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
//   3b. Hooks the registry reads of the Windows system proxy (Internet Settings: ProxyEnable,
//      ProxyServer) and answers them with the proxy. Discord 1.0.9273+ (December 2026) reads only
//      that, not HTTP(S)_PROXY. Only this process sees the answer; the registry is not changed.
//   4. Hooks CreateProcessW: when Discord restarts itself (Discord, PTB, Canary, Development) the
//      proxy flag is added again (Squirrel's Update.exe gets it as --a=--proxy-server=...), and
//      this DLL copies itself into a new app-* folder after a Discord update.
// Hooks use Microsoft Detours (MIT, ../third_party/detours).

#include <windows.h>
#include <cstdarg>
#include <cstdio>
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

// ---------------------------------------------------------------- system proxy (Internet Settings)
//
// Since Discord 1.0.9273 (December 2026) the updater ignores HTTP(S)_PROXY and reads only the
// Windows system proxy: HKCU\Software\Microsoft\Windows\CurrentVersion\Internet Settings
// (ProxyEnable / ProxyServer). Inside this process those reads are answered with our proxy;
// the real registry is not touched, so other programs (browsers) don't see it.

static const wchar_t kInternetSettings[] = L"Software\\Microsoft\\Windows\\CurrentVersion\\Internet Settings";
static std::wstring g_proxyHostPort;   // 127.0.0.1:42212 (IE "ProxyServer" form, no scheme)
static SRWLOCK g_keysLock = SRWLOCK_INIT;
static std::vector<HKEY> g_keys;       // open handles to the Internet Settings key

#ifdef DP_REGLOG
// Test builds only: logs what the process asks about the system proxy.
static void RegLog(const wchar_t* fmt, ...)
{
    wchar_t path[MAX_PATH];
    if (!GetTempPathW(MAX_PATH, path))
        return;
    wcscat_s(path, L"dp-version-reg.log");
    wchar_t line[1024];
    va_list ap;
    va_start(ap, fmt);
    _vsnwprintf_s(line, _TRUNCATE, fmt, ap);
    va_end(ap);
    FILE* f = nullptr;
    if (_wfopen_s(&f, path, L"a, ccs=UTF-8") == 0 && f)
    {
        fwprintf(f, L"[%lu] %s\n", GetCurrentProcessId(), line);
        fclose(f);
    }
}
#define REGLOG(...) RegLog(__VA_ARGS__)
#else
#define REGLOG(...) ((void)0)
#endif

static bool IsInternetSettingsPath(LPCWSTR sub)
{
    if (!sub)
        return false;
    size_t n = wcslen(kInternetSettings);
    if (_wcsnicmp(sub, kInternetSettings, n) != 0)
        return false;
    return sub[n] == 0 || (sub[n] == L'\\' && sub[n + 1] == 0);
}

static bool IsTrackedKey(HKEY k)
{
    AcquireSRWLockShared(&g_keysLock);
    bool found = false;
    for (HKEY h : g_keys)
        if (h == k)
        {
            found = true;
            break;
        }
    ReleaseSRWLockShared(&g_keysLock);
    return found;
}

// The value we answer for a name under Internet Settings; false = leave it to the registry.
// AutoConfigURL / AutoDetect are reported as absent so no PAC script overrides the proxy.
static bool FakeValue(LPCWSTR name, DWORD& type, std::vector<BYTE>& data, bool& absent)
{
    absent = false;
    if (!name)
        return false;
    if (_wcsicmp(name, L"ProxyEnable") == 0)
    {
        DWORD one = 1;
        type = REG_DWORD;
        data.assign((BYTE*)&one, (BYTE*)&one + sizeof one);
        return true;
    }
    if (_wcsicmp(name, L"ProxyServer") == 0)
    {
        type = REG_SZ;
        const BYTE* p = (const BYTE*)g_proxyHostPort.c_str();
        data.assign(p, p + (g_proxyHostPort.size() + 1) * sizeof(wchar_t));
        return true;
    }
    if (_wcsicmp(name, L"AutoConfigURL") == 0 || _wcsicmp(name, L"AutoDetect") == 0)
    {
        absent = true;
        return true;
    }
    return false;
}

// Copies a fake value following the registry contract (size query / ERROR_MORE_DATA).
static LSTATUS PutValue(DWORD type, const std::vector<BYTE>& data, LPDWORD outType, PVOID out, LPDWORD cb)
{
    if (outType)
        *outType = type;
    DWORD need = (DWORD)data.size();
    if (!out)
    {
        if (cb)
            *cb = need;
        return ERROR_SUCCESS;
    }
    if (!cb)
        return ERROR_INVALID_PARAMETER;
    if (*cb < need)
    {
        *cb = need;
        return ERROR_MORE_DATA;
    }
    memcpy(out, data.data(), need);
    *cb = need;
    return ERROR_SUCCESS;
}

static LSTATUS(WINAPI* Real_RegOpenKeyExW)(HKEY, LPCWSTR, DWORD, REGSAM, PHKEY) = RegOpenKeyExW;
static LSTATUS(WINAPI* Real_RegCloseKey)(HKEY) = RegCloseKey;
static LSTATUS(WINAPI* Real_RegGetValueW)(HKEY, LPCWSTR, LPCWSTR, DWORD, LPDWORD, PVOID, LPDWORD) = RegGetValueW;
static LSTATUS(WINAPI* Real_RegQueryValueExW)(HKEY, LPCWSTR, LPDWORD, LPDWORD, LPBYTE, LPDWORD) = RegQueryValueExW;

static LSTATUS WINAPI Hook_RegOpenKeyExW(HKEY key, LPCWSTR sub, DWORD options, REGSAM sam, PHKEY result)
{
    LSTATUS r = Real_RegOpenKeyExW(key, sub, options, sam, result);
    if (r == ERROR_SUCCESS && result && key == HKEY_CURRENT_USER && IsInternetSettingsPath(sub))
    {
        AcquireSRWLockExclusive(&g_keysLock);
        g_keys.push_back(*result);
        ReleaseSRWLockExclusive(&g_keysLock);
        REGLOG(L"RegOpenKeyExW HKCU\\%s -> %p", sub, *result);
    }
    return r;
}

static LSTATUS WINAPI Hook_RegCloseKey(HKEY key)
{
    AcquireSRWLockExclusive(&g_keysLock);
    for (size_t i = 0; i < g_keys.size(); i++)
        if (g_keys[i] == key)
        {
            g_keys.erase(g_keys.begin() + i);
            break;
        }
    ReleaseSRWLockExclusive(&g_keysLock);
    return Real_RegCloseKey(key);
}

static LSTATUS WINAPI Hook_RegGetValueW(HKEY key, LPCWSTR sub, LPCWSTR value, DWORD flags, LPDWORD type, PVOID data, LPDWORD cb)
{
    bool ours = (sub == nullptr || *sub == 0) ? IsTrackedKey(key) : (key == HKEY_CURRENT_USER && IsInternetSettingsPath(sub));
    DWORD t = 0;
    std::vector<BYTE> v;
    bool absent = false;
    if (ours && FakeValue(value, t, v, absent))
    {
        REGLOG(L"RegGetValueW %s flags=%08lx -> %s", value, flags, absent ? L"absent" : L"answered");
        if (absent)
            return ERROR_FILE_NOT_FOUND;
        DWORD bit = t == REG_DWORD ? RRF_RT_REG_DWORD : RRF_RT_REG_SZ;
        if ((flags & RRF_RT_ANY) != RRF_RT_ANY && (flags & bit) == 0)
            return ERROR_UNSUPPORTED_TYPE;
        return PutValue(t, v, type, data, cb);
    }
    if (ours)
        REGLOG(L"RegGetValueW %s flags=%08lx -> passed through", value ? value : L"(default)", flags);
    return Real_RegGetValueW(key, sub, value, flags, type, data, cb);
}

static LSTATUS WINAPI Hook_RegQueryValueExW(HKEY key, LPCWSTR value, LPDWORD reserved, LPDWORD type, LPBYTE data, LPDWORD cb)
{
    if (IsTrackedKey(key))
    {
        DWORD t = 0;
        std::vector<BYTE> v;
        bool absent = false;
        if (FakeValue(value, t, v, absent))
        {
            REGLOG(L"RegQueryValueExW %s -> %s", value, absent ? L"absent" : L"answered");
            if (absent)
                return ERROR_FILE_NOT_FOUND;
            return PutValue(t, v, type, data, cb);
        }
        REGLOG(L"RegQueryValueExW %s -> passed through", value ? value : L"(default)");
    }
    return Real_RegQueryValueExW(key, value, reserved, type, data, cb);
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
        size_t scheme = g_proxy.find(L"://");
        g_proxyHostPort = scheme == std::wstring::npos ? g_proxy : g_proxy.substr(scheme + 3);
        while (!g_proxyHostPort.empty() && g_proxyHostPort.back() == L'/')
            g_proxyHostPort.pop_back();
        DetourTransactionBegin();
        DetourUpdateThread(GetCurrentThread());
        DetourAttach(&(PVOID&)Real_GetEnvironmentVariableW, Hook_GetEnvironmentVariableW);
        DetourAttach(&(PVOID&)Real_CreateProcessW, Hook_CreateProcessW);
        DetourAttach(&(PVOID&)Real_RegOpenKeyExW, Hook_RegOpenKeyExW);
        DetourAttach(&(PVOID&)Real_RegCloseKey, Hook_RegCloseKey);
        DetourAttach(&(PVOID&)Real_RegGetValueW, Hook_RegGetValueW);
        DetourAttach(&(PVOID&)Real_RegQueryValueExW, Hook_RegQueryValueExW);
        g_hooked = DetourTransactionCommit() == NO_ERROR;
        REGLOG(L"hooks %s, proxy %s", g_hooked ? L"installed" : L"FAILED", g_proxyHostPort.c_str());
    }
    else if (reason == DLL_PROCESS_DETACH && g_hooked && reserved == nullptr)
    {
        // Unloaded with FreeLibrary (not at process exit): take the hooks out again.
        DetourTransactionBegin();
        DetourUpdateThread(GetCurrentThread());
        DetourDetach(&(PVOID&)Real_GetEnvironmentVariableW, Hook_GetEnvironmentVariableW);
        DetourDetach(&(PVOID&)Real_CreateProcessW, Hook_CreateProcessW);
        DetourDetach(&(PVOID&)Real_RegOpenKeyExW, Hook_RegOpenKeyExW);
        DetourDetach(&(PVOID&)Real_RegCloseKey, Hook_RegCloseKey);
        DetourDetach(&(PVOID&)Real_RegGetValueW, Hook_RegGetValueW);
        DetourDetach(&(PVOID&)Real_RegQueryValueExW, Hook_RegQueryValueExW);
        DetourTransactionCommit();
    }
    return TRUE;
}
