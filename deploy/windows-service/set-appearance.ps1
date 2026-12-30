<#
.SYNOPSIS
  Gives an installed Tockoo a name such as DEV, TEST or PROD and a colour, so nobody mistakes one for another. Run elevated.
  No restart is needed: reload the dashboard in the browser. Everyone who can reach the sign-in page can see the name.
.EXAMPLE
  ./set-appearance.ps1 -Environment PROD -Theme red
  ./set-appearance.ps1 -Environment '' -Theme default      # back to the plain look
#>
param(
  # Left out: stays as it is. Empty: removed.
  [ValidatePattern('^[\w .-]{0,30}$')] [string] $Environment,
  [ValidateSet('default', 'blue', 'green', 'teal', 'orange', 'red', 'purple', 'black')] [string] $Theme,
  [string] $InstallDir = "$env:ProgramFiles\Tockoo"
)
$ErrorActionPreference = 'Stop'
$file = Join-Path $InstallDir appsettings.Production.json
$settings = if (Test-Path $file) { [IO.File]::ReadAllText($file) | ConvertFrom-Json } else { [pscustomobject]@{} }
$ui = if ($settings.Ui) { $settings.Ui } else { [pscustomobject]@{} }
if ($PSBoundParameters.ContainsKey('Environment')) { $ui | Add-Member -Force Environment $Environment }
if ($PSBoundParameters.ContainsKey('Theme')) { $ui | Add-Member -Force Theme $Theme }
$settings | Add-Member -Force Ui $ui
$settings | ConvertTo-Json -Depth 20 | Set-Content $file -Encoding UTF8
