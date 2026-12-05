<#
.SYNOPSIS
  Asserts that the SQL block in section 3 of the architecture spec is
  byte-identical to the canonical DDL file.

.DESCRIPTION
  Single source of truth: qahwa-api/database/init/01_schema.sql
  The spec (qahwa_architecture_database_schema_spec.md) must embed that file
  verbatim between the ```sql fence opened after the "## 3." heading and its
  closing fence.

  Comparison rules (documented normalization):
    * line endings are normalized to LF on both sides
    * exactly one trailing line terminator is ignored (the fence's own line
      break / the file's final newline); everything else must match byte-for-byte

  Exit codes: 0 = equivalent, 1 = drift or missing artifacts.

.EXAMPLE
  powershell -File qahwa-api/database/verify/Compare-SpecSql.ps1
#>
[CmdletBinding()]
param(
    [string]$SpecPath,
    [string]$SqlPath
)

$ErrorActionPreference = 'Stop'

# Locate the spec by walking up from this script's directory when no explicit
# path is given (the spec may sit one level above the inner qahwa-api repo).
if (-not $SpecPath) {
    $dir = $PSScriptRoot
    while ($dir) {
        $candidate = Join-Path $dir 'qahwa_architecture_database_schema_spec.md'
        if (Test-Path $candidate) { $SpecPath = $candidate; break }
        $dir = Split-Path -Parent $dir
    }
}
if (-not $SqlPath) { $SqlPath = Join-Path $PSScriptRoot '..\init\01_schema.sql' }

if (-not $SpecPath) { Write-Error 'FAIL: qahwa_architecture_database_schema_spec.md not found in any parent directory.'; exit 1 }
if (-not (Test-Path $SpecPath)) { Write-Error "Spec not found: $SpecPath"; exit 1 }
if (-not (Test-Path $SqlPath))  { Write-Error "Canonical SQL not found: $SqlPath"; exit 1 }
$SqlPath = (Resolve-Path $SqlPath).Path

function Normalize([string]$s) {
    $s = $s -replace "`r`n", "`n"
    # Ignore exactly one trailing newline (fence line break / file terminator).
    if ($s.EndsWith("`n")) { $s = $s.Substring(0, $s.Length - 1) }
    return $s
}

$sql = Normalize ([System.IO.File]::ReadAllText($SqlPath))
$spec = ([System.IO.File]::ReadAllText($SpecPath)) -replace "`r`n", "`n"

$headingIdx = $spec.IndexOf('## 3. Complete PostgreSQL 16 Schema (DDL)')
if ($headingIdx -lt 0) { Write-Error 'FAIL: spec section 3 heading not found.'; exit 1 }

$openFence  = '```sql' + "`n"
$closeFence = "`n" + '```'

$fenceStart = $spec.IndexOf($openFence, $headingIdx)
if ($fenceStart -lt 0) { Write-Error 'FAIL: opening ```sql fence not found after section 3.'; exit 1 }
$contentStart = $fenceStart + $openFence.Length
$fenceEnd = $spec.IndexOf($closeFence, $contentStart)
if ($fenceEnd -lt 0) { Write-Error 'FAIL: closing ``` fence not found after section 3.'; exit 1 }

$block = Normalize ($spec.Substring($contentStart, $fenceEnd - $contentStart))

if ($block -cne $sql) {
    Write-Host 'FAIL: spec section 3 block differs from database/init/01_schema.sql' -ForegroundColor Red
    $a = $sql -split "`n"
    $b = $block -split "`n"
    $max = [Math]::Max($a.Count, $b.Count)
    $shown = 0
    for ($i = 0; $i -lt $max -and $shown -lt 10; $i++) {
        $la = if ($i -lt $a.Count) { $a[$i] } else { '<missing>' }
        $lb = if ($i -lt $b.Count) { $b[$i] } else { '<missing>' }
        if ($la -cne $lb) {
            Write-Host ("  line {0}:" -f ($i + 1))
            Write-Host ("    canonical: {0}" -f $la)
            Write-Host ("    spec     : {0}" -f $lb)
            $shown++
        }
    }
    if ($shown -eq 0) { Write-Host '  (line counts differ — trailing content mismatch)' }
    Write-Host ("  canonical lines: {0}; spec block lines: {1}" -f $a.Count, $b.Count)
    exit 1
}

$hash = (Get-FileHash -LiteralPath $SqlPath -Algorithm SHA256).Hash
Write-Host ("PASS: spec section 3 is byte-identical to {0}" -f $SqlPath)
Write-Host ("      {0} chars, SHA-256 {1}" -f $sql.Length, $hash)
exit 0
