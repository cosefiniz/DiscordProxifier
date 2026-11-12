# Fetches Tor's built-in bridges (the list Tor Browser uses, from the Tor Project's Moat API)
# into dist/bridges.json. The app ships this file in Data/ and keeps it current through the
# manifest (SHA256-verified), so it never has to reach torproject.org itself.
# Afterwards: run update-manifest.ps1, commit and push (only when releasing).
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$out = Join-Path $root 'dist\bridges.json'

$resp = Invoke-RestMethod -Method Post -Uri 'https://bridges.torproject.org/moat/circumvention/builtin' -ContentType 'application/vnd.api+json' -TimeoutSec 30

function Lines($name) {
    $v = $resp.$name
    if (-not $v) { return @() }
    return @($v | ForEach-Object { $_.Trim() } | Where-Object { $_ } | Select-Object -Unique)
}

$data = [ordered]@{
    source    = 'https://bridges.torproject.org/moat/circumvention/builtin'
    fetched   = (Get-Date).ToUniversalTime().ToString('yyyy-MM-dd')
    obfs4     = @(Lines 'obfs4')
    snowflake = @(Lines 'snowflake')
    meek      = @(@(Lines 'meek') + @(Lines 'meek-azure') | Select-Object -Unique) # @(...): one line must stay an array
}
if ($data.obfs4.Count -eq 0 -and $data.snowflake.Count -eq 0) { throw 'The Moat API returned no bridges' }

[IO.File]::WriteAllText($out, ($data | ConvertTo-Json -Depth 4), (New-Object Text.UTF8Encoding $false))
"dist/bridges.json: obfs4 $($data.obfs4.Count), snowflake $($data.snowflake.Count), meek $($data.meek.Count) (fetched $($data.fetched))"
