<#
.SYNOPSIS
  Shows what Tockoo is doing (traces, logs and metrics) in the free Aspire dashboard on this machine. Leave the window open while you look.
  The first time, it installs the dashboard, turns telemetry on and restarts Tockoo.
.EXAMPLE
  ./deploy/windows-service/telemetry.ps1
  ./deploy/windows-service/telemetry.ps1 -Off      # stop sending telemetry
#>
param(
  [switch] $Off,
  # Asks nothing and opens no browser.
  [switch] $Quiet
)
$ErrorActionPreference = 'Stop'
$version = '17.0.2'
$tool = "$env:ProgramFiles\Tockoo Telemetry"
$url = 'http://localhost:18888'

$me = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $me.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
  $line = "-NoProfile -ExecutionPolicy Bypass -File `"$PSCommandPath`""
  if ($Off) { $line += ' -Off' }
  Start-Process powershell.exe $line -Verb RunAs
  return
}

# Changes the service's settings when they differ, and restarts it. Returns false when the user says no.
function Set-Telemetry([string] $mode) {
  $file = "$env:ProgramFiles\Tockoo\appsettings.Production.json"
  $settings = [IO.File]::ReadAllText($file) | ConvertFrom-Json
  $now = if ($settings.Telemetry.Mode) { $settings.Telemetry.Mode } else { 'None' }
  if ($now -eq $mode) { return $true }
  if ($now -notin 'None', 'Otlp') { throw "Tockoo already sends its telemetry elsewhere (Telemetry:Mode is $now). Change that in $file first." }
  if (-not $Quiet -and (Read-Host 'Tockoo has to restart for this, which interrupts running jobs. Go on? (y/n)') -notmatch '^\s*y') { return $false }
  $settings | Add-Member -Force Telemetry ([pscustomobject]@{ Mode = $mode; OtlpEndpoint = 'http://localhost:4318' })
  # Adds the link "Open trace" to every run in Tockoo's own dashboard.
  $link = if ($mode -eq 'Otlp') { "$url/traces/detail/{traceId}" } else { $null }
  $ui = if ($settings.Ui) { $settings.Ui } else { [pscustomobject]@{} }
  $ui | Add-Member -Force TraceUrlTemplate $link
  $settings | Add-Member -Force Ui $ui
  Copy-Item $file "$file.bak" -Force
  $settings | ConvertTo-Json -Depth 20 | Set-Content $file -Encoding UTF8
  Restart-Service Tockoo
  return $true
}

try {
  if ($Off) {
    if (Set-Telemetry 'None') { Write-Host 'Tockoo no longer sends telemetry.' }
    if (-not $Quiet) { Read-Host 'Press Enter to close' | Out-Null }
    return
  }
  # The Azure VM has .NET in its usual folder, but not on the PATH.
  if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) { $env:PATH = "$env:ProgramFiles\dotnet;$env:PATH" }
  $env:DOTNET_ROOT = Split-Path (Get-Command dotnet).Source
  $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'; $env:DOTNET_NOLOGO = '1'
  $env:ASPIRE_CLI_TELEMETRY_OPTOUT = 'true'; $env:ASPIRE_DASHBOARD_TELEMETRY_OPTOUT = 'true'
  # Depending on the package, .NET installs a tool as .exe or as .cmd.
  function Find-Aspire { Get-Item "$tool\aspire.exe", "$tool\aspire.cmd" -ErrorAction SilentlyContinue | Select-Object -First 1 }
  if (-not (Find-Aspire)) {
    Write-Host 'Installing the Aspire dashboard'
    dotnet tool install Aspire.Cli --version $version --tool-path $tool | Out-Host
    if ($LASTEXITCODE -or -not (Find-Aspire)) { throw 'Could not install the Aspire dashboard.' }
  }
  if (-not (Set-Telemetry 'Otlp')) { Write-Host 'Nothing was changed.'; return }

  Write-Host "The telemetry dashboard is at $url. It holds what arrives while this window is open. Close the window to stop it." -ForegroundColor Green
  if (-not $Quiet) {
    $null = Start-Job { param($url)
      foreach ($i in 1..60) { try { $null = Invoke-WebRequest $url -UseBasicParsing -TimeoutSec 5; Start-Process $url; return } catch { Start-Sleep 1 } }
    } -ArgumentList $url
  }
  # Only this machine can reach these addresses, so no sign-in is needed.
  & (Find-Aspire).FullName dashboard run --allow-anonymous --frontend-url $url --otlp-http-url http://localhost:4318 --otlp-grpc-url http://localhost:4317 --non-interactive --nologo
  if ($LASTEXITCODE) { throw "The dashboard stopped (exit code $LASTEXITCODE). Is it already open in another window?" }
}
catch {
  if ($Quiet) { throw }
  Write-Host "Failed: $_" -ForegroundColor Red
  Read-Host 'Press Enter to close' | Out-Null
}
