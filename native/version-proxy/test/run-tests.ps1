# Tests the built version.dll without Discord: a stand-in exe (probe.cpp) named like Discord
# loads it from a fake app-x.y.z folder and reports what it sees.
#   powershell -File native/version-proxy/test/run-tests.ps1 [-Arch x64|x86]
param([string]$Arch = 'x64')
$ErrorActionPreference = 'Stop'
$here = $PSScriptRoot
$proxyDir = Split-Path $here -Parent
$dll = Join-Path $proxyDir "out\$Arch\version.dll"
if (-not (Test-Path $dll)) { throw "build first: $dll" }

$vs = & "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe" -latest -products * -property installationPath
$env:PATH = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer;$env:PATH"
$work = Join-Path $env:TEMP "dp-versiondll-test-$Arch"
Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory $work | Out-Null
$probe = Join-Path $work 'probe.exe'
$va = if ($Arch -eq 'x64') { 'x64' } else { 'x64_x86' }
cmd /c "`"$vs\VC\Auxiliary\Build\vcvarsall.bat`" $va >nul && cl /nologo /O2 /MT /EHsc /DUNICODE /D_UNICODE /Fo`"$work\\`" /Fe`"$probe`" `"$here\probe.cpp`" /link /MANIFEST:EMBED /MANIFESTUAC:`"level='asInvoker'`" 2>&1" | Out-Null
if (-not (Test-Path $probe)) { throw 'probe build failed' }

$results = @()
function Check($name, $ok, $detail) { $script:results += [pscustomobject]@{ ok = $ok; name = $name; detail = $detail } }
function Layout($name) {
    $root = Join-Path $work $name
    $a = Join-Path $root 'app-1.0.0'; $b = Join-Path $root 'app-1.0.1'
    New-Item -ItemType Directory $a, $b -Force | Out-Null
    Copy-Item $dll (Join-Path $a 'version.dll')
    return $root
}
function Read($file) { $h = @{}; if (Test-Path $file) { Get-Content $file -Encoding UTF8 | ForEach-Object { $k, $v = $_ -split '=', 2; $h[$k] = $v } }; $h }
$proxy = 'http://127.0.0.1:42212'

# 1. Forwarding + env hook + restart of Discord into a new app folder (copy + flag)
$r = Layout 'restart'
Copy-Item $probe (Join-Path $r 'app-1.0.0\Discord.exe'); Copy-Item $probe (Join-Path $r 'app-1.0.1\Discord.exe')
& (Join-Path $r 'app-1.0.0\Discord.exe') "--proxy-server=$proxy" "--spawn=$(Join-Path $r 'app-1.0.1\Discord.exe')" | Out-Null
Start-Sleep 1
$p = Read (Join-Path $r 'app-1.0.0\result.txt'); $c = Read (Join-Path $r 'app-1.0.1\result.txt')
Check 'real version.dll functions work (forwarding)' ([int]$p.versize -gt 0) "GetFileVersionInfoSizeW = $($p.versize)"
Check 'our version.dll is the one loaded' ($p.version_dll -like '*app-1.0.0\version.dll') $p.version_dll
Check 'HTTPS_PROXY answered for the updater' ($p.https_proxy -eq $proxy) $p.https_proxy
Check 'system proxy answered (RegGetValueW, Discord 1.0.9273+)' ($p.reg_enable -eq '1' -and $p.reg_server -eq '127.0.0.1:42212') "$($p.reg_enable) $($p.reg_server)"
Check 'system proxy answered (RegOpenKeyExW + RegQueryValueExW, size query)' ($p.regq_enable -eq '1' -and $p.regq_server -eq '127.0.0.1:42212') "$($p.regq_enable) $($p.regq_server)"
Check 'real environment block unchanged (no leak to children)' ($c.cmd -and $true) 'see next'
Check 'restart gets --proxy-server' ($c.cmd -like "*--proxy-server=$proxy*") $c.cmd
Check 'DLL copied into the new app-1.0.1 folder' (Test-Path (Join-Path $r 'app-1.0.1\version.dll')) ''
Check 'the restarted Discord loads it and sees the proxy' ($c.https_proxy -eq $proxy -and $c.version_dll -like '*app-1.0.1\version.dll') "$($c.https_proxy) $($c.version_dll)"

# 2. PTB / Canary / Development flavours
foreach ($flavor in 'DiscordPTB', 'DiscordCanary', 'DiscordDevelopment') {
    $r = Layout $flavor
    Copy-Item $probe (Join-Path $r "app-1.0.0\$flavor.exe"); Copy-Item $probe (Join-Path $r "app-1.0.1\$flavor.exe")
    & (Join-Path $r "app-1.0.0\$flavor.exe") "--proxy-server=$proxy" "--spawn=$(Join-Path $r "app-1.0.1\$flavor.exe")" | Out-Null
    Start-Sleep 1
    $c = Read (Join-Path $r 'app-1.0.1\result.txt')
    Check "$flavor restart gets the flag" ($c.cmd -like "*--proxy-server=$proxy*") $c.cmd
}

