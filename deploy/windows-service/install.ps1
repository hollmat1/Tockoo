<#
.SYNOPSIS
  Installs or upgrades Tockoo as a Windows service. Run elevated.
.EXAMPLE
  dotnet publish src/Tockoo.Host -c Release -r win-x64 --self-contained -o publish
  ./install.ps1 -Source publish -Account 'CONTOSO\svc-tockoo$'      # group managed service account
  ./install.ps1 -Source publish -Environment PROD -Theme red                # name and colour of the dashboard
#>
param(
  [Parameter(Mandatory)] [string] $Source,
  [string] $InstallDir = "$env:ProgramFiles\Tockoo",
  [string] $ServiceName = 'Tockoo',
  # A group managed service account ends in $ and needs no password. The default is a local virtual account.
  [string] $Account = "NT SERVICE\$ServiceName",
  [switch] $NoStart,
  # Shown in the dashboard to tell installations apart, for example -Environment PROD -Theme red.
  [ValidatePattern('^[\w .-]{0,30}$')] [string] $Environment,
  [ValidateSet('default', 'blue', 'green', 'teal', 'orange', 'red', 'purple', 'black')] [string] $Theme
)
$ErrorActionPreference = 'Stop'

$appearance = @{}
foreach ($name in 'Environment', 'Theme') { if ($PSBoundParameters.ContainsKey($name)) { $appearance[$name] = $PSBoundParameters[$name] } }
$kept = Test-Path "$InstallDir\appsettings.Production.json"
# Before anything stops, so that settings that cannot be read leave a running service alone.
if ($kept -and $appearance.Count) { & "$PSScriptRoot\set-appearance.ps1" -InstallDir $InstallDir @appearance }

$service = Get-Service $ServiceName -ErrorAction SilentlyContinue
if ($service) { Stop-Service $ServiceName; $service.WaitForStatus('Stopped', '00:02:00') }

New-Item -ItemType Directory -Force $InstallDir, "$InstallDir\state", "$InstallDir\dags" | Out-Null
# Machine-specific settings are kept on upgrade.
Copy-Item "$Source\*" $InstallDir -Recurse -Force -Exclude 'appsettings.Production.json'
if (-not (Test-Path "$InstallDir\appsettings.Production.json") -and (Test-Path "$Source\appsettings.Production.json")) {
  Copy-Item "$Source\appsettings.Production.json" $InstallDir
}
if (-not $kept -and $appearance.Count) { & "$PSScriptRoot\set-appearance.ps1" -InstallDir $InstallDir @appearance }

if (-not $service) {
  # The path has spaces, so the service needs it quoted. Start-Process passes this line on exactly as written, whereas the versions of
  # PowerShell each treat inner quotes differently.
  $line = 'create "{0}" binPath= "\"{1}\Tockoo.Host.exe\"" start= delayed-auto obj= "{2}" DisplayName= "Tockoo scheduler"' -f $ServiceName, $InstallDir, $Account
  $sc = Start-Process sc.exe -ArgumentList $line -Wait -PassThru -NoNewWindow
  if ($sc.ExitCode) { throw "Could not create the service (sc.exe exit code $($sc.ExitCode))." }
  sc.exe failure $ServiceName reset= 86400 actions= restart/5000/restart/30000/restart/60000 | Out-Null
  sc.exe failureflag $ServiceName 1 | Out-Null
}
# Only the service account, administrators and SYSTEM may read settings; the service may write only its own data folders.
icacls $InstallDir /inheritance:r /grant:r '*S-1-5-32-544:(OI)(CI)F' '*S-1-5-18:(OI)(CI)F' | Out-Null
if ($LASTEXITCODE) { throw 'Could not set permissions.' }
# LocalSystem is covered by the SYSTEM entry above, and icacls does not know it by that name.
if ($Account -ne 'LocalSystem') {
  foreach ($grant in @($InstallDir, 'RX'), @("$InstallDir\state", 'M'), @("$InstallDir\dags", 'M')) {
    icacls $grant[0] /grant "${Account}:(OI)(CI)$($grant[1])" | Out-Null
    if ($LASTEXITCODE) { throw "Could not give $Account access to $($grant[0])." }
  }
}

if (-not $NoStart) { Start-Service $ServiceName; Get-Service $ServiceName }
