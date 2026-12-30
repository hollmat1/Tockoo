# Operations

To try it on one machine first, follow the [quick start](quick-start.md).

## Install

1. Create an empty SQL Server database and give the service account `db_owner`. Narrower permissions have not been tested, because both this product and the DTFx SQL provider create their own tables at startup.
2. Publish: `dotnet publish src/Tockoo.Host -c Release -r win-x64 --self-contained -o publish`
3. Write `publish/appsettings.Production.json` (below), then run `deploy/windows-service/install.ps1 -Source publish -Account 'DOMAIN\svc-tockoo$'` elevated. Running it again upgrades and keeps your settings.

First machine, with the dashboard and everything else in one service:

```json
{
  "Kestrel": { "Endpoints": { "Https": { "Url": "https://*:5443", "Certificate": { "Subject": "tockoo.example.com", "Store": "My", "Location": "LocalMachine" } } } },
  "ConnectionStrings": { "SchedulerSql": "Server=sql01;Database=Tockoo;Integrated Security=true;Encrypt=true" },
  "Host": { "Roles": "Web,Orchestrator,Agent" },
  "Node": { "Id": "NodeA", "MaxConcurrentCommands": 2, "Policy": { "AllowedRoots": [ "C:\\scripts" ] } },
  "Auth": { "Mode": "Negotiate", "Members": { "Admin": [ "DOMAIN\\Tockoo Admins" ], "Operator": [ "DOMAIN\\Operators" ], "Viewer": [ "DOMAIN\\Domain Users" ] } }
}
```

Every other machine: `"Host": { "Roles": "Agent" }`, its own `Node` section and the connection string.

The account must be able to read the certificate's private key. Plain HTTP is refused outside development unless `Auth:AllowInsecureHttp` is set, which is only right behind a proxy that ends TLS.

## Settings

