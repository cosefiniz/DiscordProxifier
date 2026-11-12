// Test stand-in for Discord: links against version.dll (so the copy next to it is loaded, like
// Discord does), then reports what it sees into result.txt next to itself:
//   cmd=...            its own command line (shows whether a parent added --proxy-server)
//   versize=...        a real version.dll call works (forwarding)
//   https_proxy=...    what GetEnvironmentVariableW returns (the hook)
//   version_dll=...    which version.dll got loaded
// With --spawn=<exe> [--spawnargs=<args>] it starts that exe the way Discord restarts itself.
#include <windows.h>
#include <string>
#include <cstdio>
#pragma comment(lib, "version.lib")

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
