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
function WaitRun($id) {
  foreach ($i in 1..90) { $s = (Call Get "/api/runs/$id").run.status; if ($s -eq 'Succeeded') { return }; Start-Sleep 1 }
  Call Get "/api/runs/$id" | ConvertTo-Json -Depth 6
  throw "Run $id ended as $s"
}
try {
  & "$PSScriptRoot\quick-start.ps1" -SqlServer '(localdb)\.\TockooShared' -ApiKey $key
  $path = (Get-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Services\Tockoo').ImagePath
  if ($path -ne "`"$env:ProgramFiles\Tockoo\Tockoo.Host.exe`"") { throw "The service path is not quoted correctly: $path" }
  $run = (Call Post '/api/dags/demo/runs' '{}').runId
  WaitRun $run
  foreach ($job in 'hello', 'report') { "$job said: " + (Call Get "/api/runs/$run/jobs/$job/logs?attempt=1&stream=stdout").content }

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
  Remove-Item "$env:ProgramFiles\Tockoo", 'C:\tockoo-demo' -Recurse -Force
  'Quick start test passed.'
}
catch {
  Get-WinEvent -FilterHashtable @{ LogName = 'Application'; StartTime = (Get-Date).AddMinutes(-10) } -MaxEvents 30 -ErrorAction SilentlyContinue | Where-Object ProviderName -match 'Tockoo|\.NET|LocalDB|MSSQL' | Format-List TimeCreated, Message | Out-String -Width 300
  throw
}