| Setting | Meaning |
|---|---|
| `TaskHub:Provider` | `SqlServer` or `AzureStorage`. A storage connection may be a connection string or just an account name for managed identity. |
| `DagSource:Provider` | `Json` (a folder, or one read-only file), `SqlServer` or `AzureBlob` |
| `DagPolicy:Nodes` | Overrides what nodes advertise as allowed folders. `DagPolicy:AcceptRegisteredNodes: false` accepts only listed nodes. |
| `Node:LeaseSeconds`, `HeartbeatSeconds` | 60 and 5. How long a silent agent keeps its commands before they are flagged. |
| `Node:DrainSeconds` | 25. How long a stopping service waits for running commands. |
| `Node:InheritEnvironment` | Extra machine variables to pass to commands. Everything else is withheld. |
| `Node:RedactPatterns`, `MaxLogCharsPerStream` | Output redaction and limit |
| `Auth:Mode` | `Negotiate`, `ApiKey` or `Development`. Create keys with `Tockoo.Host.exe new-api-key`. |
| `Telemetry:Mode` | `None`, `Otlp` or `AzureMonitor` (with `APPLICATIONINSIGHTS_CONNECTION_STRING`) |
| `Ui:Environment`, `Ui:Theme` | Name and colour of the dashboard. See [Tell installations apart](#tell-installations-apart). |
| `Ui:TraceUrlTemplate` | Link to your trace viewer, for example `http://aspire:18888/traces/detail/{traceId}` |
| `Retention:*` | `RunDays` 90, `LogDays` 30, `AuditDays` 365 |

Any setting can also be an environment variable, with `__` for `:`. Keep secrets there or in a secret store, never in a DAG.

### Tell installations apart

Give each installation a name and a colour. They show in the bar at the top, on the sign-in page and on the browser tab.

| Setting | Values |
|---|---|
| `Ui:Environment` | Any name up to 30 characters, such as `DEV`, `TEST` or `PROD`. Everyone who can reach the sign-in page sees it. |
| `Ui:Theme` | `default`, `blue`, `green`, `teal`, `orange`, `red`, `purple` or `black` |

A common choice is green for DEV, blue for TEST and red for PROD. The colour changes only the bar and the main buttons, so it cannot be mistaken for a job's status.

| When | How |
|---|---|
| Installing or upgrading | `install.ps1 -Source publish -Environment PROD -Theme red`; `quick-start.ps1` takes the same two options |
| Any time | `deploy\windows-service\set-appearance.ps1 -Environment PROD -Theme red`, as administrator, then reload the dashboard. No restart. |
| On the Azure VM | Fill in the name and colour when you run the workflow with **deploy**, or run `& "$env:ProgramFiles\Tockoo Updater\set-appearance.ps1" -Environment TEST -Theme blue` on the VM as administrator |

Options you leave out stay as they are, so a plain upgrade keeps the name and colour. With several machines, set them on each machine that has the `Web` role. The name is also sent as `deployment.environment.name` with telemetry; that part needs a restart.

### Telemetry

Tockoo sends OpenTelemetry traces, logs and metrics when `Telemetry:Mode` is set. It works without a receiver too; what cannot be delivered is dropped.

| Where to look | Settings |
|---|---|
| **This machine, to try it**: `deploy/windows-service/telemetry.ps1` sets everything up. Nothing is kept. | Set by the script |
| **Your own collector** (Grafana, Seq, Jaeger and others) | `Telemetry:Mode` `Otlp`, `Telemetry:OtlpEndpoint`, and `Telemetry:OtlpProtocol` `HttpProtobuf` (default) or `Grpc` |
| **Azure Application Insights**: kept, searchable, can send alerts, billed by volume. [Steps](#application-insights). Not yet tested against Azure. | `Telemetry:Mode` `AzureMonitor`, and `APPLICATIONINSIGHTS_CONNECTION_STRING` from the resource's overview page |

Every run is one trace, across all machines. Its spans carry `run.id`, `job.id`, `job.attempt` and `node.id`.

#### Application Insights

1. In the [Azure portal](https://portal.azure.com), create an **Application Insights** resource, in the same region as the VM if you use one. On its **Overview** page, copy the **Connection String**.
2. On every Tockoo machine, open `C:\Program Files\Tockoo\appsettings.Production.json` as administrator. Add the connection string next to `SchedulerSql`, and set the mode. If the file already has a `Telemetry` section, change that one:

   ```json
   "ConnectionStrings": {
     "SchedulerSql": "...",
     "ApplicationInsights": "InstrumentationKey=...;IngestionEndpoint=https://..."
   },
   "Telemetry": { "Mode": "AzureMonitor" },
   ```

3. Run `Restart-Service Tockoo` when no jobs are running, then start a run. Data can take a few minutes to appear. The machine needs outbound HTTPS to Azure.

Look under **Transaction search** for single runs, or query under **Logs**. Every job attempt is a request:

```kusto
requests
| where name startswith "job.execute"
| project timestamp, job = tostring(customDimensions["job.id"]), run = tostring(customDimensions["run.id"]), success, duration
| order by timestamp desc
```

You pay for the volume sent. Set a **daily cap** under *Usage and estimated costs* to limit it. Telemetry goes to one place at a time: with this mode the local viewer receives nothing, and `telemetry.ps1` says so instead of changing it. Upgrades keep these settings. Treat the connection string as non-public; never commit it.

Whoever can write to an agent's allowed folders can run code as its service account. Make them writable by administrators only.

## Schedules

Hosts with the `Web` role start scheduled runs, so at least one must be running. Several can run at once. Each start is recorded in the audit log.

The options are described in the [README](../README.md#schedule).

A DAG can start after others instead of by the clock ([startAfter](../README.md#start-after-another-dag)); Pause and the settings below apply to both.

To change a schedule, publish a new revision; it is noticed within `Schedules:RefreshSeconds` (30). To stop one for a while, choose Pause on the overview. Set `Schedules:Enabled` to `false` on hosts that must never start runs, such as a copy of production.

**A scheduled run did not start.** The overview shows why. The usual cause is an earlier run that is still open: it is still working, a machine disappeared during a job, or its DAG uses `"failurePolicy": "waitForIntervention"` and a job failed. Retry or skip the job, or cancel the run.

**No schedule starts.** A definition file that cannot be read stops all of them, because the scheduler cannot tell which revision is current. The log names the file.

## Monitoring

`/health/live` answers while the process runs. `/health/ready` also checks the database and, on orchestrators, the task hub and event relay. Alert on it, on nodes shown as Unavailable, and on the metric `scheduler.leases.lost`.

## Runbook

**A run failed or needs attention.** Open it, select the failed job, read its output, fix the cause, choose Retry job. This also works after the run has ended. Finished jobs are not repeated. While a run is open, Skip job gives up on a job; jobs that need its success stay blocked. By default failed runs end and the next scheduled run starts afresh, so watch for *Failed* outcomes on the overview.

**A node is lost.** Its queued work waits for it. Commands it was running show *Outcome unknown* after the lease expires. When the agent returns it reports any result it had saved locally, otherwise the attempt ends as unknown. If the machine is gone for good, check what the command did, then retry (you confirm the duplicate risk) or cancel. To move a job elsewhere, publish a new revision with another `node`.

**An outcome is unknown.** Check the command's effects first. Retry only if repeating them is acceptable. Mark jobs `"idempotent": true` if they can always be repeated.

**"Node ID is in use by another live agent."** Two services share a `Node:Id`. Give each machine its own. After moving an ID to a new machine, wait one lease period.

**The database is unavailable.** Running commands continue; agents keep their results and output and report when it returns. Expired leases clear by themselves.

**A run is stuck and its orchestration was lost** (audit shows `OrchestrationLost`). Choose Resume. It restarts from the stored state and picks up missed results.

**Changing the task hub provider or name.** Active runs do not move. Preferably let them finish first. Otherwise stop every orchestrator, change the setting everywhere, start again and choose Resume on each unfinished run. Never run orchestrators with different task hubs at the same time.

**A failed upgrade.** Stop the service, restore the previous program folder and, if the log mentions a newer schema, the database backup taken before the upgrade. An older build refuses to start against a newer schema.

**Backup.** Back up the status database, and the DAG source if separate. After restoring it, treat commands from the lost period as unknown and use Resume.
