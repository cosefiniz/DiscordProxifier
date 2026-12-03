# Fetches the Tor Expert Bundle (Windows x86_64) from The Tor Project, verifies it, repacks it
# into dist/Tor.zip (tor.exe + PluggableTransports\*) and refreshes dist/manifest.json.
# It also collects the Corresponding Source of the GPL/LGPL programs in the bundle into out/
# (see "Sources" below). Nothing downloaded here is ever executed.
#
# Verification chain (any failure stops the script; dist/ is only written at the very end):
#   1. tools/tor-browser-signing-key.asc must contain exactly one primary key, and its
#      fingerprint must equal $TorSigningKeyFpr below (pinned, not taken from the download server).
#   2. sha256sums-signed-build.txt.asc must be a good signature over sha256sums-signed-build.txt
#      made by that key (gpg --status-fd: GOODSIG + VALIDSIG naming the pinned primary key; any
#      BADSIG/ERRSIG/EXPSIG/EXPKEYSIG/REVKEYSIG fails).
#   3. The bundle's SHA256 must match its line in that verified file. Only then is it unpacked.
#
# The fingerprint is Tor Browser Developers (signing key) <torbrowser@torproject.org>, as
# published at https://support.torproject.org/tbb/how-to-verify-signature/ (checked 2026-12-03).
# The key file was fetched on 2026-12-03 from keys.openpgp.org (by fingerprint); the copy from
# Tor's WKD (openpgpkey.torproject.org) has the same primary key and its subkeys are a subset.
#
# KEY REFRESH: Tor Project adds signing subkeys and extends expiry dates from time to time
# (primary key expires 2030-11-18, current signing subkey 316C1FACD62D07D9 expires 2028-11-28).
# When verification fails with "signed by a key that is not in the key file" or "key has
# expired", run:  tools/update-tor.ps1 -RefreshKey
# It downloads the key from keys.openpgp.org and from Tor's WKD, requires the pinned primary
# fingerprint in both, and rewrites tools/tor-browser-signing-key.asc (review the diff, commit).
# Never change $TorSigningKeyFpr without re-checking it on support.torproject.org.
#
# Sources: lyrebird.exe contains GPL-3.0-or-later code and conjure-client.exe links an
# LGPL-3.0 module, so whoever redistributes them must offer their source. The script reads the
# lyrebird version and the module list from the Go build info in the exes, looks up the matching
# tor-browser-build tag (tbb-<version>-buildN) for the exact commits Tor built, fetches those
# commits with git, downloads every linked Go module from proxy.golang.org and checks each one
# against the go.sum of the program it belongs to. Result: out/tor-bundle-sources-<version>.zip.
# Attach that zip to the GitHub release that ships this Tor.zip (for an in-app Tor update without
# a new app release: the current latest release) before pushing dist/, and update the Tor sections
# of THIRD-PARTY-NOTICES.txt with the printed versions/commits.
#
# Needs: gpg (Git for Windows' copy is enough) and git, both found automatically.
#
# Usage:
#   tools/update-tor.ps1                         newest bundle -> dist/Tor.zip + sources in out/
#   tools/update-tor.ps1 -Version 15.0.24        a specific Tor Browser / Expert Bundle version
#   tools/update-tor.ps1 -VerifyOnly ...         full download + verification + sources, but
#                                                nothing in dist/ is touched (zip stays in WorkDir)
#   tools/update-tor.ps1 -RefreshKey             refresh tools/tor-browser-signing-key.asc only
param(
    [string]$Version,                # default: newest stable on dist.torproject.org
    [string]$BaseUrl,                # default: dist.torproject.org, or archive.torproject.org for old versions
    [string]$WorkDir,                # default: fresh folder in %TEMP%, removed afterwards; must be empty
    [string]$OutDir,                 # where the source zip goes; default: <repo>/out
    [string]$KeyFile,                # default: tools/tor-browser-signing-key.asc
    [switch]$VerifyOnly,             # do not touch dist/ and do not run update-manifest.ps1
    [switch]$SkipSources,            # skip the source collection (only for quick tests)
    [switch]$RefreshKey
)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'   # the 5.1 progress bar makes large downloads very slow
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
$root = Split-Path $PSScriptRoot -Parent
$dist = Join-Path $root 'dist'
if (-not $OutDir) { $OutDir = Join-Path $root 'out' }
if (-not $KeyFile) { $KeyFile = Join-Path $PSScriptRoot 'tor-browser-signing-key.asc' }

# ---- pinned trust anchor ----------------------------------------------------------------
$TorSigningKeyFpr = 'EF6E286DDA85EA2A4BA7DE684E2C6E8793298290'
# -----------------------------------------------------------------------------------------
$DistBase    = 'https://dist.torproject.org/torbrowser/'
$ArchiveBase = 'https://archive.torproject.org/tor-package-archive/torbrowser/'
$TbbApi      = 'https://gitlab.torproject.org/api/v4/projects/tpo%2Fapplications%2Ftor-browser-build'
$GoProxy     = 'https://proxy.golang.org'

# ---- helpers ------------------------------------------------------------------------------
function Get-Sha256([string]$Path) { (Get-FileHash $Path -Algorithm SHA256).Hash.ToLower() }

