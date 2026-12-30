# Follows docs/quick-start.md on a disposable machine such as CI: install, run the demo, add a schedule, uninstall.
$ErrorActionPreference = 'Stop'
# The service account cannot use the current user's private LocalDB, so share it under a public name.
sqllocaldb start MSSQLLocalDB
sqllocaldb share MSSQLLocalDB TockooShared
sqllocaldb stop MSSQLLocalDB
sqllocaldb start MSSQLLocalDB
"PowerShell $($PSVersionTable.PSVersion)"
$key = 'quick-start-key'
function Call($method, $path, $body) { Invoke-RestMethod "http://localhost:5480$path" -Method $method -Headers @{ 'X-Api-Key' = $key; 'Idempotency-Key' = [guid]::NewGuid().ToString() } -ContentType 'application/json' -Body $body }
function WaitRun($id, $status = 'Succeeded') {
  foreach ($i in 1..90) { $s = (Call Get "/api/runs/$id").run.status; if ($s -eq $status) { return }; Start-Sleep 1 }
  Call Get "/api/runs/$id" | ConvertTo-Json -Depth 6
  throw "Run $id ended as $s"
}
try {
  & "$PSScriptRoot\quick-start.ps1" -SqlServer '(localdb)\.\TockooShared' -ApiKey $key -Environment 'QA 1' -Theme purple
  function Look { (Invoke-WebRequest 'http://localhost:5480/environment.js' -UseBasicParsing).Content }
  if ((Look) -notmatch '"environment":"QA 1","theme":"purple"') { throw "The installer did not set the name and colour: $(Look)" }
  $path = (Get-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Services\Tockoo').ImagePath
  if ($path -ne "`"$env:ProgramFiles\Tockoo\Tockoo.Host.exe`"") { throw "The service path is not quoted correctly: $path" }
  $run = (Call Post '/api/dags/demo/runs' '{}').runId
  WaitRun $run
  foreach ($job in 'hello', 'report') { "$job said: " + (Call Get "/api/runs/$run/jobs/$job/logs?attempt=1&stream=stdout").content }

  # The larger example, first as delivered and then with the report's dependency on the weather made hard.
  function RunSales($status, $expected) {
    $id = (Call Post '/api/dags/sales/runs' '{}').runId
    WaitRun $id $status
    $got = ((Call Get "/api/runs/$id").jobs | Sort-Object jobId | ForEach-Object { "$($_.jobId)=$($_.status)" }) -join ' '
    "sales: $got"
    if ($got -ne $expected) { throw "Expected: $expected" }
  }
  RunSales 'CompletedWithFailures' 'cleanup=Succeeded load=Succeeded orders=Succeeded rates=Succeeded report=Succeeded weather=Failed'
  $file = "$env:ProgramFiles\Tockoo\dags\sales.json"
  $text = [IO.File]::ReadAllText($file)
  [IO.File]::WriteAllText($file, $text.Replace('"revision": "1"', '"revision": "2"').Replace('{ "jobId": "weather", "type": "soft" }', '{ "jobId": "weather" }'))
  # The follower from the guide, copied out of it.
  $guide = [IO.File]::ReadAllText("$PSScriptRoot\..\..\docs\quick-start.md")
  $follower = [regex]::Match($guide, '(?s)```json\s+(\{\s+"dagId": "after-sales".*?)```').Groups[1].Value
  if (-not $follower) { throw 'The guide has no after-sales example.' }
  [IO.File]::WriteAllText("$env:ProgramFiles\Tockoo\dags\after-sales.json", $follower)
  Start-Sleep 35 # until the changed files have been noticed
  RunSales 'Failed' 'cleanup=Blocked load=Succeeded orders=Succeeded rates=Succeeded report=Blocked weather=Failed'
  foreach ($i in 1..30) {
    $after = @((Call Get '/api/runs?dagId=after-sales').items)
    if ($after.Count) { break }
    if ($i -eq 30) { throw 'after-sales did not start after sales.' }
    Start-Sleep 1
  }
  WaitRun $after[0].runId
  "after-sales was started by: $($after[0].createdBy)"

  # The telemetry viewer, as its window would show it.
  $viewer = Start-Process powershell.exe "-NoProfile -ExecutionPolicy Bypass -File `"$PSScriptRoot\telemetry.ps1`" -Quiet" -PassThru -NoNewWindow -RedirectStandardOutput viewer.txt -RedirectStandardError viewer-errors.txt
  foreach ($i in 1..120) {
    try { if ((Invoke-WebRequest 'http://localhost:18888' -UseBasicParsing -TimeoutSec 5).StatusCode -eq 200) { break } } catch { }
    if ($i -eq 120 -or $viewer.HasExited) { Get-Content viewer.txt, viewer-errors.txt; throw 'The telemetry dashboard did not start.' }
    Start-Sleep 1
  }
  if ((Call Get '/api/session').traceUrlTemplate -notlike 'http://localhost:18888/*') { throw 'Runs do not link to their trace.' }
  $run = (Call Post '/api/dags/demo/runs' '{}').runId
  WaitRun $run
  foreach ($i in 1..30) {
    $spans = (Invoke-WebRequest 'http://localhost:18888/api/telemetry/spans' -UseBasicParsing).Content
    if ($spans.Contains('job.execute report') -and $spans.Contains($run)) { 'The run is in the telemetry dashboard.'; break }
    if ($i -eq 30) { throw 'The run did not reach the telemetry dashboard.' }
    Start-Sleep 1
  }
  if ((Look) -notmatch '"environment":"QA 1","theme":"purple"') { throw 'Turning on telemetry lost the name and colour.' }
  taskkill /T /F /PID $viewer.Id | Out-Null
  & "$PSScriptRoot\telemetry.ps1" -Off -Quiet
  foreach ($i in 1..60) { try { if ((Call Get '/api/session').traceUrlTemplate) { throw 'Telemetry is still on.' }; break } catch { if ($i -eq 60) { throw }; Start-Sleep 1 } }

  # A new colour shows without a restart, and the name stays.
  function ServiceProcess { (Get-CimInstance Win32_Service -Filter "Name='Tockoo'").ProcessId }
  $before = ServiceProcess
  & "$PSScriptRoot\set-appearance.ps1" -Theme red
  foreach ($i in 1..15) { if ((Look) -match '"environment":"QA 1","theme":"red"') { break }; Start-Sleep 1; if ($i -eq 15) { throw "The colour did not change: $(Look)" } }
  $after = ServiceProcess
  if (-not $before -or $after -ne $before) { throw "The service was restarted: process $before became $after." }
  'The name and colour work.'

  $file = "$env:ProgramFiles\Tockoo\dags\demo.json"
  $text = [IO.File]::ReadAllText($file)
  [IO.File]::WriteAllText($file, $text.Replace('"revision": "1",', '"revision": "2", "schedule": { "cron": "* * * * *", "timeZone": "Europe/London" },'))
  foreach ($i in 1..130) {
    $scheduled = @((Call Get '/api/runs?dagId=demo').items | Where-Object createdBy -eq 'schedule')
    if ($scheduled.Count) { break }
    Start-Sleep 1
    if ($i -eq 130) { throw 'The schedule did not start a run.' }
  }
  WaitRun $scheduled[-1].runId
  "Scheduled for $($scheduled[-1].scheduledForUtc), started $($scheduled[-1].createdUtc)"

  Stop-Service Tockoo
  sc.exe delete Tockoo
  Remove-Item "$env:ProgramFiles\Tockoo", 'C:\tockoo-demo', "$env:ProgramFiles\Tockoo Telemetry" -Recurse -Force
  'Quick start test passed.'
}
catch {
  Get-WinEvent -FilterHashtable @{ LogName = 'Application'; StartTime = (Get-Date).AddMinutes(-10) } -MaxEvents 30 -ErrorAction SilentlyContinue | Where-Object ProviderName -match 'Tockoo|\.NET|LocalDB|MSSQL' | Format-List TimeCreated, Message | Out-String -Width 300
  throw
}
