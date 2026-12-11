// Test stand-in for Discord: links against version.dll (so the copy next to it is loaded, like
// Discord does), then reports what it sees into result.txt next to itself:
//   cmd=...            its own command line (shows whether a parent added --proxy-server)
//   versize=...        a real version.dll call works (forwarding)
//   https_proxy=...    what GetEnvironmentVariableW returns (the hook)
//   reg_enable=... reg_server=...      the system proxy as RegGetValueW reports it (Discord 1.0.9273+)
//   regq_enable=... regq_server=...    the same through RegOpenKeyExW + RegQueryValueExW
//   version_dll=...    which version.dll got loaded
// With --spawn=<exe> [--spawnargs=<args>] it starts that exe the way Discord restarts itself.
#include <windows.h>
#include <string>
#include <cstdio>
#pragma comment(lib, "version.lib")
#pragma comment(lib, "advapi32.lib")

static const wchar_t kIS[] = L"Software\\Microsoft\\Windows\\CurrentVersion\\Internet Settings";

static std::wstring After(const std::wstring& s, const wchar_t* key)
{
    size_t k = s.find(key);
    if (k == std::wstring::npos)
        return L"";
    k += wcslen(key);
    std::wstring v;
    bool q = k < s.size() && s[k] == L'"';
    if (q)
        k++;
    while (k < s.size() && (q ? s[k] != L'"' : s[k] != L' '))
        v += s[k++];
    return v;
}

int wmain()
{
    std::wstring cmd = GetCommandLineW();
    wchar_t exe[MAX_PATH];
    GetModuleFileNameW(nullptr, exe, MAX_PATH);
    std::wstring dir = exe;
    dir = dir.substr(0, dir.find_last_of(L'\\'));
    FILE* f = nullptr;
    _wfopen_s(&f, (dir + L"\\result.txt").c_str(), L"w, ccs=UTF-8");
    if (!f)
        return 1;
    fwprintf(f, L"cmd=%s\n", cmd.c_str());
    DWORD h = 0;
    fwprintf(f, L"versize=%lu\n", GetFileVersionInfoSizeW(L"C:\\Windows\\System32\\kernel32.dll", &h));
    wchar_t buf[512] = {};
    DWORD n = GetEnvironmentVariableW(L"HTTPS_PROXY", buf, 512);
    fwprintf(f, L"https_proxy=%s\n", n ? buf : L"(none)");
    DWORD en = 0, cb = sizeof en;
    LSTATUS r1 = RegGetValueW(HKEY_CURRENT_USER, kIS, L"ProxyEnable", RRF_RT_REG_DWORD, nullptr, &en, &cb);
    fwprintf(f, L"reg_enable=%s\n", r1 == ERROR_SUCCESS ? (en ? L"1" : L"0") : L"(none)");
    wchar_t srv[256] = {};
    cb = sizeof srv;
    LSTATUS r2 = RegGetValueW(HKEY_CURRENT_USER, kIS, L"ProxyServer", RRF_RT_REG_SZ, nullptr, srv, &cb);
    fwprintf(f, L"reg_server=%s\n", r2 == ERROR_SUCCESS ? srv : L"(none)");
    HKEY k = nullptr;
    if (RegOpenKeyExW(HKEY_CURRENT_USER, kIS, 0, KEY_READ, &k) == ERROR_SUCCESS)
    {
        DWORD t = 0, v = 0;
        cb = sizeof v;
        LSTATUS q1 = RegQueryValueExW(k, L"ProxyEnable", nullptr, &t, (LPBYTE)&v, &cb);
        fwprintf(f, L"regq_enable=%s\n", q1 == ERROR_SUCCESS ? (v ? L"1" : L"0") : L"(none)");
        wchar_t s2[256] = {};
        cb = 0;
        LSTATUS q2 = RegQueryValueExW(k, L"ProxyServer", nullptr, &t, nullptr, &cb); // size query first
        DWORD need = cb;
        cb = sizeof s2;
        if (q2 == ERROR_SUCCESS)
            q2 = RegQueryValueExW(k, L"ProxyServer", nullptr, &t, (LPBYTE)s2, &cb);
        fwprintf(f, L"regq_server=%s\n", q2 == ERROR_SUCCESS && need == cb ? s2 : L"(none)");
        RegCloseKey(k);
    }
    HMODULE m = GetModuleHandleW(L"version.dll");
    buf[0] = 0;
    if (m)
        GetModuleFileNameW(m, buf, 512);
    fwprintf(f, L"version_dll=%s\n", buf);
    std::wstring spawn = After(cmd, L"--spawn=");
    if (!spawn.empty())
    {
        std::wstring line = L"\"" + spawn + L"\" " + After(cmd, L"--spawnargs=");
        STARTUPINFOW si = { sizeof(si) };
        PROCESS_INFORMATION pi = {};
        BOOL ok = CreateProcessW(nullptr, &line[0], nullptr, nullptr, FALSE, 0, nullptr, nullptr, &si, &pi);
        fwprintf(f, L"spawned=%d\n", ok);
        if (ok)
        {
            WaitForSingleObject(pi.hProcess, 10000);
            CloseHandle(pi.hProcess);
            CloseHandle(pi.hThread);
        }
    }
    fclose(f);
    return 0;
}
