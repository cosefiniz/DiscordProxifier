# Fetches wgcf and wireproxy (used by the WARP route) from their official GitHub releases,
# verifies them against the pinned SHA256 values below, and writes dist/wgcf.exe and
# dist/wireproxy.exe. Nothing downloaded here is ever executed.
#
# Versions are pinned on purpose: these are byte-for-byte the builds that dist/ already held
# (checked 2026-12-02), so a refresh changes provenance, not behaviour. To move to a newer release,
# change the constants below and re-establish the evidence for every hash (see "Evidence").
#
# Architecture: windows_386. That is what dist/ has always shipped; it runs on 32- and 64-bit
# Windows. (tor.exe in dist/Tor.zip is x64, so 32-bit Windows can't use the Tor route anyway;
# switching these two to amd64 is possible but would be a behaviour change - not done here.)
#
# Evidence for the pinned hashes (checked 2026-12-02):
#   wgcf 2.2.23, https://github.com/ViRb3/wgcf/releases/tag/v2.2.23
#     - Tag v2.2.23 is commit a7d2983c54d8330dfd3d976f757e6c8b017e0712, the same commit the
#       Go build info inside the exe names (vcs.revision).
#     - The SHA256 equals the line for wgcf_2.2.23_windows_386.exe in the release's own
#       checksums.txt (asset uploaded by ViRb3, 2024-10-21, together with the binaries).
#     - The GitHub asset "digest" field is empty for this release (it predates that feature),
#       so there is no GitHub-computed hash to compare with.
#     - The copy DiscordProxifier shipped before (taken from a third party's repo in 2026-10)
#       is byte-identical, i.e. two independently obtained copies agree.
#     - Its Go build info says vcs.modified=true; that is in the official binary itself (an
#       artefact of the upstream release build), not a sign of tampering.
#     checksums.txt lives in the same release as the asset, so it is not an independent root
#     of trust: it proves the file is what the maintainer's release published, nothing more.
#     No signature (cosign/GPG) is published for this release.
#   wireproxy 1.0.9, https://github.com/windtf/wireproxy/releases/tag/v1.0.9
#     (the Go module path is github.com/pufferffish/wireproxy; on GitHub both
#      pufferffish/wireproxy and whyvl/wireproxy now redirect to windtf/wireproxy)
#     - Tag v1.0.9 is commit e749217090d15887f4dda6f82bb85837ef562658, the same commit the
#       Go build info inside the exe names.
#     - The tar.gz SHA256 equals the line for wireproxy_windows_386.tar.gz in the release's
#       checksums.txt (uploaded by github-actions[bot], 2024-04-19, same run as the archives).
#     - The GitHub asset "digest" field is empty for this release as well.
#     - The exe SHA256 is of wireproxy.exe inside that archive; upstream publishes no hash of
#       the bare exe. The copy shipped before is byte-identical to it.
#     Same caveat: no independent root, no signature.
#
# Afterwards run tools/update-manifest.ps1, then commit and push (only when releasing).
param(
    # Where downloads are staged. Default: a fresh folder in %TEMP%, removed afterwards.
    [string]$WorkDir
)
$ErrorActionPreference = 'Stop'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
$root = Split-Path $PSScriptRoot -Parent
$dist = Join-Path $root 'dist'

# ---- pinned releases -------------------------------------------------------------------
$WgcfVersion = '2.2.23'
$WgcfAsset = "wgcf_${WgcfVersion}_windows_386.exe"
$WgcfUrl = "https://github.com/ViRb3/wgcf/releases/download/v$WgcfVersion/$WgcfAsset"
$WgcfSumsUrl = "https://github.com/ViRb3/wgcf/releases/download/v$WgcfVersion/checksums.txt"
$WgcfSha256 = '47a874830eaf1b21fc061f3bc0c7fa735f1128a9dab305eb6cbf681bce2f082f'

$WireproxyVersion = '1.0.9'
$WireproxyAsset = 'wireproxy_windows_386.tar.gz'
$WireproxyUrl = "https://github.com/windtf/wireproxy/releases/download/v$WireproxyVersion/$WireproxyAsset"
$WireproxySumsUrl = "https://github.com/windtf/wireproxy/releases/download/v$WireproxyVersion/checksums.txt"
$WireproxyArchiveSha256 = '9d027721965bf2a5fad51303ad071f0f66e14bd09ba86469733751b7cb402c70'
$WireproxyExeSha256 = '001c5ca7d2642188962870e62c7d4e2992f3a5ed90d61e57295f07f31e255b11'
# -----------------------------------------------------------------------------------------

function Get-Sha256([string]$Path) { (Get-FileHash $Path -Algorithm SHA256).Hash.ToLower() }

