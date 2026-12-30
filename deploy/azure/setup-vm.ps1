# Runs on the VM as SYSTEM. Installs what is missing (.NET SDK, SQL Server Express), then installs Tockoo with the quick start script, or
# upgrades it when it is there already. The output ends up in a public log, so it must never contain keys or addresses.
param(
  [Parameter(Mandatory)] [string] $Repository,
  [Parameter(Mandatory)] [string] $Commit,
  # Name and colour of the dashboard. Left out: stays as it is.
  [string] $Environment,
  [string] $Theme
)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue' # the progress bar makes downloads many times slower in Windows PowerShell
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
$work = Join-Path $env:SystemDrive 'tockoo-setup'
if (Test-Path $work) { Remove-Item $work -Recurse -Force }
New-Item -ItemType Directory $work | Out-Null
try {
  Write-Output "Downloading Tockoo $Commit"
  Invoke-WebRequest "https://github.com/$Repository/archive/$Commit.zip" -OutFile "$work\source.zip" -UseBasicParsing
  Expand-Archive "$work\source.zip" "$work\s"
  $source = (Get-ChildItem "$work\s" -Directory)[0].FullName

  Write-Output 'Checking the .NET SDK'
  $dotnet = Join-Path $env:ProgramFiles 'dotnet'
  Invoke-WebRequest 'https://dot.net/v1/dotnet-install.ps1' -OutFile "$work\dotnet-install.ps1" -UseBasicParsing
  & "$work\dotnet-install.ps1" -JSonFile "$source\global.json" -InstallDir $dotnet *> "$work\dotnet.log"
  $env:PATH = "$dotnet;$env:PATH"
  $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'; $env:DOTNET_NOLOGO = '1'
  # The download has no Git history, so tell the build which commit it is. It becomes part of the version number.
  $env:SourceRevisionId = $Commit

  if (-not (Get-Service 'MSSQL$SQLEXPRESS' -ErrorAction SilentlyContinue)) {
    Write-Output 'Installing SQL Server Express'
    $exe = "$work\sql-express.exe"
    Invoke-WebRequest 'https://go.microsoft.com/fwlink/p/?linkid=2216019' -OutFile $exe -UseBasicParsing
    $sig = Get-AuthenticodeSignature $exe
    if ($sig.Status -ne 'Valid' -or $sig.SignerCertificate.Subject -notmatch 'O=Microsoft Corporation') { throw 'The SQL Server download is not signed by Microsoft.' }
    $p = Start-Process $exe "/ACTION=Download /MEDIATYPE=Core /MEDIAPATH=$work\media /QUIET" -Wait -PassThru
    if ($p.ExitCode) { throw "Downloading SQL Server failed (exit code $($p.ExitCode))." }
    $package = (Get-ChildItem "$work\media" -Filter 'SQLEXPR*.exe')[0].FullName
    $p = Start-Process $package "/q /x:$work\sql" -Wait -PassThru
    if ($p.ExitCode) { throw "Unpacking SQL Server failed (exit code $($p.ExitCode))." }
    $install = '/Q /ACTION=Install /IACCEPTSQLSERVERLICENSETERMS /FEATURES=SQLEngine /INSTANCENAME=SQLEXPRESS /SQLSYSADMINACCOUNTS="NT AUTHORITY\SYSTEM" "BUILTIN\Administrators" /TCPENABLED=0 /UPDATEENABLED=False'
    foreach ($try in 1..2) {
      $p = Start-Process "$work\sql\setup.exe" $install -Wait -PassThru
      if ($p.ExitCode -in 0, 3010) { break }
      Write-Output "Installing SQL Server failed (exit code $($p.ExitCode))."
      Get-ChildItem "$env:ProgramFiles\Microsoft SQL Server\*\Setup Bootstrap\Log\Summary.txt" | Select-String 'Exit message|Error description' | ForEach-Object { $_.Line.Trim() } | Select-Object -Unique -First 6
      # The usual reason that a fresh SQL Server cannot start is a disk that reports sectors over 4096 bytes.
      fsutil fsinfo sectorinfo C: | Select-String 'PhysicalBytesPerSector' | ForEach-Object { $_.Line.Trim() }
      # Keep nothing half installed: the next deployment would take it for a working SQL Server.
      Start-Process "$work\sql\setup.exe" '/Q /ACTION=Uninstall /FEATURES=SQLEngine /INSTANCENAME=SQLEXPRESS' -Wait
      if ($try -eq 2) { throw 'SQL Server could not be installed.' }
      Write-Output 'Trying again'
    }
  }

  $desktop = [Environment]::GetFolderPath('CommonDesktopDirectory')
  if (Get-Service Tockoo -ErrorAction SilentlyContinue) {
    Write-Output 'Upgrading Tockoo'
    dotnet publish "$source\src\Tockoo.Host" -c Release -r win-x64 --self-contained -o "$work\publish" --nologo -v quiet
    if ($LASTEXITCODE) { throw 'The build failed.' }
    & "$source\deploy\windows-service\install.ps1" -Source "$work\publish" *> "$work\install.log"
  }
  else {
    Write-Output 'Installing Tockoo'
    $bytes = New-Object byte[] 24
    $rng = [Security.Cryptography.RandomNumberGenerator]::Create(); $rng.GetBytes($bytes); $rng.Dispose()
    $key = -join ($bytes | ForEach-Object { $_.ToString('x2') })
    & "$source\deploy\windows-service\quick-start.ps1" -SqlServer 'localhost\SQLEXPRESS' -ApiKey $key *> "$work\install.log"
    $file = "$desktop\Tockoo sign-in key.txt"
    New-Item $file -ItemType File -Force | Out-Null
    icacls $file /inheritance:r /grant:r '*S-1-5-32-544:F' '*S-1-5-18:F' | Out-Null
    if ($LASTEXITCODE) { throw 'Could not protect the key file.' }
    Set-Content $file "Dashboard: http://localhost:5480`r`nSign in with: $key"
    Set-Content "$desktop\Tockoo dashboard.url" "[InternetShortcut]`r`nURL=http://localhost:5480"
  }

  if (Test-Path "$source\deploy\azure\update.ps1") {
    $tools = "$env:ProgramFiles\Tockoo Updater"
    New-Item -ItemType Directory -Force $tools | Out-Null
    Copy-Item "$source\deploy\azure\update.ps1" $tools -Force
    if (Test-Path "$source\deploy\windows-service\set-appearance.ps1") {
      Copy-Item "$source\deploy\windows-service\set-appearance.ps1" $tools -Force
      $appearance = @{}
      if ($Environment) { $appearance.Environment = $Environment }
      if ($Theme) { $appearance.Theme = $Theme }
      if ($appearance.Count) { & "$tools\set-appearance.ps1" @appearance }
    }
    $links = @{ 'Update Tockoo' = 'update.ps1' }
    if (Test-Path "$source\deploy\windows-service\telemetry.ps1") {
      Copy-Item "$source\deploy\windows-service\telemetry.ps1" $tools -Force
      $links['Tockoo telemetry'] = 'telemetry.ps1'
    }
    foreach ($name in $links.Keys) {
      $link = (New-Object -ComObject WScript.Shell).CreateShortcut("$desktop\$name.lnk")
      $link.TargetPath = "$env:SystemRoot\System32\WindowsPowerShell\v1.0\powershell.exe"
      $link.Arguments = "-NoProfile -ExecutionPolicy Bypass -File `"$tools\$($links[$name])`""
      $link.Save()
    }
    # Give an older installation the examples added since, once. The copy in the tools folder remembers that, so deleted examples stay deleted.
    if (Test-Path "$source\samples\quick-start\sales.json") {
      $dag = "$env:ProgramFiles\Tockoo\dags\sales.json"
      if (-not (Test-Path "$tools\sales.json") -and -not (Test-Path $dag) -and (Test-Path 'C:\tockoo-demo')) {
        Copy-Item "$source\samples\quick-start\step.bat" 'C:\tockoo-demo'
        Copy-Item "$source\samples\quick-start\sales.json" $dag
      }
      Copy-Item "$source\samples\quick-start\sales.json" $tools -Force
    }
  }

  foreach ($i in 1..90) {
    try { if ((Invoke-WebRequest 'http://localhost:5480/health/ready' -UseBasicParsing -TimeoutSec 5).StatusCode -eq 200) { break } } catch { }
    if ($i -eq 90) { throw 'Tockoo did not become ready.' }
    Start-Sleep 1
  }
  Remove-Item $work -Recurse -Force
  # The workflow looks for this line, because Azure reports a failed script as a success.
  Write-Output 'TOCKOO-READY'
}
catch {
  Write-Output "FAILED: $_"
  Write-Output "Details are on the VM in $work and in the Application event log."
  throw
}