function Join-Args([string[]]$List) {
    ($List | ForEach-Object {
        if ($_ -ne '' -and $_ -notmatch '[\s"]') { $_ }
        else { '"' + ($_ -replace '(\\*)"', '$1$1\"' -replace '(\\+)$', '$1$1') + '"' }
    }) -join ' '
}

# Runs a native tool without PowerShell's stderr handling (5.1 turns stderr into errors).
function Invoke-Tool([string]$Exe, [string[]]$Arguments) {
    $psi = New-Object Diagnostics.ProcessStartInfo
    $psi.FileName = $Exe
    $psi.Arguments = Join-Args $Arguments
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.CreateNoWindow = $true
    $p = [Diagnostics.Process]::Start($psi)
    $errTask = $p.StandardError.ReadToEndAsync()
    $out = $p.StandardOutput.ReadToEnd()
    $p.WaitForExit()
    [pscustomobject]@{ Code = $p.ExitCode; Out = $out; Err = $errTask.Result }
}

function Find-Gpg {
    $cands = @()
    $onPath = Get-Command gpg.exe -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($onPath) { $cands += $onPath.Source }
    $git = Get-Command git.exe -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($git) { $cands += Join-Path (Split-Path (Split-Path $git.Source -Parent) -Parent) 'usr\bin\gpg.exe' }
    foreach ($pf in @($env:ProgramFiles, ${env:ProgramFiles(x86)}, (Join-Path $env:LOCALAPPDATA 'Programs'))) {
        if (-not $pf) { continue }
        $cands += Join-Path $pf 'Git\usr\bin\gpg.exe'
        $cands += Join-Path $pf 'GnuPG\bin\gpg.exe'   # standalone GnuPG / Gpg4win
    }
    foreach ($c in $cands) {
        if ($c -and (Test-Path $c)) {
            $c = (Resolve-Path $c).Path
            $script:GpgIsMsys = Test-Path (Join-Path (Split-Path $c -Parent) 'msys-2.0.dll')
            return $c
        }
    }
    throw "gpg not found. Install Git for Windows (it ships usr\bin\gpg.exe) or GnuPG (gnupg.org), or put gpg.exe on PATH."
}

function Find-Git {
    $git = Get-Command git.exe -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $git) { throw 'git not found on PATH (needed to fetch the lyrebird/conjure sources; use -SkipSources to skip).' }
    $git.Source
}