function Assert-Hash([string]$Path, [string]$Expected, [string]$What) {
    $actual = Get-Sha256 $Path
    if ($actual -ne $Expected.ToLower()) { throw "SHA256 MISMATCH for ${What}: expected $Expected, got $actual. Nothing was written to dist/." }
    Write-Host "SHA256 verified: $What $actual"
}

# The release's own checksums.txt must list the same hash as our pin (a second, upstream
# statement of the value; a mismatch means either the pin or the release changed).
function Assert-Published([string]$SumsUrl, [string]$Asset, [string]$Expected) {
    $sums = (Invoke-WebRequest $SumsUrl -UseBasicParsing).Content
    if ($sums -is [byte[]]) { $sums = [Text.Encoding]::UTF8.GetString($sums) }
    $m = [regex]::Match($sums, "(?m)^([0-9a-fA-F]{64})\s+\*?$([regex]::Escape($Asset))\s*$")
    if (-not $m.Success) { throw "$Asset is not listed in $SumsUrl" }
    if ($m.Groups[1].Value.ToLower() -ne $Expected.ToLower()) {
        throw "Upstream checksums.txt says $($m.Groups[1].Value) for $Asset but the pin is $Expected"
    }
    Write-Host "Matches upstream checksums.txt: $Asset"
}

$ownTmp = -not $WorkDir
if ($ownTmp) { $WorkDir = Join-Path ([IO.Path]::GetTempPath()) ("dp-warp-" + [guid]::NewGuid()) }
if ((Test-Path $WorkDir) -and (Get-ChildItem $WorkDir -Force | Select-Object -First 1)) { throw "WorkDir must be empty: $WorkDir" }
New-Item -ItemType Directory $WorkDir -Force | Out-Null
try {
    # ---- wgcf: a bare exe ----
    $wgcf = Join-Path $WorkDir $WgcfAsset
    Write-Host "Downloading $WgcfUrl"
    Invoke-WebRequest $WgcfUrl -OutFile $wgcf -UseBasicParsing
    Assert-Hash $wgcf $WgcfSha256 $WgcfAsset
    Assert-Published $WgcfSumsUrl $WgcfAsset $WgcfSha256

    # ---- wireproxy: tar.gz holding a single wireproxy.exe ----
    $archive = Join-Path $WorkDir $WireproxyAsset
    Write-Host "Downloading $WireproxyUrl"
    Invoke-WebRequest $WireproxyUrl -OutFile $archive -UseBasicParsing
    Assert-Hash $archive $WireproxyArchiveSha256 $WireproxyAsset
    Assert-Published $WireproxySumsUrl $WireproxyAsset $WireproxyArchiveSha256

    # Only verified archives get here. Still, accept exactly one regular file named
    # "wireproxy.exe" (no folders, links or "..") and extract only that member.
    $listing = @(tar -tvzf $archive)
    if ($LASTEXITCODE -ne 0) { throw "tar could not list $WireproxyAsset" }
    $names = @(tar -tzf $archive)
    if ($LASTEXITCODE -ne 0) { throw "tar could not list $WireproxyAsset" }
    if ($names.Count -ne 1 -or $names[0] -cne 'wireproxy.exe' -or -not $listing[0].StartsWith('-')) {
        throw "Unexpected archive layout in ${WireproxyAsset}: $($listing -join '; ')"
    }
    $unpack = Join-Path $WorkDir 'unpack'
    New-Item -ItemType Directory $unpack | Out-Null
    tar -xzf $archive -C $unpack 'wireproxy.exe'
    if ($LASTEXITCODE -ne 0) { throw "tar could not extract wireproxy.exe" }
    $extracted = @(Get-ChildItem $unpack -Recurse -Force)
    if ($extracted.Count -ne 1 -or $extracted[0].Name -cne 'wireproxy.exe') { throw "Extraction produced unexpected files" }
    $wireproxy = $extracted[0].FullName
    Assert-Hash $wireproxy $WireproxyExeSha256 'wireproxy.exe (from the archive)'

    # ---- everything verified: install into dist/ ----
    Copy-Item $wgcf (Join-Path $dist 'wgcf.exe') -Force
    Copy-Item $wireproxy (Join-Path $dist 'wireproxy.exe') -Force
    Assert-Hash (Join-Path $dist 'wgcf.exe') $WgcfSha256 'dist/wgcf.exe'
    Assert-Hash (Join-Path $dist 'wireproxy.exe') $WireproxyExeSha256 'dist/wireproxy.exe'
} finally {
    if ($ownTmp) { Remove-Item $WorkDir -Recurse -Force -ErrorAction SilentlyContinue }
}

Write-Host "dist/wgcf.exe = wgcf $WgcfVersion, dist/wireproxy.exe = wireproxy $WireproxyVersion (both windows_386)."
Write-Host "Next: run tools/update-manifest.ps1, then commit and push when releasing."
