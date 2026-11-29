<#
.SYNOPSIS
    Stage R4 service cutover and rollback drill harness for CordonHiveAgent.
.DESCRIPTION
    Verifies single-service registration (CordonHiveAgent only), binary SHA-256 and Authenticode
    state, and SQLite agent.db checkpoint/backup/restore integrity across DryRun, SimulateRollback,
    or controlled Execute modes.
#>
[CmdletBinding()]
param(
    [ValidateSet('DryRun', 'Execute', 'SimulateRollback')]
    [string]$Mode = 'DryRun',

    [string]$ServiceName = 'CordonHiveAgent',

    [string]$DatabasePath = '',

    [string]$CSharpBinaryPath = '',

    [string]$RustBinaryPath = '',

    [string]$BackupDir = '',

    [string]$OutputDir = '',

    [switch]$AllowUnsignedLocal
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$stamp = (Get-Date).ToUniversalTime().ToString('yyyyMMdd-HHmmss')

if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $OutputDir = Join-Path $repoRoot ("artifacts\agent-cutover-drill\{0}-{1}" -f $stamp, $Mode)
}
elseif (-not [System.IO.Path]::IsPathRooted($OutputDir)) {
    $OutputDir = Join-Path $repoRoot $OutputDir
}
New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null
$resolvedOut = (Resolve-Path -LiteralPath $OutputDir).Path

if ([string]::IsNullOrWhiteSpace($BackupDir)) {
    $BackupDir = Join-Path $resolvedOut 'backup'
}
elseif (-not [System.IO.Path]::IsPathRooted($BackupDir)) {
    $BackupDir = Join-Path $repoRoot $BackupDir
}
New-Item -ItemType Directory -Path $BackupDir -Force | Out-Null

if ([string]::IsNullOrWhiteSpace($RustBinaryPath)) {
    $RustBinaryPath = Join-Path $repoRoot 'native\target\release\hive-agent.exe'
}

$checks = [System.Collections.Generic.List[object]]::new()
function Add-Check {
    param([string]$Name, [bool]$Passed, [string]$Detail)
    $checks.Add([ordered]@{
        name   = $Name
        status = if ($Passed) { 'PASS' } else { 'FAIL' }
        detail = $Detail
    })
    if (-not $Passed) {
        throw "Cutover drill check '$Name' failed: $Detail"
    }
}

# 1. Single-service invariant check (never allow dual CordonHiveAgent + competing agent service).
if ($ServiceName -ne 'CordonHiveAgent') {
    Add-Check -Name 'SingleServiceName' -Passed $false -Detail "Expected ServiceName 'CordonHiveAgent', got '$ServiceName'."
}
$registeredHiveAgents = @(
    Get-Service -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -match '(?i)(CordonHive.*Agent|Hive\.Agent)' }
)
$competing = @($registeredHiveAgents | Where-Object { $_.Name -ne 'CordonHiveAgent' })
$competingDetail = if ($competing.Count -eq 0) {
    "Registered matching services: $($registeredHiveAgents.Count) (no dual-service conflict)."
}
else {
    "Dual agent services detected: $(($competing | ForEach-Object { $_.Name }) -join ', ')"
}
Add-Check -Name 'SingleServiceInvariant' -Passed ($competing.Count -eq 0) -Detail $competingDetail

# 2. Candidate Rust binary SHA-256 & Authenticode check.
$rustExists = Test-Path -LiteralPath $RustBinaryPath -PathType Leaf
Add-Check -Name 'RustBinaryPresent' -Passed $rustExists -Detail $RustBinaryPath

$rustSha256 = (Get-FileHash -LiteralPath $RustBinaryPath -Algorithm SHA256).Hash.ToLowerInvariant()
$rustSig = Get-AuthenticodeSignature -FilePath $RustBinaryPath -ErrorAction SilentlyContinue
$rustSigStatus = if ($null -ne $rustSig) { $rustSig.Status.ToString() } else { 'Unknown' }

if ($Mode -eq 'Execute' -and -not $AllowUnsignedLocal -and $rustSigStatus -ne 'Valid') {
    Add-Check -Name 'RustBinarySignature' -Passed $false -Detail "Authenticode status is '$rustSigStatus'; signed binary required in Execute mode without -AllowUnsignedLocal."
}
else {
    Add-Check -Name 'RustBinarySignature' -Passed $true -Detail "SHA256=$rustSha256, Authenticode=$rustSigStatus"
}

