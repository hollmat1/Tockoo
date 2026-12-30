# Quick start

Installs Tockoo as a Windows service on one machine, runs two example DAGs and shows them in the dashboard. Allow about 15 minutes, most of it downloads.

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

To give the dashboard a name and a colour, add for example `-Environment DEV -Theme green`. You can [change them later](operations.md#tell-installations-apart).

The script creates a database, builds and installs the service, adds two examples and ends with an address and a key:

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

## 5. Run the larger example

Start `sales` the same way. It takes about half a minute and stands in for a nightly sales report:

```mermaid
flowchart LR
  orders --> load
  rates --> load
  load --> report
  weather -. soft .-> report
  report -. soft .-> cleanup
```

| Job | What to look for |
|---|---|
| `orders`, `rates`, `weather` | They depend on nothing, so they start together. This machine runs two jobs at a time (`Node:MaxConcurrentCommands`), so the third waits a moment. |
| `rates` | Fails the first time on purpose. `retry` runs it again five seconds later and it succeeds. Select it to see both attempts. |
| `weather` | Fails for good, on purpose |
| `load` | **Hard** dependencies: starts only when `orders` and `rates` have both succeeded |
| `report` | Hard dependency on `load`, **soft** on `weather`: it waits for the weather to end, but runs even though it failed |
| `cleanup` | Soft dependency on `report`: runs whether the report worked or not. With `acceptSkipped` it also runs when someone skipped the report. |

The run ends as *Finished with failures*: one job failed, but nothing was held up by it.

**See what a hard dependency does.** Open the definition in an editor started as administrator:

```powershell
notepad "$env:ProgramFiles\Tockoo\dags\sales.json"
```

Change `"revision"` to `"2"`, and in the job `report` change `{ "jobId": "weather", "type": "soft" }` to `{ "jobId": "weather" }`. Save, wait half a minute and run it again. Now `report` is blocked by the failed weather job, `cleanup` is blocked behind it, and the run ends as *Failed*.

**Decide for yourself.** Change `"revision"` to `"3"` and `"failurePolicy"` to `"waitForIntervention"`, and run it once more. The run now stays open as *Needs attention*. Select `report` and choose **Skip job**: `cleanup` accepts that and runs, and the run ends.

Each job here is `step.bat` with a name, a number of seconds and `ok`, `fail` or `flaky`. Change those arguments to try other situations.

## 6. Put it on a schedule

Open the definition of `demo` as administrator:

```powershell
notepad "$env:ProgramFiles\Tockoo\dags\demo.json"
```

Change the revision and add a schedule below it:

```json
  "revision": "2",
  "schedule": { "cron": "*/5 * * * *", "timeZone": "Europe/London" },
```

Save. Within half a minute the overview shows the next start, every five minutes from now on. **Pause** next to the schedule stops it.

A DAG can also start after another one instead of by the clock. Save this as `after-sales.json` in the same folder, wait half a minute and start `sales`:

```json
{
  "dagId": "after-sales",
  "revision": "1",
  "startAfter": [{ "dagId": "sales", "when": "finished" }],
  "jobs": [{ "id": "tell", "node": "NodeA", "executable": "C:\\tockoo-demo\\hello.bat" }]
}
```

It uses `finished` because `sales` always has a failed job. See [Start after another DAG](../README.md#start-after-another-dag).

Always change `revision` when you change a DAG. A revision that has already run cannot be altered.

## 7. Run your own scripts

1. Put your `.bat`, `.cmd`, `.ps1` or `.exe` in `C:\tockoo-demo`. Programs elsewhere are refused until you add their folder to `Node:Policy:AllowedRoots` in `C:\Program Files\Tockoo\appsettings.Production.json` and run `Restart-Service Tockoo`.
2. Add a job to `demo.json`, or create another `.json` file beside it with its own `dagId`. [Define a DAG](../README.md#define-a-dag) lists every option.

Jobs run as the account `NT SERVICE\Tockoo`, not as you. Give that account access to any files they need. It cannot see your mapped drives.

## 8. See the telemetry

Tockoo can report every run as a timeline, with its logs and measurements. This is off until you turn it on. In the `Tockoo` folder, as administrator:

```powershell
.\deploy\windows-service\telemetry.ps1
```

The first time, it installs Microsoft's free Aspire dashboard, turns telemetry on and restarts Tockoo. It then opens http://localhost:18888. Start a run, and look at:

- **Traces**: one line per run. Open it to see when each job started, how long it took and which attempts failed. **Open trace** on a run in Tockoo goes straight there.
- **Structured logs**: what the service logged, linked to the run
- **Metrics**: under `Tockoo`, among others job durations, retries and how long jobs waited to start

It shows only what arrives while its window is open and forgets it when you close it. Job output is not part of the telemetry; read that in Tockoo. To stop sending telemetry, run the script with `-Off`. To keep it for longer, see [Telemetry](operations.md#telemetry).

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
Remove-Item "$env:ProgramFiles\Tockoo Telemetry" -Recurse     # if you used the telemetry dashboard
```

This deletes your DAG definitions too. The run history stays in the SQL Server database `Tockoo` until you drop it.
