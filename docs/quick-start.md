# Quick start

Installs Tockoo as a Windows service on one machine, runs two small jobs and shows them in the dashboard. Allow about 15 minutes, most of it downloads.

## 1. Get ready

You need a Windows PC or server with an Intel or AMD processor (SQL Server does not support ARM), and administrator rights. Skip what you already have:

```powershell
winget install Git.Git
winget install Microsoft.DotNet.SDK.10
winget install Microsoft.SQLServer.2022.Express
```

## 2. Install

Open a **new** PowerShell window with *Run as administrator*:

```powershell
git clone https://github.com/hollmat1/Tockoo.git
cd Tockoo
Set-ExecutionPolicy -Scope Process Bypass        # allows the script in this window only
.\deploy\windows-service\quick-start.ps1 -SqlServer 'localhost\SQLEXPRESS'
```

For a SQL Server without an instance name, use `-SqlServer localhost`. It has to be on this machine, and your Windows account needs the right to create databases and logins. Whoever installed SQL Server normally has it.

The script creates a database, builds and installs the service, adds two demo jobs and ends with an address and a key:

```
Tockoo is running:  http://localhost:5480
Sign in with:       3f9c…
```

**Save the key.** It is shown only once.

## 3. Open the dashboard

Go to http://localhost:5480 on the same machine and sign in with the key.

- **Overview**: what is running, and every DAG (a set of jobs with their order)
- **History**: all earlier runs
- **Nodes**: the machines that can run jobs. You should see `NodeA` as *Online*.
- **Audit**: who did what

## 4. Run the demo

On the overview, choose **Start run** next to `demo`. The page shows `hello` running for about five seconds and then `report`, which waits for it. Select a job to see its output.

## 5. Put it on a schedule

Open the definition in an editor started as administrator:

```powershell
notepad "$env:ProgramFiles\Tockoo\dags\demo.json"
```

Change the revision and add a schedule below it:

```json
  "revision": "2",
  "schedule": { "cron": "*/5 * * * *", "timeZone": "Europe/London" },
```

Save. Within half a minute the overview shows the next start, every five minutes from now on. **Pause** next to the schedule stops it.

Always change `revision` when you change a DAG. A revision that has already run cannot be altered.

## 6. Run your own scripts

1. Put your `.bat`, `.cmd`, `.ps1` or `.exe` in `C:\tockoo-demo`. Programs elsewhere are refused until you add their folder to `Node:Policy:AllowedRoots` in `C:\Program Files\Tockoo\appsettings.Production.json` and run `Restart-Service Tockoo`.
2. Add a job to `demo.json`, or create another `.json` file beside it with its own `dagId`. [Define a DAG](../README.md#define-a-dag) lists every option.

Jobs run as the account `NT SERVICE\Tockoo`, not as you. Give that account access to any files they need. It cannot see your mapped drives.

## If something goes wrong

| You see | Do this |
|---|---|
| *Cannot connect to SQL Server* | Check the name with `Get-Service MSSQL*`. `MSSQL$SQLEXPRESS` means `localhost\SQLEXPRESS`; `MSSQLSERVER` means `localhost`. |
| *The service did not become ready* | Look in Event Viewer under Windows Logs, Application, for errors from Tockoo |
| A DAG does not appear | The JSON file has a mistake. The page or the event log names the file. |
| *has changed since it was first run* | Change `revision` in the file |
| A `.ps1` job fails with *running scripts is disabled* | As administrator: `Set-ExecutionPolicy RemoteSigned` |
| You lost the key | Run `& "$env:ProgramFiles\Tockoo\Tockoo.Host.exe" new-api-key`, put the new `KeySha256` in `appsettings.Production.json` and run `Restart-Service Tockoo` |

## Next steps

This setup is for one machine: the dashboard answers only on that machine and has one administrator key. For more machines, HTTPS and Windows sign-in, see [Operations](operations.md#install).

## Remove it

```powershell
Stop-Service Tockoo
sc.exe delete Tockoo
Remove-Item "$env:ProgramFiles\Tockoo", C:\tockoo-demo -Recurse
```

This deletes your DAG definitions too. The run history stays in the SQL Server database `Tockoo` until you drop it.