$csharpInfo = $null
if (-not [string]::IsNullOrWhiteSpace($CSharpBinaryPath) -and (Test-Path -LiteralPath $CSharpBinaryPath -PathType Leaf)) {
    $csSha = (Get-FileHash -LiteralPath $CSharpBinaryPath -Algorithm SHA256).Hash.ToLowerInvariant()
    $csharpInfo = [ordered]@{ path = $CSharpBinaryPath; sha256 = $csSha }
}

# 3. Synthetic health probe on Rust binary in DryRun / SimulateRollback.
if ($Mode -ne 'Execute') {
    $probeProc = Start-Process -FilePath $RustBinaryPath -ArgumentList @('--console', '--synthetic', '--duration-seconds', '2') -PassThru -WindowStyle Hidden
    $exited = $probeProc.WaitForExit(15000)
    if (-not $exited) {
        Stop-Process -Id $probeProc.Id -Force -ErrorAction SilentlyContinue
        Add-Check -Name 'RustSyntheticProbe' -Passed $false -Detail 'Synthetic probe timed out after 15s.'
    }
    else {
        Add-Check -Name 'RustSyntheticProbe' -Passed ($probeProc.ExitCode -eq 0) -Detail "Exited cleanly with code $($probeProc.ExitCode)."
    }
}

# 4. In Execute mode, require an actual installed DB and stop the service before SQLite backup.
$dbWorkPath = $DatabasePath
if ($Mode -eq 'Execute') {
    if ([string]::IsNullOrWhiteSpace($dbWorkPath)) {
        $dbWorkPath = Join-Path $env:ProgramData 'CordonHive\agent.db'
    }
    if (-not (Test-Path -LiteralPath $dbWorkPath -PathType Leaf)) {
        Add-Check -Name 'SqliteDatabasePresent' -Passed $false -Detail "Execute mode requires an existing service database; not found at '$dbWorkPath'."
    }
    Add-Check -Name 'SqliteDatabasePresent' -Passed $true -Detail "Verified installed database at $dbWorkPath"

    $svc = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
    if ($null -eq $svc) {
        Add-Check -Name 'ServiceStop' -Passed $false -Detail "Service '$ServiceName' is not installed on this host."
    }
    if ($svc.Status -eq 'Running') {
        Stop-Service -Name $ServiceName -Force
        $svc.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(30))
    }
    Add-Check -Name 'ServiceStop' -Passed $true -Detail "Stopped '$ServiceName' cleanly before database backup."
}

$usingTempDb = $false
if ([string]::IsNullOrWhiteSpace($dbWorkPath)) {
    $usingTempDb = $true
    $dbWorkPath = Join-Path $resolvedOut 'drill-agent.db'
}

$schemaPath = Join-Path $repoRoot 'protocol\agent-v1\store\agent-db.schema.sql'
$pythonCmd = Get-Command 'python' -ErrorAction SilentlyContinue
if ($usingTempDb) {
    if ($null -eq $pythonCmd) {
        "synthetic-agent-db-marker:$stamp" | Set-Content -LiteralPath $dbWorkPath -Encoding UTF8
        Add-Check -Name 'SqliteSeed' -Passed $true -Detail "Created file marker at $dbWorkPath (python unavailable)."
    }
    else {
        $seedPy = @'
import pathlib, sqlite3, sys
db_path, schema_path = sys.argv[1], sys.argv[2]
sql_text = pathlib.Path(schema_path).read_text(encoding='utf-8')
stmts = [s.strip() for s in sql_text.split(';') if s.strip() and not all(ln.strip().startswith('--') or not ln.strip() for ln in s.splitlines())]
tables = [s for s in stmts if 'CREATE TABLE' in s.upper()]
others = [s for s in stmts if 'CREATE TABLE' not in s.upper()]
conn = sqlite3.connect(db_path)
conn.execute('PRAGMA journal_mode=WAL;')
for s in tables + others:
    conn.execute(s)
conn.execute("INSERT OR REPLACE INTO device_state (id, device_id, site_id, enrollment_state, policy_revision, protected_mode_active, updated_at_utc) VALUES (1, '11111111-1111-1111-1111-111111111111', 'default', 'Active', 42, 0, '2026-11-29T00:00:00.0000000+00:00')")
conn.execute("INSERT OR REPLACE INTO sync_cursor (stream_name, cursor_value, updated_at_utc) VALUES ('maintenance_lock', '{\"manualProtectedMode\":false}', '2026-11-29T00:00:00.0000000+00:00')")
conn.commit()
conn.close()
'@
        $seedPy | & $pythonCmd.Source - $dbWorkPath $schemaPath
        Add-Check -Name 'SqliteSeed' -Passed ($LASTEXITCODE -eq 0) -Detail "Initialized WAL schema DB at $dbWorkPath."
    }
}

