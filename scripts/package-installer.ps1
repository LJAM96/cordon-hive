<#
.SYNOPSIS
    Builds the Cordon Hive Velopack installer (machine-wide MSI + Setup.exe + update packages).

.DESCRIPTION
    One package installs everything a lab workstation needs. The MSI is meant to be pushed silently by IT
    (msiexec /i CordonHive-win-DeployTool.msi /qn); its elevated install hook then:
      - trusts the lab CA (LocalMachine\Root),
      - creates the non-exportable device certificate (LocalMachine\My),
      - installs the Rust agent service with the lab enrollment key, so the agent enrolls itself on start and
        keeps retrying until the server is reachable,
      - registers the Hive app to start at logon for every user (taskbar widget only; agent-vouched sign-in),
      - has the agent keep Remote Desktop enabled (NLA, firewall limited to private addresses) with the
        -RemoteDesktopSid accounts in Remote Desktop Users, and arm wired NICs for Wake-on-LAN (the server
        must set Power:AutoApproveWakeCapabilities for wakes to work without admin approval).

    The lab enrollment key is written into the package. Anyone with the installer can enroll a device;
    rotate Enrollment:LabEnrollmentKey on the server to cut off old installers.

    Output goes to artifacts/installer/<Version>. Copy releases.win.json and the .nupkg files into the
    server's update feed folder (Updates:FeedDirectory); enrolled agents then download and apply the update
    when no one has Hive open.

.EXAMPLE
    ./scripts/package-installer.ps1 -Version 1.0.0 -ApiBaseUrl https://dfu-server:5001 -SiteId CCU-LAB `
        -EnrollmentKey (Get-Content ~/hive-lab-key.txt) -CaCertificate ~/hive-lab-ca.crt `
        -RemoteDesktopSid S-1-5-21-...-1143
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][ValidatePattern('^\d+\.\d+\.\d+$')][string]$Version,
    [Parameter(Mandatory = $true)][string]$ApiBaseUrl,
    [Parameter(Mandatory = $true)][string]$SiteId,
    [Parameter(Mandatory = $true)][string]$EnrollmentKey,
    [Parameter(Mandatory = $true)][string[]]$CaCertificate,
    # Accounts/groups (by SID) allowed to connect over Remote Desktop, e.g. the Hive Administrator groups.
    [ValidatePattern('^S-1-\d+(-\d+)+$')][string[]]$RemoteDesktopSid = @(),
    [string]$OutputDir
)

$ErrorActionPreference = 'Stop'
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path

if (-not $ApiBaseUrl.StartsWith('https://', [StringComparison]::OrdinalIgnoreCase)) {
    throw 'ApiBaseUrl must be https.'
}
if ($EnrollmentKey.Trim().Length -lt 32) {
    throw 'EnrollmentKey must be at least 32 characters (the server ignores shorter keys).'
}
foreach ($ca in $CaCertificate) {
    if (-not (Test-Path -LiteralPath $ca)) { throw "CA certificate not found: $ca" }
}
if (-not $OutputDir) { $OutputDir = Join-Path $repoRoot "artifacts\installer\$Version" }

$work = Join-Path $repoRoot "artifacts\installer-staging\$Version"
$stage = Join-Path $work 'app'
Remove-Item -Recurse -Force $work -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force $stage, $OutputDir | Out-Null

try {
    Write-Host '== Building Rust agent (release)'
    cargo build --manifest-path (Join-Path $repoRoot 'native\Cargo.toml') -p hive-agent --release --locked
    if ($LASTEXITCODE -ne 0) { throw 'cargo build failed' }

    Write-Host '== Publishing Hive.App'
    dotnet publish (Join-Path $repoRoot 'src\Hive.App\Hive.App.csproj') -c Release -p:Platform=x64 -r win-x64 `
        --self-contained true -p:Version=$Version -o $stage -nologo -v q
    if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed' }

    New-Item -ItemType Directory -Force (Join-Path $stage 'agent'), (Join-Path $stage 'provisioning') | Out-Null
    Copy-Item (Join-Path $repoRoot 'native\target\release\hive-agent.exe') (Join-Path $stage 'agent\hive-agent.exe')
    $i = 0
    foreach ($ca in $CaCertificate) {
        Copy-Item -LiteralPath $ca (Join-Path $stage "provisioning\lab-ca-$i.crt"); $i++
    }
    [ordered]@{
        ApiBaseUrl    = $ApiBaseUrl.TrimEnd('/')
        SiteId        = $SiteId
        EnrollmentKey = $EnrollmentKey.Trim()
        RemoteDesktopSids = @($RemoteDesktopSid)
    } | ConvertTo-Json | Set-Content (Join-Path $stage 'provisioning\lab-provisioning.json') -Encoding utf8

    Write-Host '== Packing with Velopack'
    Push-Location $repoRoot
    try {
        dotnet tool restore | Out-Null
        dotnet vpk pack --packId CordonHive --packVersion $Version --packDir $stage --mainExe Hive.App.exe `
            --packTitle 'Cordon Hive' --packAuthors 'Cordon' --msi --instLocation PerMachine `
            --shortcuts StartMenuRoot --outputDir $OutputDir
        if ($LASTEXITCODE -ne 0) { throw 'vpk pack failed' }
    }
    finally { Pop-Location }
}
finally {
    # The staging copy holds the enrollment key in plain text; the packages in OutputDir are what ship.
    Remove-Item -Recurse -Force $work -ErrorAction SilentlyContinue
}

Write-Host "== Done: $OutputDir"
Get-ChildItem $OutputDir | Format-Table Name, Length
