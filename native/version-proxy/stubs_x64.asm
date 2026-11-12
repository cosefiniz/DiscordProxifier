; x64 export stubs: jump to the real version.dll function (real_exports is filled in DllMain).
EXTERN real_exports:QWORD

.code
stub_GetFileVersionInfoA PROC
    jmp qword ptr [real_exports + 0]
stub_GetFileVersionInfoA ENDP

stub_GetFileVersionInfoByHandle PROC
    jmp qword ptr [real_exports + 8]
stub_GetFileVersionInfoByHandle ENDP

stub_GetFileVersionInfoExA PROC
    jmp qword ptr [real_exports + 16]
stub_GetFileVersionInfoExA ENDP

stub_GetFileVersionInfoExW PROC
    jmp qword ptr [real_exports + 24]
stub_GetFileVersionInfoExW ENDP

stub_GetFileVersionInfoSizeA PROC
    jmp qword ptr [real_exports + 32]
stub_GetFileVersionInfoSizeA ENDP

stub_GetFileVersionInfoSizeExA PROC
    jmp qword ptr [real_exports + 40]
stub_GetFileVersionInfoSizeExA ENDP

stub_GetFileVersionInfoSizeExW PROC
    jmp qword ptr [real_exports + 48]
stub_GetFileVersionInfoSizeExW ENDP

stub_GetFileVersionInfoSizeW PROC
    jmp qword ptr [real_exports + 56]
stub_GetFileVersionInfoSizeW ENDP

stub_GetFileVersionInfoW PROC
    jmp qword ptr [real_exports + 64]
stub_GetFileVersionInfoW ENDP

stub_VerFindFileA PROC
    jmp qword ptr [real_exports + 72]
stub_VerFindFileA ENDP

stub_VerFindFileW PROC
    jmp qword ptr [real_exports + 80]
stub_VerFindFileW ENDP

stub_VerInstallFileA PROC
    jmp qword ptr [real_exports + 88]
stub_VerInstallFileA ENDP

stub_VerInstallFileW PROC
    jmp qword ptr [real_exports + 96]
stub_VerInstallFileW ENDP

stub_VerLanguageNameA PROC
    jmp qword ptr [real_exports + 104]
stub_VerLanguageNameA ENDP

stub_VerLanguageNameW PROC
    jmp qword ptr [real_exports + 112]
stub_VerLanguageNameW ENDP

stub_VerQueryValueA PROC
    jmp qword ptr [real_exports + 120]
stub_VerQueryValueA ENDP

stub_VerQueryValueW PROC
    jmp qword ptr [real_exports + 128]
stub_VerQueryValueW ENDP

END