if (-not (Test-Path -LiteralPath $dbWorkPath -PathType Leaf)) {
    Add-Check -Name 'SqliteBackup' -Passed $false -Detail "Database not found: $dbWorkPath"
}

$backupDbPath = Join-Path $BackupDir 'agent.db.bak'
$origDbHash = (Get-FileHash -LiteralPath $dbWorkPath -Algorithm SHA256).Hash.ToLowerInvariant()
$walPath = "$dbWorkPath-wal"

if ($null -ne $pythonCmd -and $dbWorkPath -like '*.db') {
    $backupPy = @'
import sqlite3, sys
src_p, dst_p = sys.argv[1], sys.argv[2]
src = sqlite3.connect(src_p)
dst = sqlite3.connect(dst_p)
with dst:
    src.backup(dst)
row = dst.execute("SELECT device_id, enrollment_state, policy_revision FROM device_state WHERE id=1").fetchone()
dst.close()
src.close()
assert row is not None and row[1] == 'Active', f"Unexpected device_state row: {row}"
'@
    $backupPy | & $pythonCmd.Source - $dbWorkPath $backupDbPath
    Add-Check -Name 'SqliteConsistentBackup' -Passed ($LASTEXITCODE -eq 0) -Detail "sqlite3.backup verified device_state row -> $backupDbPath"
}
else {
    # Fail closed if python sqlite3.backup is unavailable while WAL sidecar exists or service isn't stopped.
    if ((Test-Path -LiteralPath $walPath) -or (-not $usingTempDb -and $Mode -ne 'Execute')) {
        Add-Check -Name 'SqliteConsistentBackup' -Passed $false -Detail "Python sqlite3.backup is required when WAL sidecar exists or service is live (refusing unsafe raw copy)."
    }
    Copy-Item -LiteralPath $dbWorkPath -Destination $backupDbPath -Force
    Add-Check -Name 'SqliteConsistentBackup' -Passed (Test-Path -LiteralPath $backupDbPath) -Detail "Copied stopped/quiescent DB -> $backupDbPath"
}

$backupHash = (Get-FileHash -LiteralPath $backupDbPath -Algorithm SHA256).Hash.ToLowerInvariant()

if ($Mode -eq 'SimulateRollback') {
    $swapBinDir = Join-Path $resolvedOut 'simulated-service'
    $simDbDir = Join-Path $resolvedOut 'simulated-restore'
    New-Item -ItemType Directory -Path $swapBinDir -Force | Out-Null
    New-Item -ItemType Directory -Path $simDbDir -Force | Out-Null
    $activeBin = Join-Path $swapBinDir 'CordonHiveAgent.exe'
    $prevBin = Join-Path $swapBinDir 'CordonHiveAgent.exe.prev'
    $simDbTarget = Join-Path $simDbDir 'agent.db'

    if ($null -ne $csharpInfo) {
        Copy-Item -LiteralPath $CSharpBinaryPath -Destination $prevBin -Force
    }
    else {
        "previous-csharp-fallback:$stamp" | Set-Content -LiteralPath $prevBin -Encoding UTF8
    }
    $prevBinHash = (Get-FileHash -LiteralPath $prevBin -Algorithm SHA256).Hash.ToLowerInvariant()

    # Cutover step
    Copy-Item -LiteralPath $RustBinaryPath -Destination $activeBin -Force
    $cutoverHash = (Get-FileHash -LiteralPath $activeBin -Algorithm SHA256).Hash.ToLowerInvariant()
    Add-Check -Name 'SimulatedCutoverSwap' -Passed ($cutoverHash -eq $rustSha256) -Detail "Cutover active SHA256=$cutoverHash"

    # Simulated failure triggers isolated rollback of binary and scratch database copy (never mutates caller DatabasePath).
    Copy-Item -LiteralPath $prevBin -Destination $activeBin -Force
    Copy-Item -LiteralPath $backupDbPath -Destination $simDbTarget -Force
    $restoredBinHash = (Get-FileHash -LiteralPath $activeBin -Algorithm SHA256).Hash.ToLowerInvariant()
    $restoredDbHash = (Get-FileHash -LiteralPath $simDbTarget -Algorithm SHA256).Hash.ToLowerInvariant()

    Add-Check -Name 'SimulatedRollbackRestore' -Passed ($restoredBinHash -eq $prevBinHash -and $restoredDbHash -eq $backupHash) -Detail "Binary and isolated scratch DB backup restored cleanly (dbHash=$restoredDbHash)."
}

