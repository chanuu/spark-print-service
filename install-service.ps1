# install-service.ps1
# Builds, publishes, and installs Spark Print Service as a Windows Service.
# Run as Administrator.

param(
    [string]$InstallPath = "C:\Program Files\SparkPrintService"
)

$ServiceName  = "SparkPrintService"
$DisplayName  = "Spark Print Service"
$Description  = "Socket-based POS thermal print server (WebSocket on port 5152)"
$ExePath      = Join-Path $InstallPath "SparkPrintService.exe"

# ── Build & publish ──────────────────────────────────────────────────────────

Write-Host "Publishing to $InstallPath ..."
dotnet publish "$PSScriptRoot\SparkPrintService.csproj" -c Release -o $InstallPath
if ($LASTEXITCODE -ne 0) { Write-Error "Build failed."; exit 1 }

# ── Remove existing service if present ──────────────────────────────────────

$existing = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if ($existing) {
    Write-Host "Stopping and removing existing service ..."
    Stop-Service -Name $ServiceName -Force -ErrorAction SilentlyContinue
    Start-Sleep -Seconds 2
    & sc.exe delete $ServiceName | Out-Null
    Start-Sleep -Seconds 2
}

# ── Install ──────────────────────────────────────────────────────────────────

Write-Host "Installing service ..."
New-Service -Name $ServiceName `
            -DisplayName $DisplayName `
            -Description $Description `
            -BinaryPathName "`"$ExePath`"" `
            -StartupType Automatic

Write-Host "Starting service ..."
Start-Service -Name $ServiceName

$svc = Get-Service -Name $ServiceName
Write-Host ""
Write-Host "Done!  Service status: $($svc.Status)"
Write-Host "  Dashboard : http://localhost:5152/dashboard"
Write-Host "  WebSocket : ws://localhost:5152/ws"
