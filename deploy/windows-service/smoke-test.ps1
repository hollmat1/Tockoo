# Installs the real service, runs a batch job through its API, stops it and removes it. Meant for disposable machines such as CI.
$ErrorActionPreference = 'Stop'
$root = Resolve-Path "$PSScriptRoot/../.."
$pub = "$env:RUNNER_TEMP\publish"; $jobs = "$env:RUNNER_TEMP\jobs"; $dir = "$env:RUNNER_TEMP\Tockoo"
dotnet publish "$root/src/Tockoo.Host" -c Release -r win-x64 --self-contained -o $pub
if ($LASTEXITCODE) { throw 'publish failed' }
New-Item -ItemType Directory -Force $jobs | Out-Null
Set-Content "$jobs\hello.bat" "@echo off`r`necho hello from %USERNAME%"
# A service account cannot use the runner user's private LocalDB, so share it under a public name.
sqllocaldb start MSSQLLocalDB
sqllocaldb share MSSQLLocalDB TockooShared
sqllocaldb stop MSSQLLocalDB; sqllocaldb start MSSQLLocalDB
$cs = 'Server=(localdb)\MSSQLLocalDB;Integrated Security=true'
function Sql($q) { $c = [System.Data.SqlClient.SqlConnection]::new($cs); $c.Open(); $k = $c.CreateCommand(); $k.CommandText = $q; $k.ExecuteNonQuery() | Out-Null; $c.Close() }
Sql "IF DB_ID('TockooSmoke') IS NULL CREATE DATABASE TockooSmoke"
Sql "IF SUSER_ID('NT AUTHORITY\SYSTEM') IS NULL CREATE LOGIN [NT AUTHORITY\SYSTEM] FROM WINDOWS"
Sql "ALTER SERVER ROLE sysadmin ADD MEMBER [NT AUTHORITY\SYSTEM]"
$key = 'smoke-test-key'
$hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($key)))
@{
  Urls = 'http://127.0.0.1:5480'
  ConnectionStrings = @{ SchedulerSql = 'Server=(localdb)\.\TockooShared;Integrated Security=true;Database=TockooSmoke' }
  Node = @{ Id = 'smoke'; Policy = @{ AllowedRoots = @($jobs) } }
  Auth = @{ Mode = 'ApiKey'; AllowInsecureHttp = $true; ApiKeys = @(@{ Name = 'ci'; KeySha256 = $hash; Role = 'Admin' }) }
} | ConvertTo-Json -Depth 6 | Set-Content "$pub\appsettings.Production.json"
try {
  # The default virtual account: checks that the service and its folder permissions can be set up.
  & "$PSScriptRoot/install.ps1" -Source $pub -InstallDir "$env:RUNNER_TEMP\TockooDefault" -NoStart
  sc.exe delete Tockoo | Out-Null
  & "$PSScriptRoot/install.ps1" -Source $pub -InstallDir $dir -Account 'LocalSystem'
  $base = 'http://127.0.0.1:5480'
  function Call($method, $path, $body) { Invoke-RestMethod "$base$path" -Method $method -Headers @{ 'X-Api-Key' = $key; 'Idempotency-Key' = [guid]::NewGuid().ToString() } -ContentType 'application/json' -Body $body }
  foreach ($i in 1..60) { try { if ((Call Get '/api/nodes').Count -ge 1) { break } } catch {}; Start-Sleep 1; if ($i -eq 60) { throw 'The service did not become ready.' } }
  $dag = @{ dagId = 'smoke'; revision = '1'; jobs = @(@{ id = 'hello'; node = 'smoke'; executable = "$jobs\hello.bat" }) } | ConvertTo-Json -Depth 5
  Call Post '/api/dags' $dag | Out-Null
  Call Post '/api/dags/smoke/revisions/1/publish' '{}' | Out-Null
  $run = (Call Post '/api/dags/smoke/runs' '{}').runId
  foreach ($i in 1..60) { $status = (Call Get "/api/runs/$run").run.status; if ($status -eq 'Succeeded') { break }; Start-Sleep 1; if ($i -eq 60) { throw "Run ended as $status" } }
  (Call Get "/api/runs/$run/jobs/hello/logs?attempt=1&stream=stdout").content
  if ((Invoke-WebRequest "$base/").Content -notmatch '<title>Tockoo') { throw 'The dashboard is not served by the service.' }
  Stop-Service Tockoo
  if ((Get-Service Tockoo).Status -ne 'Stopped') { throw 'The service did not stop.' }
  'Smoke test passed.'
}
catch {
  Get-WinEvent -FilterHashtable @{ LogName = 'Application'; StartTime = (Get-Date).AddMinutes(-10) } -MaxEvents 30 -ErrorAction SilentlyContinue | Where-Object ProviderName -match 'Tockoo|\.NET|LocalDB' | Format-List TimeCreated, Message | Out-String -Width 300
  throw
}
finally { Stop-Service Tockoo -ErrorAction SilentlyContinue; sc.exe delete Tockoo }