if ($Mode -eq 'Execute') {
    $scInfo = Get-CimInstance Win32_Service -Filter "Name='$ServiceName'"
    $targetExePath = ($scInfo.PathName -replace '^"([^"]+)".*$', '$1').Trim()
    $rollbackExe = "$targetExePath.rollback.$stamp"
    $rollbackCopied = $false

    try {
        Copy-Item -LiteralPath $targetExePath -Destination $rollbackExe -Force
        $rollbackCopied = $true
        Copy-Item -LiteralPath $RustBinaryPath -Destination $targetExePath -Force
        Start-Service -Name $ServiceName
        (Get-Service -Name $ServiceName).WaitForStatus('Running', [TimeSpan]::FromSeconds(30))
        Add-Check -Name 'ExecuteCutoverStart' -Passed $true -Detail "Started Rust CordonHiveAgent successfully."
    }
    catch {
        Stop-Service -Name $ServiceName -Force -ErrorAction SilentlyContinue
        if ($rollbackCopied -and (Test-Path -LiteralPath $rollbackExe)) {
            Copy-Item -LiteralPath $rollbackExe -Destination $targetExePath -Force -ErrorAction SilentlyContinue
        }
        Copy-Item -LiteralPath $backupDbPath -Destination $dbWorkPath -Force -ErrorAction SilentlyContinue
        Start-Service -Name $ServiceName -ErrorAction SilentlyContinue
        Add-Check -Name 'ExecuteCutoverStart' -Passed $false -Detail "Cutover failed and automatically rolled back: $($_.Exception.Message)"
    }
}

$report = [ordered]@{
    schema          = 'cordon-hive.cutover-drill/v1'
    mode            = $Mode
    serviceName     = $ServiceName
    timestampUtc    = [DateTimeOffset]::UtcNow.ToString('o')
    rustBinary      = [ordered]@{
        path            = $RustBinaryPath
        sha256          = $rustSha256
        signatureStatus = $rustSigStatus
    }
    csharpBinary    = $csharpInfo
    database        = [ordered]@{
        path         = $dbWorkPath
        originalHash = $origDbHash
        backupPath   = $backupDbPath
        backupHash   = $backupHash
    }
    checks          = @($checks.ToArray())
    overallStatus   = 'PASS'
}

$jsonPath = Join-Path $resolvedOut 'cutover-drill-report.json'
$mdPath = Join-Path $resolvedOut 'cutover-drill-report.md'
$report | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $jsonPath -Encoding UTF8

$mdLines = @(
    "# Cordon Hive Cutover Drill Report ($Mode)",
    "",
    "- **Timestamp (UTC):** $($report.timestampUtc)",
    "- **Service Name:** $ServiceName",
    "- **Rust Binary SHA-256:** ``$rustSha256`` (Authenticode: ``$rustSigStatus``)",
    "- **DB Backup SHA-256:** ``$backupHash``",
    "- **Overall Status:** PASS",
    "",
    "| Check | Status | Detail |",
    "|---|---|---|"
)
foreach ($c in $checks) {
    $mdLines += "| $($c.name) | $($c.status) | $($c.detail) |"
}
$mdLines | Set-Content -LiteralPath $mdPath -Encoding UTF8

Write-Host "Cutover drill ($Mode) passed -> $resolvedOut"
