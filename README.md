# Tockoo

A self-hosted scheduler that runs programs, batch files and PowerShell scripts on specific Windows machines, in the order a dependency graph (DAG) allows. It survives restarts, retries failed jobs, keeps full history and has a web dashboard. Runs are orchestrated by the Durable Task Framework (DTFx).

- **[Quick start](docs/quick-start.md): install it, run two jobs, open the dashboard**
- [Try it on an Azure VM](docs/azure-vm.md) that switches itself off
- [Define a DAG](#define-a-dag): every option, including cron schedules
- [Specification](SCHEDULER_SPECIFICATION.md), including the progress checklist
- [Architecture](docs/architecture.md) and [decisions](docs/decisions/README.md)
- [Operations](docs/operations.md): installing, configuring, recovering

## Run it from source

For developing Tockoo itself. To use it, follow the [quick start](docs/quick-start.md).

You need the .NET 10 SDK and Docker (or your own SQL Server).

```powershell
docker compose -f deploy/local/docker-compose.yml up -d
docker compose -f deploy/local/docker-compose.yml exec sql /opt/mssql-tools18/bin/sqlcmd -C -U sa -P Local_Only_Pass_1! -Q "CREATE DATABASE Tockoo"

$env:ASPNETCORE_ENVIRONMENT = 'Development'
$env:ASPNETCORE_URLS = 'http://localhost:5480'
$env:Auth__Mode = 'Development'                       # no sign-in, local requests only
$env:ConnectionStrings__SchedulerSql = 'Server=localhost;Database=Tockoo;User Id=sa;Password=Local_Only_Pass_1!;TrustServerCertificate=true'
$env:Node__Id = 'NodeA'
$env:Node__Policy__AllowedRoots__0 = 'C:\scripts'     # commands outside these folders are refused
$env:Telemetry__Mode = 'Otlp'                         # optional; view at http://localhost:18888
dotnet run --project src/Tockoo.Host
```

Open http://localhost:5480. Publish a DAG with `POST /api/dags`, then `POST /api/dags/{id}/revisions/{revision}/publish`, or set `DagSource__JsonPath` to a JSON file. [samples/dag.json](samples/dag.json) shows the format; it refers to nodes NodeA, NodeB and NodeC, so adjust it to your machines.

## Define a DAG

A DAG is a JSON document. This one uses every option:

```json
{
  "schemaVersion": 1,
  "dagId": "nightly-load",
  "revision": "1.0.0",
  "description": "Loads yesterday's sales",
  "maxParallelJobs": 4,
  "failurePolicy": "complete",
  "schedule": { "cron": "0 2 * * MON-FRI", "timeZone": "Europe/London", "ifRunning": "skip", "ifMissed": "runOnce" },
  "jobs": [
    {
      "id": "extract",
      "node": "NodeA",
      "executable": "C:\\scripts\\extract.ps1",
      "arguments": ["-Source", "sales"],
      "workingDirectory": "C:\\scripts",
      "environment": { "REGION": "EU" },
      "timeoutSeconds": 1800,
      "allowedExitCodes": [0, 3],
      "idempotent": true,
      "retry": { "maxAttempts": 3, "initialDelaySeconds": 30, "backoffMultiplier": 2, "maxDelaySeconds": 600 }
    },
    { "id": "load", "node": "NodeB", "executable": "C:\\scripts\\load.bat", "dependsOn": [{ "jobId": "extract", "type": "hard" }] },
    { "id": "report", "node": "NodeA", "executable": "C:\\scripts\\report.bat", "dependsOn": [{ "jobId": "load", "type": "soft", "acceptSkipped": true }] }
  ]
}
```

Misspelled options are refused. A published revision never changes: to change anything, publish a new `revision`. New runs then use it, and runs already started keep the one they began with.

### DAG

| Option | Default | Meaning |
|---|---|---|
| `dagId`, `revision` | required | Up to 100 letters, digits, `.`, `_` or `-` |
| `schemaVersion` | `1` | Format version; only `1` exists |
| `description` | none | Shown in the dashboard |
| `maxParallelJobs` | `4` | How many jobs of one run may be active at once, on all machines together. Each machine also has its own limit, `Node:MaxConcurrentCommands`. |
| `failurePolicy` | `complete` | What happens when a job has failed. See [When a job fails](#when-a-job-fails). |
| `schedule` | none | When to start. Without it, the DAG starts only by hand. |
| `jobs` | required | 1 to 500 jobs |

### Schedule

| Option | Default | Meaning |
|---|---|---|
| `cron` | required | Five fields: minute, hour, day of month, month, day of week |
| `timeZone` | `UTC` | The time zone `cron` is in, such as `Europe/London` or `GMT Standard Time` |
| `ifRunning` | `skip` | An earlier run has not finished: `skip` this start, or `start` a second run beside it |
| `ifMissed` | `runOnce` | Tockoo was not running at the time: `runOnce` starts one run when it is back, however many starts were missed; `skip` drops starts more than five minutes late |

| `cron` | Starts |
|---|---|
| `0 2 * * *` | Every day at 02:00 |
| `30 6 * * MON-FRI` | Weekdays at 06:30 |
| `*/15 8-18 * * *` | Every 15 minutes from 08:00 to 18:45 |
| `0 0 1 * *` | The first of every month at midnight |
| `0 6 L * *` | The last day of every month at 06:00 |

The overview shows the next start, and why the last one did not happen if it did not. Operators can pause and resume a schedule there; starts that pass during a pause are not made up. When clocks go forward, a time that does not exist runs right after the gap. When they go back, a fixed time runs once.

At least one machine with the `Web` role must be running, because that role starts scheduled runs.

### Job

| Option | Default | Meaning |
|---|---|---|
| `id` | required | Unique within the DAG |
| `node` | required | The machine that runs it (`Node:Id`). No other machine ever takes over. |
| `executable` | required | Full path to an `.exe`, `.bat`, `.cmd` or `.ps1` inside that machine's allowed folders (`Node:Policy:AllowedRoots`) |
| `arguments` | none | List of arguments. For batch files they may not contain quotes, `%`, `!` or line breaks. |
| `workingDirectory` | the executable's folder | Must be inside the allowed folders too |
| `environment` | none | Extra environment variables. **Never put secrets here**: definitions are visible to everyone who can sign in. |
| `timeoutSeconds` | `3600` | The job is stopped and counts as failed after this time |
| `allowedExitCodes` | `[0]` | Exit codes that mean success |
| `retry` | one attempt | Automatic retries, below |
| `idempotent` | `false` | `true` if running it twice does no harm. It is then retried automatically even when nobody knows whether the last attempt finished. |
| `dependsOn` | none | Jobs that come first, below |

Every command also receives `SCHEDULER_RUN_ID`, `SCHEDULER_JOB_ID`, `SCHEDULER_ATTEMPT` and `SCHEDULER_CORRELATION_ID`.

### Retry

| Option | Default | Meaning |
|---|---|---|
| `maxAttempts` | `1` | Attempts in total, including the first. `1` means no automatic retry. |
| `initialDelaySeconds` | `30` | Wait before the first retry |
| `backoffMultiplier` | `2` | Each further wait is this many times longer |
| `maxDelaySeconds` | `3600` | Longest wait |

Failures and timeouts are retried. A command that the machine's rules refuse is not.

### Dependencies

| Option | Default | Meaning |
|---|---|---|
| `jobId` | required | The job to wait for |
| `type` | `hard` | `hard`: it must succeed. `soft`: it must have ended, successfully or not. A blocked job has not ended, so a job that waits for it is blocked too, whatever the type. |
| `acceptSkipped` | `false` | Soft only: also continue when an operator skipped that job |

### When a job fails

1. It is retried as often as `retry` allows.
2. If it still fails, jobs with a `hard` dependency on it are blocked. All other jobs carry on.
3. When nothing more can run, `failurePolicy` decides:

| `failurePolicy` | The run | The next scheduled start |
|---|---|---|
| `complete` (default) | Ends as *Finished with failures* if no job was blocked and at least one succeeded, otherwise as *Failed* | Goes ahead: a new run of the whole DAG, from its first job |
| `waitForIntervention` | If jobs are blocked, stays open as *Needs attention* until someone retries or skips the failed job, or cancels the run | Is skipped while the run is open, unless `ifRunning` is `start` |

With either policy you can open the run and choose **Retry job**, even after it has ended. That repeats only the failed job, then runs the jobs it was blocking. While a reopened run is active it counts as running, so `ifRunning` applies to it.

Choose `waitForIntervention` when the next run must not start before the failure has been dealt with.

One case always waits, whatever the policy: a machine that disappears while running a job. The command may still be going, so the run shows *Needs attention* until the machine is back or someone decides.

Settings for the service itself (roles, connections, sign-in, retention) are in [Operations](docs/operations.md#settings).

## Tests

```powershell
dotnet test
```

The end-to-end tests start real host processes. They need `TOCKOO_TEST_SQL` (a connection string that may create databases) and Azurite on its default ports, and are skipped when the variable is not set.
