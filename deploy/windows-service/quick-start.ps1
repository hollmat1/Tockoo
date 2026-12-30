<#
.SYNOPSIS
  Sets up Tockoo on this machine for a first try: database, service, sign-in key and two example DAGs. See docs/quick-start.md.
.EXAMPLE
  ./deploy/windows-service/quick-start.ps1 -SqlServer 'localhost\SQLEXPRESS'
#>
#Requires -RunAsAdministrator
param(
  # A SQL Server on this machine, where you may create databases and logins.
  [string] $SqlServer = 'localhost\SQLEXPRESS',
  [string] $Database = 'Tockoo',
  [int] $Port = 5480,
  # The key to sign in with. Leave it out to get a random one.
  [string] $ApiKey,
  # Shown in the dashboard to tell installations apart, for example -Environment PROD -Theme red.
  [ValidatePattern('^[\w .-]{0,30}$')] [string] $Environment,
  [ValidateSet('default', 'blue', 'green', 'teal', 'orange', 'red', 'purple', 'black')] [string] $Theme
)
$ErrorActionPreference = 'Stop'
$root = Resolve-Path "$PSScriptRoot\..\.."
$dir = "$env:ProgramFiles\Tockoo"
$scripts = 'C:\tockoo-demo'
$account = 'NT SERVICE\Tockoo'
if (Get-Service Tockoo -ErrorAction SilentlyContinue) { throw 'Tockoo is already installed. Use install.ps1 to upgrade it.' }
if (Test-Path "$dir\appsettings.Production.json") { throw "Settings of an earlier installation are still in $dir. Remove that folder first." }

function Sql($query, $db = 'master') {
  $c = New-Object System.Data.SqlClient.SqlConnection "Server=$SqlServer;Database=$db;Integrated Security=true;Connect Timeout=30"
  try { $c.Open() } catch { throw "Cannot connect to SQL Server '$SqlServer' as $env:USERNAME. $($_.Exception.InnerException.Message)" }
  try { $k = $c.CreateCommand(); $k.CommandText = $query; [void]$k.ExecuteNonQuery() } finally { $c.Close() }
}

Write-Host '1/5 Creating the database'
Sql "IF DB_ID('$Database') IS NULL CREATE DATABASE [$Database]"

Write-Host '2/5 Building (takes a few minutes the first time)'
$pub = Join-Path $env:TEMP 'tockoo-publish'
if (Test-Path $pub) { Remove-Item $pub -Recurse -Force }
dotnet publish "$root\src\Tockoo.Host" -c Release -r win-x64 --self-contained -o $pub --nologo -v quiet
if ($LASTEXITCODE) { throw 'The build failed.' }

Write-Host '3/5 Writing settings'
if (-not $ApiKey) {
  $bytes = New-Object byte[] 24
  $rng = [Security.Cryptography.RandomNumberGenerator]::Create(); $rng.GetBytes($bytes); $rng.Dispose()
  $ApiKey = -join ($bytes | ForEach-Object { $_.ToString('x2') })
}
$sha = [Security.Cryptography.SHA256]::Create()
$hash = -join ($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($ApiKey)) | ForEach-Object { $_.ToString('x2') })
@{
  Urls = "http://localhost:$Port"   # this machine only, so plain HTTP is acceptable
  ConnectionStrings = @{ SchedulerSql = "Server=$SqlServer;Database=$Database;Integrated Security=true;TrustServerCertificate=true" }
  Node = @{ Id = 'NodeA'; Policy = @{ AllowedRoots = @($scripts) } }
  Auth = @{ Mode = 'ApiKey'; AllowInsecureHttp = $true; ApiKeys = @(@{ Name = 'admin'; KeySha256 = $hash; Role = 'Admin' }) }
} | ConvertTo-Json -Depth 6 | Set-Content "$pub\appsettings.Production.json" -Encoding UTF8

Write-Host '4/5 Installing the service and the examples'
$appearance = @{}
foreach ($name in 'Environment', 'Theme') { if ($PSBoundParameters.ContainsKey($name)) { $appearance[$name] = $PSBoundParameters[$name] } }
& "$PSScriptRoot\install.ps1" -Source $pub -InstallDir $dir -NoStart @appearance
Remove-Item $pub -Recurse -Force
New-Item -ItemType Directory -Force $scripts | Out-Null
Copy-Item "$root\samples\quick-start\*.bat" $scripts
# Whoever can write here can run code as the service, so ordinary users may only read. The SIDs are Administrators, SYSTEM and Users.
icacls $scripts /inheritance:r /grant:r '*S-1-5-32-544:(OI)(CI)F' '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-545:(OI)(CI)RX' "${account}:(OI)(CI)RX" | Out-Null
if ($LASTEXITCODE) { throw "Could not set permissions on $scripts." }
Copy-Item "$root\samples\quick-start\*.json" "$dir\dags"
# Only possible now: Windows does not know the service's account before the service exists.
Sql "IF SUSER_ID('$account') IS NULL CREATE LOGIN [$account] FROM WINDOWS"
Sql "IF USER_ID('$account') IS NULL CREATE USER [$account] FOR LOGIN [$account]; ALTER ROLE db_owner ADD MEMBER [$account]" $Database

Write-Host '5/5 Starting'
Start-Service Tockoo
foreach ($i in 1..90) {
  try { if ((Invoke-WebRequest "http://localhost:$Port/health/ready" -UseBasicParsing -TimeoutSec 5).StatusCode -eq 200) { break } } catch { }
  if ($i -eq 90) { throw 'The service did not become ready. Event Viewer, Windows Logs, Application shows why.' }
  Start-Sleep 1
}
Write-Host ''
Write-Host "Tockoo is running:  http://localhost:$Port" -ForegroundColor Green
Write-Host "Sign in with:       $ApiKey" -ForegroundColor Green
Write-Host 'Keep this key. It is not stored anywhere and cannot be shown again.'
