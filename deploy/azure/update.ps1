# Updates Tockoo on this machine to the newest build of main that passed all its tests. The desktop shortcut "Update Tockoo" runs this.
param(
  # Installs exactly this commit instead of looking up the newest tested one.
  [string] $Commit,
  # Asks nothing and does not wait at the end.
  [switch] $Quiet,
  # Shown in the dashboard to tell installations apart, for example -Environment PROD -Theme red.
  [ValidatePattern('^[\w .-]{0,30}$')] [string] $Environment,
  [ValidateSet('default', 'blue', 'green', 'teal', 'orange', 'red', 'purple', 'black')] [string] $Theme
)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
$repository = 'hollmat1/Tockoo'

$me = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $me.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
  $line = "-NoProfile -ExecutionPolicy Bypass -File `"$PSCommandPath`""
  foreach ($name in 'Commit', 'Environment', 'Theme') { if ($PSBoundParameters[$name]) { $line += " -$name `"$($PSBoundParameters[$name])`"" } }
  Start-Process powershell.exe $line -Verb RunAs
  return
}

function Get-InstalledCommit {
  $version = (Get-Item "$env:ProgramFiles\Tockoo\Tockoo.Host.exe").VersionInfo.ProductVersion
  if ($version -match '\+([0-9a-f]{40})') { $Matches[1] }
}
function Read-GitHub($path) {
  $headers = @{ Accept = 'application/vnd.github+json' }
  if ($env:GITHUB_TOKEN) { $headers.Authorization = "Bearer $env:GITHUB_TOKEN" }
  Invoke-RestMethod "https://api.github.com/repos/$repository/$path" -Headers $headers
}

$failed = $false
$temp = $null
try {
  $installed = Get-InstalledCommit
  Write-Output "Installed: $(if ($installed) { $installed.Substring(0, 7) } else { 'unknown (an older build)' })"
  $update = $true
  if (-not $Commit) {
    $run = @((Read-GitHub 'actions/workflows/ci.yml/runs?branch=main&event=push&status=success&per_page=1').workflow_runs)[0]
    if (-not $run) { throw 'GitHub lists no tested build.' }
    $Commit = $run.head_sha
    Write-Output "Newest tested build: $($Commit.Substring(0, 7)), $($run.display_title)"
    # Never go back: the workflow may have installed something newer whose tests have not finished.
    if ($installed -and (Read-GitHub "compare/$installed...$Commit").status -in 'identical', 'behind') { $update = $false }
  }
  if (-not $update) { Write-Output 'Tockoo is up to date.' }
  elseif (-not $Quiet -and (Read-Host 'Tockoo restarts during the update, which interrupts running jobs. Update now? (y/n)') -notmatch '^\s*y') {
    Write-Output 'Nothing was changed.'
  }
  else {
    Write-Output 'Updating. This takes a few minutes.'
    # The new build brings its own setup script. Program Files keeps it out of reach of other users until it has run.
    $temp = Join-Path $PSScriptRoot "setup-$([guid]::NewGuid().ToString('N')).ps1"
    Invoke-WebRequest "https://raw.githubusercontent.com/$repository/$Commit/deploy/azure/setup-vm.ps1" -OutFile $temp -UseBasicParsing
    & $temp -Repository $repository -Commit $Commit
    if ((Get-InstalledCommit) -ne $Commit) { throw 'The new build was not installed.' }
    Write-Output "Tockoo is now at $($Commit.Substring(0, 7))."
  }
  $appearance = @{}
  foreach ($name in 'Environment', 'Theme') { if ($PSBoundParameters.ContainsKey($name)) { $appearance[$name] = $PSBoundParameters[$name] } }
  if ($appearance.Count) {
    & "$env:ProgramFiles\Tockoo Updater\set-appearance.ps1" @appearance
    Write-Output 'The name and colour are set. Reload the dashboard.'
  }
}
catch {
  $failed = $true
  Write-Output "The update failed: $_"
  # A failure half way can leave the service stopped.
  Start-Service Tockoo -ErrorAction SilentlyContinue
  Write-Output "The Tockoo service is $((Get-Service Tockoo -ErrorAction SilentlyContinue).Status). It is safe to try again."
}
finally { if ($temp) { Remove-Item $temp -Force -ErrorAction SilentlyContinue } }
if (-not $Quiet) { Read-Host 'Press Enter to close' | Out-Null }
if ($failed) { exit 1 }