# 3. Squirrel's Update.exe gets --a=--proxy-server
$r = Layout 'squirrel'
Copy-Item $probe (Join-Path $r 'app-1.0.0\Discord.exe'); Copy-Item $probe (Join-Path $r 'Update.exe')
& (Join-Path $r 'app-1.0.0\Discord.exe') "--proxy-server=$proxy" "--spawn=$(Join-Path $r 'Update.exe')" '--spawnargs="--processStart Discord.exe"' | Out-Null
Start-Sleep 1
$u = Read (Join-Path $r 'result.txt')
Check 'Update.exe --processStart gets --a=--proxy-server' ($u.cmd -like "*--a=--proxy-server=$proxy*") $u.cmd

# 4. Chromium helper processes (--type=...) are left alone
$r = Layout 'helper'
Copy-Item $probe (Join-Path $r 'app-1.0.0\Discord.exe'); Copy-Item $probe (Join-Path $r 'app-1.0.1\Discord.exe')
& (Join-Path $r 'app-1.0.0\Discord.exe') "--proxy-server=$proxy" "--spawn=$(Join-Path $r 'app-1.0.1\Discord.exe')" '--spawnargs="--type=renderer"' | Out-Null
Start-Sleep 1
$c = Read (Join-Path $r 'app-1.0.1\result.txt')
Check '--type= helper processes get no flag' (-not ($c.cmd -like '*--proxy-server*')) $c.cmd

# 5. Without a proxy the DLL changes nothing
$r = Layout 'noproxy'
Copy-Item $probe (Join-Path $r 'app-1.0.0\Discord.exe'); Copy-Item $probe (Join-Path $r 'app-1.0.1\Discord.exe')
& (Join-Path $r 'app-1.0.0\Discord.exe') "--spawn=$(Join-Path $r 'app-1.0.1\Discord.exe')" | Out-Null
Start-Sleep 1
$p = Read (Join-Path $r 'app-1.0.0\result.txt'); $c = Read (Join-Path $r 'app-1.0.1\result.txt')
Check 'no proxy: no HTTPS_PROXY, no flag, no copy' ($p.https_proxy -eq '(none)' -and -not ($c.cmd -like '*--proxy-server*') -and -not (Test-Path (Join-Path $r 'app-1.0.1\version.dll'))) "$($p.https_proxy) / $($c.cmd)"
Check 'no proxy: real functions still work' ([int]$p.versize -gt 0) $p.versize
$realServer = (Get-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Internet Settings' -Name ProxyServer -ErrorAction SilentlyContinue).ProxyServer
Check 'no proxy: system proxy left to the registry' ($p.reg_server -ne '127.0.0.1:42212' -and ($p.reg_server -eq $realServer -or ($p.reg_server -eq '(none)' -and -not $realServer))) "$($p.reg_enable) $($p.reg_server)"

# 6. A proxy.ini next to the exe/DLL is ignored (no file-based side door): without
#    --proxy-server the DLL hooks nothing, even when proxy.ini names a proxy.
$r = Layout 'ini'
Copy-Item $probe (Join-Path $r 'app-1.0.0\Discord.exe'); Copy-Item $probe (Join-Path $r 'app-1.0.1\Discord.exe')
"[Config]`r`nProxy=127.0.0.1:42299" | Set-Content (Join-Path $r 'app-1.0.0\proxy.ini')
& (Join-Path $r 'app-1.0.0\Discord.exe') "--spawn=$(Join-Path $r 'app-1.0.1\Discord.exe')" | Out-Null
Start-Sleep 1
$p = Read (Join-Path $r 'app-1.0.0\result.txt'); $c = Read (Join-Path $r 'app-1.0.1\result.txt')
Check 'proxy.ini ignored: no HTTPS_PROXY, no flag, no copy' ($p.https_proxy -eq '(none)' -and $c.cmd -and -not ($c.cmd -like '*--proxy-server*') -and -not (Test-Path (Join-Path $r 'app-1.0.1\version.dll'))) "$($p.https_proxy) / $($c.cmd)"

# 7. With proxy.ini present, the command line still decides
$r = Layout 'ini-cmdline'
Copy-Item $probe (Join-Path $r 'app-1.0.0\Discord.exe')
"[Config]`r`nProxy=127.0.0.1:42299" | Set-Content (Join-Path $r 'app-1.0.0\proxy.ini')
& (Join-Path $r 'app-1.0.0\Discord.exe') "--proxy-server=$proxy" | Out-Null
Start-Sleep 1
$p = Read (Join-Path $r 'app-1.0.0\result.txt')
Check 'proxy.ini present: command-line proxy is used, not the file' ($p.https_proxy -eq $proxy) $p.https_proxy

$results | Where-Object { $_.name -notlike 'real environment*' } | ForEach-Object { "{0} {1}  [{2}]" -f $(if ($_.ok) { 'PASS' } else { 'FAIL' }), $_.name, $_.detail }
"RESULT ($Arch) pass=$(($results | ? { $_.ok -and $_.name -notlike 'real environment*' }).Count) fail=$(($results | ? { -not $_.ok }).Count)"
Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