# Paths for gpg. Git for Windows' gpg is an MSYS program: it reads "C:/x" as a RELATIVE path and
# needs "/c/x". Native GnuPG builds take "C:/x".
$script:GpgIsMsys = $false
function GpgPath([string]$Path) {
    $p = [IO.Path]::GetFullPath($Path).Replace('\', '/')
    if ($script:GpgIsMsys -and $p -match '^([A-Za-z]):/(.*)$') { $p = '/' + $Matches[1].ToLower() + '/' + $Matches[2] }
    $p
}

# A temporary GnuPG home. Created by us (so gpg does not write common.conf/use-keyboxd into it),
# and every call uses --no-autostart: no agent, keyboxd or dirmngr is started.
function New-GpgHome([string]$Parent) {
    $h = Join-Path $Parent ('gnupg-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
    New-Item -ItemType Directory $h | Out-Null
    $h
}

function Invoke-Gpg([string]$Gpg, [string]$GpgHome, [string[]]$Arguments) {
    Invoke-Tool $Gpg (@('--homedir', (GpgPath $GpgHome), '--batch', '--no-autostart', '--no-tty') + $Arguments)
}

# Primary-key fingerprints in a key file, without importing it anywhere.
function Get-KeyFileFingerprints([string]$Gpg, [string]$GpgHome, [string]$File) {
    $r = Invoke-Gpg $Gpg $GpgHome @('--with-colons', '--import-options', 'show-only', '--import', (GpgPath $File))
    $lines = $r.Out -split "`r?`n"
    $fprs = @()
    for ($i = 0; $i -lt $lines.Count; $i++) {
        if ($lines[$i].StartsWith('pub:')) {
            for ($j = $i + 1; $j -lt $lines.Count; $j++) {
                if ($lines[$j].StartsWith('fpr:')) { $fprs += $lines[$j].Split(':')[9].ToUpper(); break }
            }
        }
    }
    $fprs
}

function Assert-PinnedKeyFile([string]$Gpg, [string]$GpgHome, [string]$File) {
    if (-not (Test-Path $File)) { throw "Key file not found: $File. Run tools/update-tor.ps1 -RefreshKey." }
    $fprs = @(Get-KeyFileFingerprints $Gpg $GpgHome $File)
    if ($fprs.Count -ne 1 -or $fprs[0] -ne $TorSigningKeyFpr) {
        throw "Key file $File must hold exactly one primary key with fingerprint $TorSigningKeyFpr; it holds: $($fprs -join ', '). Nothing was written to dist/."
    }
    Write-Host "Key file holds the pinned key $TorSigningKeyFpr"
}

# Verifies a detached signature; trusts only the pinned primary key.
function Assert-TorSignature([string]$Gpg, [string]$GpgHome, [string]$File, [string]$SigFile, [string]$KeyFile) {
    Assert-PinnedKeyFile $Gpg $GpgHome $KeyFile
    $keyring = Join-Path $GpgHome 'tor-signing.gpg'
    $r = Invoke-Gpg $Gpg $GpgHome @('--output', (GpgPath $keyring), '--dearmor', (GpgPath $KeyFile))
    if ($r.Code -ne 0 -or -not (Test-Path $keyring)) { throw "gpg --dearmor failed: $($r.Err)" }
    $r = Invoke-Gpg $Gpg $GpgHome @('--no-default-keyring', '--keyring', (GpgPath $keyring), '--trust-model', 'always',
        '--status-fd', '1', '--verify', (GpgPath $SigFile), (GpgPath $File))
    $status = @($r.Out -split "`r?`n" | Where-Object { $_.StartsWith('[GNUPG:] ') } | ForEach-Object { $_.Substring(9) })
    $has = { param($kw) @($status | Where-Object { $_ -eq $kw -or $_.StartsWith("$kw ") }) }
    $bad = @('BADSIG', 'ERRSIG', 'EXPSIG', 'EXPKEYSIG', 'REVKEYSIG') | Where-Object { (& $has $_).Count -gt 0 }
    $newsig = (& $has 'NEWSIG').Count
    $good = (& $has 'GOODSIG').Count
    $valid = @(& $has 'VALIDSIG' | Where-Object { $_.Split(' ')[-1].ToUpper() -eq $TorSigningKeyFpr })
    if ($bad -or $newsig -ne 1 -or $good -ne 1 -or $valid.Count -ne 1) {
        $why = 'signature not valid'
        if ($bad -contains 'ERRSIG') { $why = 'signed by a key that is not in the key file (new subkey?) or unreadable signature' }
        elseif ($bad -contains 'EXPKEYSIG') { $why = 'the signing key has expired in the key file' }
        elseif ($bad -contains 'REVKEYSIG') { $why = 'the signing key is REVOKED' }
        elseif ($bad -contains 'BADSIG') { $why = 'BAD signature: the file was modified' }
        $hint = ''
        if ($why -match 'not in the key file|expired') { $hint = ' If Tor Project rotated or extended its signing subkey, run tools/update-tor.ps1 -RefreshKey and retry.' }
        throw "GPG verification of $(Split-Path $File -Leaf) FAILED: $why.$hint Nothing was written to dist/.`n$($status -join "`n")`n$($r.Err)"
    }
    $v = $valid[0].Split(' ')   # VALIDSIG <signing-key-fpr> <date> <timestamp> ... <primary-fpr>
    Write-Host "Signature OK: $(Split-Path $File -Leaf) signed $($v[2]) by subkey $($v[1]), primary $($v[-1])"
}

# ---- -RefreshKey --------------------------------------------------------------------------
if ($RefreshKey) {
    $gpg = Find-Gpg
    $tmp = Join-Path ([IO.Path]::GetTempPath()) ('dp-torkey-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
    New-Item -ItemType Directory $tmp | Out-Null
    try {
        $gh = New-GpgHome $tmp
        $kop = Join-Path $tmp 'kop.asc'
        Invoke-WebRequest "https://keys.openpgp.org/vks/v1/by-fingerprint/$TorSigningKeyFpr" -OutFile $kop -UseBasicParsing
        $f1 = @(Get-KeyFileFingerprints $gpg $gh $kop)
        # WKD (advanced method) for torbrowser@torproject.org; the hash is z-base32(SHA1("torbrowser")).
        $wkd = Join-Path $tmp 'wkd.bin'
        Invoke-WebRequest 'https://openpgpkey.torproject.org/.well-known/openpgpkey/torproject.org/hu/kounek7zrdx745qydx6p59t9mqjpuhdf?l=torbrowser' -OutFile $wkd -UseBasicParsing
        $f2 = @(Get-KeyFileFingerprints $gpg $gh $wkd)
        if ($f1.Count -ne 1 -or $f1[0] -ne $TorSigningKeyFpr) { throw "keys.openpgp.org returned $($f1 -join ', '), not $TorSigningKeyFpr" }
        if ($f2.Count -ne 1 -or $f2[0] -ne $TorSigningKeyFpr) { throw "Tor's WKD returned $($f2 -join ', '), not $TorSigningKeyFpr" }
        Copy-Item $kop $KeyFile -Force
        $r = Invoke-Gpg $gpg $gh @('--with-colons', '--import-options', 'show-only', '--import', (GpgPath $KeyFile))
        Write-Host "Wrote $KeyFile (both sources agree on $TorSigningKeyFpr). Subkeys (validity, id, expires):"
        $r.Out -split "`r?`n" | Where-Object { $_ -match '^sub:' } | ForEach-Object {
            $c = $_.Split(':'); $exp = if ($c[6]) { [DateTimeOffset]::FromUnixTimeSeconds([long]$c[6]).ToString('yyyy-MM-dd') } else { 'never' }
            Write-Host "  $($c[1]) $($c[4]) $exp"
        }
        Write-Host 'Review the diff and commit the key file.'
    } finally { Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue }
    return
}

# ---- Go build info / go.mod / go.sum / module zip hashing (for the source archive) --------
function Read-Uvarint([byte[]]$B, [int]$I) {
    [long]$x = 0; $s = 0
    while ($true) {
        $c = $B[$I]; $I++
        $x = $x -bor ([long]($c -band 0x7F) -shl $s)
        if ($c -lt 0x80) { return @($x, $I) }
        $s += 7
    }
}

# Static read of the Go >= 1.18 build info (never executes the file).
function Read-GoBuildInfo([string]$Path) {
    $b = [IO.File]::ReadAllBytes($Path)
    $latin = [Text.Encoding]::GetEncoding(28591)
    $off = $latin.GetString($b).IndexOf(([string][char]0xFF) + ' Go buildinf:', [StringComparison]::Ordinal)
    if ($off -lt 0) { throw "No Go build info in $Path" }
    if (($b[$off + 15] -band 2) -eq 0) { throw "Old-style Go build info in $Path (not supported)" }
    $r = Read-Uvarint $b ($off + 32); $goVer = $latin.GetString($b, $r[1], $r[0]); $i = $r[1] + $r[0]
    $r = Read-Uvarint $b $i; $mod = $latin.GetString($b, $r[1], $r[0])
    if ($mod.Length -ge 33) { $mod = $mod.Substring(16, $mod.Length - 32) }
    $info = [pscustomobject]@{ Go = $goVer; Path = $null; Main = $null; Deps = New-Object Collections.ArrayList; Settings = @{} }
    $last = $null
    foreach ($line in ($mod -split "`n")) {
        $f = $line.Split("`t")
        switch ($f[0]) {
            'path'  { $info.Path = $f[1] }
            'mod'   { $info.Main = $f[1] }
            'dep'   { $last = [pscustomobject]@{ Path = $f[1]; Version = $f[2]; RPath = $null; RVersion = $null }; [void]$info.Deps.Add($last) }
            '=>'    { $last.RPath = $f[1]; $last.RVersion = $f[2] }
            'build' { $kv = $f[1].Split('=', 2); $info.Settings[$kv[0]] = $kv[1] }
        }
    }
    $info
}

function Read-GoMod([string]$Text) {
    $req = @{}; $rep = @{}; $block = ''
    foreach ($raw in ($Text -split "`r?`n")) {
        $l = ($raw -replace '//.*$', '').Trim()
        if (-not $l) { continue }
        if ($l -eq ')') { $block = ''; continue }
        if ($l -match '^(require|replace)\s*\($') { $block = $Matches[1]; continue }
        $kind = $block
        if ($l -match '^(require|replace)\s+(.*)$') { $kind = $Matches[1]; $l = $Matches[2] }
        if ($kind -eq 'require') { $p = $l -split '\s+'; $req[$p[0]] = $p[1] }
        elseif ($kind -eq 'replace') {
            $sides = $l -split '\s*=>\s*'; $lhs = $sides[0] -split '\s+'; $rhs = $sides[1] -split '\s+'
            $rep[$lhs[0]] = [pscustomobject]@{ FromVersion = $lhs[1]; Path = $rhs[0]; Version = $rhs[1] }
        }
    }
    [pscustomobject]@{ Require = $req; Replace = $rep }
}

function Read-GoSum([string]$Text) {
    $sum = @{}
    foreach ($l in ($Text -split "`r?`n")) {
        $p = $l.Trim() -split '\s+'
        if ($p.Count -eq 3 -and $p[2].StartsWith('h1:')) { $sum["$($p[0]) $($p[1])"] = $p[2] }
    }
    $sum
}

function Get-EscapedModulePath([string]$s) { [regex]::Replace($s, '[A-Z]', { param($m) '!' + $m.Value.ToLower() }) }

# Go's dirhash.Hash1 over a module zip (the "h1:" value in go.sum).
function Get-ModuleZipH1([string]$ZipPath, [string]$Prefix) {
    Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
    $sha = [Security.Cryptography.SHA256]::Create()
    $zip = [IO.Compression.ZipFile]::OpenRead($ZipPath)
    try {
        $lines = @{}
        foreach ($e in $zip.Entries) {
            if (-not $e.FullName.StartsWith($Prefix, [StringComparison]::Ordinal) -or $e.FullName.Contains("`n")) {
                throw "Unexpected entry '$($e.FullName)' in $ZipPath"
            }
            $s = $e.Open()
            try { $h = $sha.ComputeHash($s) } finally { $s.Dispose() }
            $lines[$e.FullName] = (-join ($h | ForEach-Object { $_.ToString('x2') })) + '  ' + $e.FullName + "`n"
        }
        $names = [string[]]@($lines.Keys)
        [Array]::Sort($names, [StringComparer]::Ordinal)
        $all = -join ($names | ForEach-Object { $lines[$_] })
        'h1:' + [Convert]::ToBase64String($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($all)))
    } finally { $zip.Dispose() }
}

function Get-TbbFile([string]$Tag, [string]$Path) {
    $u = "$TbbApi/repository/files/$([uri]::EscapeDataString($Path))/raw?ref=$([uri]::EscapeDataString($Tag))"
    $c = (Invoke-WebRequest $u -UseBasicParsing).Content
    if ($c -is [byte[]]) { $c = [Text.Encoding]::UTF8.GetString($c) }
    $c
}

# Fetches one commit (or a tag) with git, checks the commit id, writes "git archive" output.
function Export-GitSource([string]$Git, [string]$Work, [string]$Url, [string]$Ref, [string]$ExpectCommit, [string]$Prefix, [string]$Archive) {
    $repo = Join-Path $Work ('git-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
    $r = Invoke-Tool $Git @('init', '-q', '--bare', $repo); if ($r.Code) { throw "git init failed: $($r.Err)" }
    $r = Invoke-Tool $Git @('--git-dir', $repo, 'fetch', '-q', '--depth', '1', $Url, $Ref)
    if ($r.Code) { throw "git fetch $Url $Ref failed: $($r.Err)" }
    $r = Invoke-Tool $Git @('--git-dir', $repo, 'rev-parse', 'FETCH_HEAD^{commit}')
    $commit = $r.Out.Trim()
    if ($r.Code -or $commit -notmatch '^[0-9a-f]{40}$') { throw "git rev-parse failed: $($r.Err)" }
    if ($ExpectCommit -and $commit -ne $ExpectCommit) { throw "$Url ${Ref}: got commit $commit, expected $ExpectCommit" }
    $r = Invoke-Tool $Git @('--git-dir', $repo, 'archive', '--format=tar.gz', "--prefix=$Prefix/", '-o', $Archive, $commit)
    if ($r.Code) { throw "git archive failed: $($r.Err)" }
    $show = { param($f) $x = Invoke-Tool $Git @('--git-dir', $repo, 'show', "${commit}:$f"); if ($x.Code) { throw "git show ${f}: $($x.Err)" }; $x.Out }
    # Files with a GPL/LGPL header (git grep exits 1 when nothing matches).
    $g = Invoke-Tool $Git @('--git-dir', $repo, 'grep', '-l', '-I', '-e', 'GNU General Public License', '-e', 'GNU Lesser General Public License', $commit)
    if ($g.Code -gt 1) { throw "git grep failed: $($g.Err)" }
    $gpl = @($g.Out -split "`r?`n" | Where-Object { $_ } | ForEach-Object { $_.Substring($commit.Length + 1) })
    [pscustomobject]@{ Commit = $commit; GoMod = (& $show 'go.mod'); GoSum = (& $show 'go.sum'); CopyleftFiles = $gpl }
}

# Which of the copyleft-headed source files belong to packages linked into the exe (Go keeps
# "<import path>.<func>" names in the binary even with -s).
function Get-LinkedCopyleft([string]$Exe, [string]$Module, [string[]]$Files) {
    $text = [Text.Encoding]::GetEncoding(28591).GetString([IO.File]::ReadAllBytes($Exe))
    foreach ($f in $Files) {
        if ($f -notmatch '\.go$' -or $f -match '_test\.go$') { continue }
        $dir = ($f -replace '/[^/]+$', ''); if ($dir -eq $f) { $dir = '' }
        $pkg = if ($dir) { "$Module/$dir" } else { $Module }
        $state = if ($text.Contains("$pkg.")) { 'LINKED' } else { 'not linked' }
        "    $f ($state)"
    }
}

# Checks that the program's source (go.mod) describes exactly the modules in the binary, then
# downloads each linked module from the Go proxy and verifies it against go.sum.
function Save-GoModules($Info, $Src, [string]$What, [string]$ModDir, [hashtable]$Done, [Collections.ArrayList]$Log) {
    $gm = Read-GoMod $Src.GoMod; $gs = Read-GoSum $Src.GoSum
    foreach ($d in $Info.Deps) {
        if ($gm.Require[$d.Path] -ne $d.Version) { throw "${What}: binary links $($d.Path) $($d.Version) but go.mod at $($Src.Commit) requires '$($gm.Require[$d.Path])'" }
        $p = $d.Path; $v = $d.Version
        if ($d.RPath) {
            $rp = $gm.Replace[$d.Path]
            if (-not $rp -or $rp.Path -ne $d.RPath -or $rp.Version -ne $d.RVersion) { throw "${What}: replacement of $($d.Path) in the binary does not match go.mod" }
            $p = $d.RPath; $v = $d.RVersion
        }
        $want = $gs["$p $v"]
        if (-not $want) { throw "${What}: $p $v has no h1 line in go.sum" }
        $key = "$p@$v"
        if ($Done.ContainsKey($key)) {
            if ($Done[$key] -ne $want) { throw "$key has different go.sum hashes in two programs" }
            continue
        }
        $ep = Get-EscapedModulePath $p; $ev = Get-EscapedModulePath $v
        $dir = Join-Path $ModDir ($ep.Replace('/', '\') + '\@v')
        New-Item -ItemType Directory $dir -Force | Out-Null
        $zip = Join-Path $dir "$ev.zip"
        Invoke-WebRequest "$GoProxy/$ep/@v/$ev.zip" -OutFile $zip -UseBasicParsing
        $got = Get-ModuleZipH1 $zip "$p@$v/"
        if ($got -ne $want) { throw "Module $key from the Go proxy hashes to $got, go.sum says $want" }
        $Done[$key] = $want
        [void]$Log.Add("$p $v $want")
    }
}

function Save-TorBundleSources([string]$BundleDir, [string]$Ver, [string]$Work, [string]$Dest) {
    $git = Find-Git
    $lyreExe = Join-Path $BundleDir 'lyrebird.exe'
    $conjExe = Join-Path $BundleDir 'conjure-client.exe'
    $known = @('lyrebird.exe', 'conjure-client.exe')
    $other = @(Get-ChildItem $BundleDir -Filter *.exe | Where-Object { $known -notcontains $_.Name })
    if ($other) { throw "New pluggable transport(s) in the bundle: $($other.Name -join ', '). Check their licences and extend Save-TorBundleSources." }
    $lyre = Read-GoBuildInfo $lyreExe; $conj = Read-GoBuildInfo $conjExe
    $lyreVer = [regex]::Match($lyre.Settings['-ldflags'], 'main\.lyrebirdVersion=([0-9][0-9A-Za-z.\-]*)').Groups[1].Value
    if (-not $lyreVer) { throw 'Cannot read the lyrebird version from lyrebird.exe' }
    if ($lyre.Main -ne 'gitlab.torproject.org/tpo/anti-censorship/pluggable-transports/lyrebird') { throw "Unexpected lyrebird module $($lyre.Main)" }
    if ($conj.Main -ne 'gitlab.torproject.org/tpo/anti-censorship/pluggable-transports/conjure') { throw "Unexpected conjure module $($conj.Main)" }

    # The tor-browser-build tag that produced this bundle names the exact source commits.
    $tags = Invoke-RestMethod "$TbbApi/repository/tags?search=^tbb-$Ver-build&per_page=100"
    $tag = @($tags | Where-Object { $_.name -match "^tbb-$([regex]::Escape($Ver))-build(\d+)$" } |
        Sort-Object { [int]([regex]::Match($_.name, '(\d+)$').Value) } -Descending)[0]
    if (-not $tag) { throw "No tor-browser-build tag tbb-$Ver-buildN found" }
    $tbbCommit = $tag.commit.id
    Write-Host "tor-browser-build tag: $($tag.name) ($tbbCommit)"
    $files = @{}
    foreach ($f in 'projects/lyrebird/config', 'projects/lyrebird/build', 'projects/conjure/config', 'projects/conjure/build') { $files[$f] = Get-TbbFile $tbbCommit $f }
    $cfgVer = [regex]::Match($files['projects/lyrebird/config'], '(?m)^version:\s*([^\s#]+)').Groups[1].Value
    if ($cfgVer -ne $lyreVer) { throw "lyrebird.exe says $lyreVer but $($tag.name) builds lyrebird $cfgVer" }
    # git_hash is a tag template ('lyrebird-[% c("version") %]' up to 0.8.x, '[% c("version") %]' since
    # 0.10) or a commit id; resolve it the way tor-browser-build does.
    $lyreRef = [regex]::Match($files['projects/lyrebird/config'], "(?m)^git_hash:\s*'?([^'\r\n]+)'?").Groups[1].Value.Trim()
    $lyreRef = $lyreRef.Replace('[% c("version") %]', $lyreVer)
    if ($lyreRef -match '\[%') { throw "Cannot resolve lyrebird git_hash '$lyreRef' from $($tag.name)" }
    $lyreFetch = if ($lyreRef -match '^[0-9a-f]{40}$') { $lyreRef } else { "refs/tags/$lyreRef" }
    $lyreExpect = if ($lyreRef -match '^[0-9a-f]{40}$') { $lyreRef } else { $null }
    $conjHash = [regex]::Match($files['projects/conjure/config'], "(?m)^git_hash:\s*'?([0-9a-f]{40})").Groups[1].Value
    if (-not $conjHash) { throw "No pinned conjure git_hash in $($tag.name)" }

    $stage = Join-Path $Work 'sources'
    $mods = Join-Path $stage 'go-modules'
    New-Item -ItemType Directory $mods -Force | Out-Null
    foreach ($f in $files.Keys) {
        $p = Join-Path $stage ('tor-browser-build\' + $f.Replace('/', '\'))
        New-Item -ItemType Directory (Split-Path $p) -Force | Out-Null
        [IO.File]::WriteAllText($p, $files[$f])
    }
    Write-Host "Fetching lyrebird $lyreVer and conjure $conjHash ..."
    $lyreSrc = Export-GitSource $git $Work 'https://gitlab.torproject.org/tpo/anti-censorship/pluggable-transports/lyrebird.git' `
        $lyreFetch $lyreExpect "lyrebird-$lyreVer" (Join-Path $stage "lyrebird-$lyreVer.tar.gz")
    $conjSrc = Export-GitSource $git $Work 'https://gitlab.torproject.org/tpo/anti-censorship/pluggable-transports/conjure.git' `
        $conjHash $conjHash "conjure-$($conjHash.Substring(0, 12))" (Join-Path $stage "conjure-$($conjHash.Substring(0, 12)).tar.gz")
    Write-Host 'lyrebird files with a GPL/LGPL header:'
    Get-LinkedCopyleft $lyreExe $lyre.Main $lyreSrc.CopyleftFiles | ForEach-Object { Write-Host $_ }
    if ($conjSrc.CopyleftFiles) { Write-Host "conjure files with a GPL/LGPL header (check the notices!): $($conjSrc.CopyleftFiles -join ', ')" }
    $done = @{}; $lyreLog = New-Object Collections.ArrayList; $conjLog = New-Object Collections.ArrayList
    Write-Host 'Downloading and verifying Go modules ...'
    Save-GoModules $lyre $lyreSrc 'lyrebird' $mods $done $lyreLog
    Save-GoModules $conj $conjSrc 'conjure-client' $mods $done $conjLog
    Write-Host "Verified $($done.Count) Go modules against go.sum"

    $exeHash = { param($p) Get-Sha256 $p }
    $lyreFlags = "$($lyre.Settings['-ldflags'])".Trim('"'); $conjFlags = "$($conj.Settings['-ldflags'])".Trim('"')
    $readme = @"
Corresponding source for the GPL/LGPL programs in Data\Tor.zip of Discord Proxifier
Tor Expert Bundle $Ver (windows-x86_64), built by The Tor Project; redistributed unmodified.
Collected by tools/update-tor.ps1 on $((Get-Date).ToUniversalTime().ToString('yyyy-MM-dd')).

PluggableTransports\lyrebird.exe        sha256 $(& $exeHash $lyreExe)
  lyrebird $lyreVer, $lyreFetch = commit $($lyreSrc.Commit)
  -> lyrebird-$lyreVer.tar.gz (git archive of that commit)
  Licence: BSD (LICENSE) except these files with a GPL/LGPL header (see their headers and
  LICENSE-GPL3.txt); "LINKED" = the package is in lyrebird.exe:
$(@(Get-LinkedCopyleft $lyreExe $lyre.Main $lyreSrc.CopyleftFiles) -join "`n")
  Built with $($lyre.Go): go build -mod=vendor -ldflags '$lyreFlags' ./cmd/lyrebird

PluggableTransports\conjure-client.exe  sha256 $(& $exeHash $conjExe)
  conjure (Tor's Conjure PT) commit $($conjSrc.Commit)
  -> conjure-$($conjHash.Substring(0, 12)).tar.gz (git archive of that commit)
  Licence: BSD-3-Clause; links github.com/sergeyfrolov/bsbuffer (LGPL-3.0), source in go-modules/.
  Built with $($conj.Go): (cd client; go build -ldflags '$conjFlags' -tags '$($conj.Settings['-tags'])')

The commits come from tor-browser-build tag $($tag.name) (commit $tbbCommit),
projects/lyrebird/config and projects/conjure/config; copies of those files and of the build
scripts are in tor-browser-build/. Tor builds from those commits plus a vendored copy of the
Go modules ("go_vendor" in the config files).

go-modules/ holds every Go module linked into the two programs (module list read from the Go
build info in the exes; it matches each program's go.mod at the commits above), downloaded from
proxy.golang.org in GOPROXY layout (<module>/@v/<version>.zip). Each zip was checked against
the h1: hash in the program's go.sum:
lyrebird:
$($lyreLog -join "`n")
conjure-client:
$($conjLog -join "`n")

The Go toolchain and standard library ($($lyre.Go), BSD-3-Clause) are available from
https://go.dev/dl/ and are not included.
"@
    [IO.File]::WriteAllText((Join-Path $stage 'README.txt'), $readme.Replace("`r`n", "`n"))

    New-Item -ItemType Directory $Dest -Force | Out-Null
    $zipPath = Join-Path $Dest "tor-bundle-sources-$Ver.zip"
    . (Join-Path $PSScriptRoot 'zip-helper.ps1')
    New-PortableZip $stage $zipPath "tor-bundle-sources-$Ver/"
    [pscustomobject]@{ Path = $zipPath; Lyrebird = $lyreVer; LyrebirdCommit = $lyreSrc.Commit; ConjureCommit = $conjSrc.Commit }
}

# ---- main ---------------------------------------------------------------------------------
$gpg = Find-Gpg
Write-Host "Using gpg: $gpg"

if (-not $Version) {
    $listing = (Invoke-WebRequest $DistBase -UseBasicParsing).Content
    $versions = [regex]::Matches($listing, 'href="(\d+\.\d+(\.\d+)?)/"') |
        ForEach-Object { $_.Groups[1].Value } | Sort-Object { [version]$_ } -Descending
    foreach ($v in $versions) {
        if ((Invoke-WebRequest "$DistBase$v/" -UseBasicParsing).Content -match "tor-expert-bundle-windows-x86_64-$([regex]::Escape($v))\.tar\.gz") { $Version = $v; break }
    }
    if (-not $Version) { throw 'No Windows expert bundle found' }
    if (-not $BaseUrl) { $BaseUrl = $DistBase }
}
if ($Version -notmatch '^\d+\.\d+(\.\d+)?$') { throw "Bad version: $Version" }
if (-not $BaseUrl) {
    # dist.torproject.org only keeps current releases; older ones live on archive.torproject.org.
    $BaseUrl = $ArchiveBase
    try { if ((Invoke-WebRequest $DistBase -UseBasicParsing).Content -match "href=`"$([regex]::Escape($Version))/`"") { $BaseUrl = $DistBase } } catch { }
}
if (-not $BaseUrl.EndsWith('/')) { $BaseUrl += '/' }
$file = "tor-expert-bundle-windows-x86_64-$Version.tar.gz"
Write-Host "Tor Expert Bundle $Version from $BaseUrl$Version/"

$ownTmp = -not $WorkDir
if ($ownTmp) { $WorkDir = Join-Path ([IO.Path]::GetTempPath()) ('dp-tor-' + [guid]::NewGuid().ToString('N').Substring(0, 12)) }
if ((Test-Path $WorkDir) -and (Get-ChildItem $WorkDir -Force | Select-Object -First 1)) { throw "WorkDir must be empty: $WorkDir" }
New-Item -ItemType Directory $WorkDir -Force | Out-Null
$WorkDir = (Resolve-Path $WorkDir).Path
$ok = $false
try {
    $dl = Join-Path $WorkDir 'download'
    New-Item -ItemType Directory $dl | Out-Null
    $bundle = Join-Path $dl $file
    $sums = Join-Path $dl 'sha256sums-signed-build.txt'
    $sig = "$sums.asc"
    Invoke-WebRequest "$BaseUrl$Version/$file" -OutFile $bundle -UseBasicParsing
    Invoke-WebRequest "$BaseUrl$Version/sha256sums-signed-build.txt" -OutFile $sums -UseBasicParsing
    Invoke-WebRequest "$BaseUrl$Version/sha256sums-signed-build.txt.asc" -OutFile $sig -UseBasicParsing

    # 1+2: pinned key, then the signature over the checksum file.
    $sw = [Diagnostics.Stopwatch]::StartNew()
    Assert-TorSignature $gpg (New-GpgHome $WorkDir) $sums $sig $KeyFile
    $sw.Stop()
    Write-Host ("Signature check took {0:N2} s" -f $sw.Elapsed.TotalSeconds)

    # 3: the bundle against the verified checksum file.
    $m = [regex]::Matches([IO.File]::ReadAllText($sums), "(?m)^([0-9a-f]{64})\s+\*?$([regex]::Escape($file))\s*$")
    if ($m.Count -ne 1) { throw "$file is listed $($m.Count) times in the signed checksum file. Nothing was written to dist/." }
    $expected = $m[0].Groups[1].Value
    $actual = Get-Sha256 $bundle
    if ($expected -ne $actual) { throw "SHA256 MISMATCH for ${file}: signed list says $expected, got $actual. Nothing was written to dist/." }
    Write-Host "SHA256 verified against the signed list: $actual"

    # Only verified data from here on.
    $x = Join-Path $WorkDir 'x'
    New-Item -ItemType Directory $x | Out-Null
    tar -xzf $bundle -C $x
    if ($LASTEXITCODE -ne 0) { throw 'tar failed to unpack the bundle' }
    $stage = Join-Path $WorkDir 'stage'
    New-Item -ItemType Directory (Join-Path $stage 'PluggableTransports') -Force | Out-Null
    Copy-Item (Join-Path $x 'tor\tor.exe') $stage
    Get-ChildItem (Join-Path $x 'tor\pluggable_transports') -Filter *.exe | Copy-Item -Destination (Join-Path $stage 'PluggableTransports')
    . (Join-Path $PSScriptRoot 'zip-helper.ps1')
    $newZip = Join-Path $WorkDir 'Tor.zip'
    New-PortableZip $stage $newZip

    # Sources before dist/: a failure here leaves dist/ untouched.
    $src = $null
    if (-not $SkipSources) {
        $src = Save-TorBundleSources (Join-Path $stage 'PluggableTransports') $Version $WorkDir $OutDir
    }

    if ($VerifyOnly) {
        Write-Host "VERIFY ONLY: dist/ not touched. Repacked zip: $newZip"
        $distZip = Join-Path $dist 'Tor.zip'
        if (Test-Path $distZip) {
            Add-Type -AssemblyName System.IO.Compression.FileSystem
            $z = [IO.Compression.ZipFile]::OpenRead($distZip)
            try {
                foreach ($e in $z.Entries) {
                    if ($e.FullName.EndsWith('/')) { continue }
                    $local = Join-Path $stage $e.FullName.Replace('/', '\')
                    $s = $e.Open(); try { $h = -join ([Security.Cryptography.SHA256]::Create().ComputeHash($s) | ForEach-Object { $_.ToString('x2') }) } finally { $s.Dispose() }
                    $state = if (-not (Test-Path $local)) { 'not in this bundle' } elseif ((Get-Sha256 $local) -eq $h) { 'identical' } else { 'DIFFERENT' }
                    Write-Host "  dist/Tor.zip $($e.FullName): $state"
                }
            } finally { $z.Dispose() }
        }
    } else {
        Copy-Item $newZip (Join-Path $dist 'Tor.zip') -Force
    }
    if ($src) {
        Write-Host ''
        Write-Host "Source archive: $($src.Path)"
        Write-Host "  size $((Get-Item $src.Path).Length) bytes, sha256 $(Get-Sha256 $src.Path)"
        Write-Host "  lyrebird $($src.Lyrebird) ($($src.LyrebirdCommit)), conjure $($src.ConjureCommit)"
        Write-Host "REMINDER: attach $(Split-Path $src.Path -Leaf) to the GitHub release that ships this Tor.zip - for an in-app Tor"
        Write-Host "          update without a new app release, to the current latest release - BEFORE pushing dist/ (GPL/LGPL source offer)."
        Write-Host "          Then update THIRD-PARTY-NOTICES.txt section 4/5 (bundle version, lyrebird version/commit, conjure commit) with the values above."
    }
    $ok = $true
} finally {
    if ($ownTmp) { Remove-Item $WorkDir -Recurse -Force -ErrorAction SilentlyContinue }
}

if ($ok -and -not $VerifyOnly) {
    & (Join-Path $PSScriptRoot 'update-manifest.ps1')
    Write-Host "dist/Tor.zip updated to $Version. Run the app's tests, then commit and push when releasing."
}
