# Builds Discord Proxifier's version.dll (x86 and x64) from source with the MSVC tools of
# Visual Studio 2022 (or Build Tools): static CRT, so it needs no Visual C++ runtime.
#   native/version-proxy/out/x64/version.dll
#   native/version-proxy/out/x86/version.dll
# -Dist: also copy both into dist/ and write dist/DllVer (the version the app installs).
# -RegLog: test build that logs system-proxy registry reads to %TEMP%\dp-version-reg.log (never ship it).
param([switch]$Dist, [string]$Version = 'dp-1.0.2', [switch]$RegLog)
$ErrorActionPreference = 'Stop'
$here = $PSScriptRoot
$root = Split-Path (Split-Path $here -Parent) -Parent
$detours = Join-Path $root 'native\third_party\detours'

$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
$vs = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (-not $vs) { throw 'Visual Studio C++ tools (MSVC v143) not found' }
$vcvars = Join-Path $vs 'VC\Auxiliary\Build\vcvarsall.bat'
$env:PATH = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer;$env:PATH" # vcvarsall calls vswhere

$detoursSrc = 'detours.cpp', 'modules.cpp', 'disasm.cpp', 'disolx86.cpp', 'disolx64.cpp', 'disolia64.cpp', 'disolarm.cpp', 'disolarm64.cpp' |
    ForEach-Object { '"' + (Join-Path $detours $_) + '"' }

foreach ($arch in 'x64', 'x86') {
    $obj = Join-Path $here "obj\$arch"
    $out = Join-Path $here "out\$arch"
    Remove-Item $obj -Recurse -Force -ErrorAction SilentlyContinue
    New-Item -ItemType Directory $obj, $out -Force | Out-Null
    # No /Zi or /DEBUG: no PDB path (or any build-machine path) is written into the DLL.
    # /Brepro: deterministic output (no link timestamp), so the same source gives the same bytes.
    $cl = "cl /nologo /c /O2 /MT /GS /Gy /W3 /Brepro /EHsc /std:c++17 /DUNICODE /D_UNICODE /DWIN32_LEAN_AND_MEAN /D_WIN32_WINNT=0x0601 $(if ($RegLog) { '/DDP_REGLOG ' })" +
          "/I`"$detours`" /Fo`"$obj\\`" `"$here\dllmain.cpp`" " + ($detoursSrc -join ' ')
    $rc = "rc /nologo /fo `"$obj\version.res`" `"$here\version.rc`""
    $asm = if ($arch -eq 'x64') { "ml64 /nologo /c /Fo`"$obj\stubs_x64.obj`" `"$here\stubs_x64.asm`"" } else { 'cd .' }
    $link = "link /nologo /DLL /Brepro /OPT:REF /OPT:ICF /DEF:`"$here\exports.def`" /OUT:`"$out\version.dll`" `"$obj\*.obj`" `"$obj\version.res`" kernel32.lib advapi32.lib"
    $cmd = "`"$vcvars`" $(if ($arch -eq 'x64') { 'x64' } else { 'x64_x86' }) >nul && $cl && $rc && $asm && $link"
    cmd /c "$cmd 2>&1"
    if ($LASTEXITCODE -ne 0) { throw "build failed for $arch" }
    "built $arch -> $out\version.dll ($((Get-Item "$out\version.dll").Length) bytes)"
}
Remove-Item (Join-Path $here 'obj') -Recurse -Force -ErrorAction SilentlyContinue

if ($Dist -and $RegLog) { throw '-RegLog builds are for testing only; not copied into dist' }
if ($Dist) {
    foreach ($arch in 'x64', 'x86') {
        Copy-Item (Join-Path $here "out\$arch\version.dll") (Join-Path $root "dist\$arch\version.dll") -Force
    }
    [IO.File]::WriteAllText((Join-Path $root 'dist\DllVer'), $Version)
    "dist/x64, dist/x86 and dist/DllVer ($Version) updated; run tools/update-manifest.ps1 when releasing"
}
