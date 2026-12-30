# Distributed DAG Scheduler — Product and Engineering Specification

**Status:** Implementation blueprint (not an assertion of completed functionality)  
**Audience:** GitHub Copilot coding agent, .NET engineers, operations  
**Target:** Self-hosted .NET Windows Services, multi-node orchestration  
**Version:** 1.1 (dashboard may share a production host; projects are named `Tockoo.*` after the repository)

## 1. Executive summary

Build a self-hosted, config-driven, distributed scheduler/orchestrator for executing local executables, batch files, and PowerShell scripts on designated Windows machines. Model dependencies as a directed acyclic graph (DAG), with hard and soft edges, fan-out/fan-in, durable execution, retries, operator-controlled recovery, a web dashboard, historical runs, and correlated OpenTelemetry. Use the **Durable Task Framework (DTFx)** as the durable orchestration engine. The product is a custom application built *on* DTFx, not a feature set supplied automatically by DTFx.

### Core principles

1. A DAG **definition** is versioned and immutable for the lifetime of each run.
2. A DAG **run** has a unique run ID, with durable per-job attempts and results.
3. Dependencies are evaluated against **terminal outcomes**, not mere scheduling events.
4. Jobs execute on their **assigned machine**, never an arbitrary worker.
5. A successful job is not repeated when an unrelated job fails or a service restarts.
6. Executing external processes is **at-least-once**, not exactly-once: retries and crash recovery must handle possible duplicates.
7. The scheduler's own database is the authoritative source for job status, audit, logs and correlation; DTFx history supports orchestration recovery.
8. The dashboard is not an OpenTelemetry viewer. Aspire/App Insights are separate observability backends.

## 2. Scope

### Must have

- Windows Service deployment on multiple machines.
- Configurable DTFx backend: Microsoft SQL Server or Azure Storage; Azurite for local Azure Storage testing.
- Independent DAG definition sources: local JSON, SQL Server, Azure Blob Storage.
- DAG validation, immutable definition revisions, concurrent DAG runs.
- Hard and soft dependencies, fan-out and fan-in.
- Strict machine affinity for local command execution.
- Job state, attempts, exit code, timestamps, stdout/stderr capture, error details.
- Manual retry/resume after failure; bounded automatic retries.
- Web UI: entire DAG graph, solid/dashed edges, breadcrumbs, current/last run, run history, per-task details and correlation IDs.
- OpenTelemetry traces, metrics and logs; standalone Aspire Dashboard in development, Application Insights in production.
- Authentication, authorisation, audit logging, operational safety.

### Out of scope for v1

- Arbitrary user-uploaded executables; untrusted shell execution.
- Visual DAG authoring/editor.
- Cross-provider live migration of active task hubs.
- Guaranteed exactly-once execution of external programs.
- Auto-discovery of machines or arbitrary placement optimisation.
- Full replacement of the separate observability backend.

## 3. Deployment topology

- **Control plane**: ASP.NET Core web/API service, run coordinator, DAG definition management, dashboard, status database. The web UI and API may run in the same host process as the orchestration worker and the machine agent, **in production as well as in development**. The roles stay logically separate and can also be split across hosts by configuration (`Host:Roles`).
- **Orchestration worker**: DTFx orchestration worker(s) using the selected shared task hub.
- **Machine agent**: Windows Service installed on each execution node, executing only jobs explicitly assigned to that node.
- **Routing/dispatch layer**: durable, machine-addressed work delivery between DTFx orchestration and machine agents. Recommended: a shared SQL-backed command dispatch table with atomic claim/lease semantics, or Azure Service Bus sessions/queues where permitted. This routing layer is separate from the DTFx task hub.
- **Status database**: application-owned durable job/run/attempt/log metadata, independent of DTFx internal tables.
- **DAG repository**: JSON, SQL, or Blob source, selected independently of orchestration provider.
- **Telemetry**: OTLP exporter to a separately launched Aspire Dashboard for development; Azure Monitor/Application Insights exporter for deployed instances.

**Important:** Registering an activity only on Node A is NOT a reliable machine-affinity mechanism if workers share a single DTFx activity queue. A worker may dequeue an activity it cannot execute. Use an explicit durable routing layer, or prove provider-specific queue isolation in an integration test before choosing a different design.

### Deployment modes

- **Local:** one host, Azurite, JSON DAG, separate Aspire Dashboard, simulated machine agents.
- **Multi-node test:** multiple Windows agents, shared SQL or Azure Storage DTFx task hub, SQL dispatch store, JSON/Blob/SQL DAG definitions.
- **Production:** multi-node Windows Services, with the web UI hosted either in the same service as other roles or on its own, production SQL or Azure Storage task hub, application status database, authenticated web/API, Application Insights.

## 4. Dependency semantics

A DAG contains jobs and typed directed dependency edges (`upstream -> downstream`). All dependencies must reach their required condition before the downstream job becomes eligible.

| Dependency | Required upstream condition | Upstream failure | Downstream starts when |
|---|---|---|---|
| `hard` | Success | Blocked | Upstream succeeds |
| `soft` | Terminal outcome (success or failure) | Allowed | Upstream completes successfully or fails terminally |

A **soft** edge means *wait for completion regardless of outcome*, **not** *ignore the upstream and start immediately*.

Examples:

- `job1 -> job2` hard: `job2` runs only after `job1` succeeds.
- `job2 -> job3` soft: `job3` runs after `job2` finishes, whether successful or failed.
- `job2 -> job4` hard and `job3 -> job4` hard: `job4` requires both successes.
- Independent ready jobs may run concurrently, subject to limits and node availability.

### State model

**Job states:** `Pending`, `Ready`, `Dispatched`, `Running`, `RetryScheduled`, `Failed`, `Succeeded`, `Blocked`, `Skipped`, `Cancelled`.

**Run states:** `Pending`, `Running`, `WaitingForIntervention`, `Succeeded`, `CompletedWithFailures`, `Failed`, `Cancelled`.

- `Failed` means the current job has exhausted automatic retries or is explicitly marked failed.
- `Blocked` means an unsatisfied hard dependency prevents execution; it is not an attempted execution.
- `Skipped` is a deliberate terminal operator or policy decision; define whether soft edges accept skipped upstreams. **Default: no**; skipped is not a soft-success equivalent unless configured.
- Soft dependants may proceed after an upstream is `Failed` while hard dependants remain blocked.
- The run can be `WaitingForIntervention` while eligible independent/soft branches continue.
- On manual retry, transition only the selected failed job into retry; never reset successful jobs. Recompute downstream eligibility on success.
- If an upstream is retried after its soft dependants already executed, those downstream results remain valid for that run by default. Do not automatically invalidate them; require a new run or explicit operator reset policy.

### Scheduler algorithm

1. Validate the graph before publishing: unique IDs, all dependencies resolvable, no cycles, no self-dependencies, supported node IDs, commands allowed, bounded graph size.
2. Snapshot the published DAG revision into the run record.
3. Persist initial job states and create a DTFx orchestration instance with stable `runId` and definition revision.
4. Compute ready jobs: each hard predecessor `Succeeded`, each soft predecessor in an accepted terminal state.
5. Dispatch ready jobs to their required machine, within global and per-node concurrency limits.
6. Persist results for each job independently as they finish. **Do not use one `Task.WhenAll` batch as the only completion checkpoint**, because that can delay newly eligible jobs.
7. On failure, apply retry policy or persist terminal `Failed`, allowing soft downstream jobs to become ready and hard downstream jobs to remain blocked.
8. Wait durably for work completion, timers or external operator events; never busy-spin.
9. Recompute eligibility after every relevant state change.
10. Finish when all jobs are terminal and no recoverable hard blocks remain, or stay `WaitingForIntervention` according to `failurePolicy`: `complete` (default) ends the run so the next scheduled one can start, `waitForIntervention` keeps it open. A job whose machine disappeared always keeps the run open.

### Replay safety

DTFx orchestrators must be deterministic. Never read mutable JSON, access SQL/Blob, call the local filesystem, launch processes, use uncontrolled current time or random GUID generation directly inside replayed orchestrator logic. Perform I/O in activities/services and pass immutable inputs; use deterministic framework-supported IDs/time where appropriate. Ensure each external event has a stable run/job/attempt identity and is idempotently processed.

## 5. DAG definition contract

Recommended JSON format (also the canonical payload stored in SQL or Blob):

```json
{
  "schemaVersion": 1,
  "dagId": "nightly-processing",
  "revision": "1.0.0",
  "description": "Example mixed-dependency pipeline",
  "maxParallelJobs": 4,
  "jobs": [
    {
      "id": "job1",
      "node": "NodeA",
      "executable": "C:\\scripts\\job1.bat",
      "arguments": [],
      "workingDirectory": "C:\\scripts",
      "timeoutSeconds": 1800,
      "retry": { "maxAttempts": 3, "initialDelaySeconds": 30, "backoffMultiplier": 2 },
      "dependsOn": []
    },
    {
      "id": "job2",
      "node": "NodeB",
      "executable": "D:\\tools\\job2.cmd",
      "arguments": [],
      "timeoutSeconds": 1800,
      "dependsOn": [{ "jobId": "job1", "type": "hard" }]
    },
    {
      "id": "job3",
      "node": "NodeC",
      "executable": "E:\\local\\job3.ps1",
      "arguments": [],
      "timeoutSeconds": 1800,
      "dependsOn": [{ "jobId": "job2", "type": "soft" }]
    },
    {
      "id": "job4",
      "node": "NodeA",
      "executable": "C:\\scripts\\job4.bat",
      "arguments": [],
      "timeoutSeconds": 1800,
      "dependsOn": [
        { "jobId": "job2", "type": "hard" },
        { "jobId": "job3", "type": "hard" }
      ]
    }
  ]
}
```

For `.bat` and `.cmd`, execute via `cmd.exe` with carefully constructed arguments; for `.ps1`, use an explicitly configured PowerShell executable with `-File`; for `.exe`, launch directly. Do **not** concatenate user-controlled strings into shell commands. Preserve argument boundaries, enforce an executable allow-list and validate paths. The service identity must have appropriate local permissions.

### Schedules

A DAG starts by hand (dashboard or API) or by an optional cron schedule in its definition:

```json
"schedule": { "cron": "0 2 * * MON-FRI", "timeZone": "Europe/London", "ifRunning": "skip", "ifMissed": "runOnce" }
```

- `cron` has five fields: minute, hour, day of month, month, day of week. `timeZone` is an IANA or Windows name and defaults to `UTC`.
- `ifRunning`: `skip` (default) does not start while an earlier run of the DAG is unfinished, **including one waiting for intervention**; `start` allows overlap.
- `ifMissed`: `runOnce` (default) starts one run, for the newest missed time, once the scheduler is back; `skip` drops starts more than five minutes late.
- The newest published revision decides. Operators can pause and resume a schedule without publishing; starts that passed during a pause are not made up.
- When clocks go forward, a time that does not exist runs right after the gap. When they go back, a fixed time runs once.
- At most one run exists per DAG and scheduled time, whatever crashes and however many hosts compete.

### Starting after another DAG

`"startAfter": [{ "dagId": "nightly-load", "when": "succeeded" }]` starts a DAG when runs of other DAGs end, instead of by cron.

- `when`: `succeeded` (default) needs a fully successful run; `finished` accepts failures. Cancelled runs never count.
- With several upstream DAGs, each must have ended a run that has not been used. One run starts the same DAG at most once, also after a retry.
- The end of a run and the mark that it is ready are one transaction, and so are using the marks and creating the next run.
- A DAG that is still running is started again when it ends, not beside itself.
- Publishing refuses cycles and unknown DAGs.

### Definition lifecycle

`Draft -> Validated -> Published -> Retired`.

- Published revisions are immutable.
- A run references `dagId`, `revision`, content hash and stored snapshot.
- Changes to source definitions affect **future** runs only.
- SQL/Blob source retrieval uses ETag/row-version concurrency control.
- Validate on publish, not on every replay.

## 6. Persistence and provider switching

Two independent switches:

1. **DTFx task hub provider:** `SqlServer` or `AzureStorage` (Azurite for development).
2. **DAG definition source:** `Json`, `SqlServer` or `AzureBlob`.

Use interfaces/factories, e.g. `IOrchestrationBackendFactory`, `IDagDefinitionRepository`, `IRunRepository`, `ICommandDispatchRepository`.

**Never assume that switching the task hub provider migrates existing orchestration instances.** Changing provider selects a different state store. Require controlled cutover, drain old runs, or an explicit migration strategy. Do not access or modify DTFx internal persistence tables as the application's status database.

### Application-owned schema (conceptual)

- `Tockoo_DagDefinitions(dagId, revision, schemaVersion, contentHash, json, status, createdUtc, publishedUtc)`
- `Tockoo_DagRuns(runId, dagId, revision, snapshotJson, dtfxInstanceId, status, startedUtc, endedUtc, createdBy, scheduledForUtc)`
- `Tockoo_JobRuns(runId, jobId, assignedNode, status, startedUtc, endedUtc, latestAttempt, lastExitCode)`
- `Tockoo_JobAttempts(runId, jobId, attempt, correlationId, traceId, spanId, actualNode, status, exitCode, startedUtc, endedUtc, errorSummary)`
- `Tockoo_JobLogChunks(runId, jobId, attempt, stream, sequence, content, timestampUtc)` (or Blob references for large logs)
- `Tockoo_DispatchCommands(commandId, runId, jobId, attempt, targetNode, status, leaseOwner, leaseUntilUtc, payloadHash)`
- `Tockoo_DagLinks(dagId, upstreamDagId, condition, pendingRunId, pendingUtc)`
- `Tockoo_RunUpstreams(runId, upstreamRunId, dagId)`
- `Tockoo_Schedules(dagId, cron, timeZone, paused, nextUtc, lastDueUtc, lastRunId, lastResult)`
- `Tockoo_NodeHeartbeats(nodeId, lastSeenUtc, version, capabilities, status)`
- `Tockoo_AuditEvents(id, actor, action, target, timestampUtc, metadata)`

Apply appropriate indexes and retention. Use unique keys on `(runId, jobId, attempt)` and `commandId`. All status changes must be concurrency-safe. Store secrets only in a secret provider, not DAG JSON.

### Configuration example

```json
{
  "Node": { "Id": "NodeA", "MaxConcurrentCommands": 2 },
  "TaskHub": {
    "Name": "SchedulerHub",
    "Provider": "AzureStorage",
    "SqlConnectionStringName": "SchedulerSql",
    "AzureStorageConnectionStringName": "SchedulerStorage"
  },
  "DagSource": {
    "Provider": "Json",
    "JsonPath": "dag.json",
    "SqlConnectionStringName": "DagSql",
    "BlobConnectionStringName": "DagBlob",
    "Container": "dag-definitions"
  },
  "Dispatch": { "Provider": "SqlServer", "LeaseSeconds": 60 },
  "Telemetry": { "Mode": "Otlp", "OtlpEndpoint": "http://localhost:4318" }
}
```

Connection strings are resolved from environment variables, Windows secrets or managed identity where supported. **Azurite is an emulator, not a substitute for production-scale reliability testing.** Validate compatibility of the chosen DTFx Azure Storage provider with the installed Azurite version.

## 7. Node affinity and execution

Each agent advertises a stable `nodeId`. An orchestrator schedules a generic durable dispatch activity with `{runId, jobId, attempt, targetNode}`. That activity persists a machine-targeted command. The matching agent atomically claims and executes it; a completion result is persisted and communicated back to the orchestration using a stable idempotency key.

Requirements:

- Never execute a command on a node other than `targetNode`.
- No fallback to another node when a target is unavailable unless the DAG explicitly defines an allowed node pool.
- Agent heartbeat and lease expiry are observable.
- Distinguish `QueuedForNode`, `Running`, `NodeUnavailable` and `ExecutionUnknown` internally.
- A lost lease does not prove the original process stopped. Before redispatch, reconcile with local process/attempt state; otherwise require manual intervention for non-idempotent commands.
- Set timeout, cancellation behaviour, working directory, environment allow-list, stdout/stderr limits, process-tree termination policy and maximum concurrent jobs.
- Stream stdout and stderr asynchronously to avoid pipe deadlocks. Store truncated/rotated logs with explicit truncation metadata.
- Capture exit code, process start/end times and actual machine identity.
- A crash may occur after a command succeeds but before its result is persisted. Define an idempotency/reconciliation contract for every command.

## 8. Failure, retries and manual recovery

- Configurable max attempts, exponential backoff and timeout per job.
- Non-zero exit code is failure unless the DAG defines an explicit allowed-exit-code set.
- Retry only the failed job; preserve successful predecessors and independent branches.
- A retry attempt gets a new `attempt` and `correlationId` but keeps the same `runId` and `jobId`.
- Operators may `RetryJob`, `CancelRun`, `SkipJob` (authorised, audited) or `StartNewRun`.
- `ResumeRun` means re-evaluate eligible jobs after an operator action, not sending an event to a DTFx instance already in terminal `Failed` state.
- Design orchestrations to remain durable and waiting for operator events, or use a documented restart-from-snapshot strategy. A terminal failed DTFx instance is not magically revived by `RaiseEventAsync`.
- Include stale-event protection, duplicate command completion handling, and optimistic concurrency checks.

## 9. Web dashboard and API

### Pages

1. **Overview:** DAG catalogue, active runs, last run per DAG, failure counts.
2. **DAG graph:** full directed graph, all jobs and dependency edges, pan/zoom, filter, legend, node assignment and statuses.
3. **Run detail:** immutable DAG snapshot for a selected run, live statuses, attempts, logs, timings, correlation IDs, trace links.
4. **History:** paginated/filterable list of previous runs with start/end, duration, outcome, revision, initiating actor, drill-down.
5. **Node health:** node ID, heartbeat, capabilities, running jobs and availability.
6. **Operator actions:** retry failed job, resume eligibility evaluation, cancel run, optionally skip job.

### Graph conventions

- **Hard edge:** solid line.
- **Soft edge:** dashed line.
- **Node colour:** status (pending neutral, running blue, success green, failure red, blocked amber).
- **Node label:** job ID, assigned node, last attempt and status.
- **Breadcrumbs:** selected job shows **all** root-to-job paths, including dependency type on each edge. A DAG is not necessarily a tree; joins must be represented without duplicating logical jobs.
- **Fan-out/fan-in:** graph uses shared nodes with multiple incoming/outgoing edges.
- **Filtering:** failed branch, running branch, hard-only edges, search by job/node/correlation ID.
- **History fidelity:** historical run views use the stored run snapshot, **not the latest published DAG**.

### Suggested HTTP API

- `GET /api/dags`
- `GET /api/dags/{dagId}/revisions`
- `POST /api/dags/{dagId}/runs`
- `GET /api/runs?dagId=&status=&cursor=&pageSize=`
- `GET /api/runs/{runId}`
- `GET /api/runs/{runId}/graph`
- `GET /api/runs/{runId}/jobs/{jobId}`
- `GET /api/runs/{runId}/jobs/{jobId}/attempts`
- `GET /api/runs/{runId}/jobs/{jobId}/logs?attempt=&stream=`
- `POST /api/runs/{runId}/jobs/{jobId}/retry`
- `POST /api/runs/{runId}/resume`
- `POST /api/runs/{runId}/cancel`
- `GET /api/nodes`

All mutation endpoints require authentication, authorisation, idempotency keys and audit records. Use cursor pagination for history. Use polling initially (e.g. 2–5 seconds) or SignalR later; neither is a source of truth. Avoid rendering untrusted stdout/stderr as HTML.

## 10. Correlation and OpenTelemetry

### Identity hierarchy

- `dag.id`: logical workflow definition.
- `dag.revision`: immutable definition version.
- `run.id`: orchestration run, stable across jobs.
- `job.id`: logical DAG node.
- `job.attempt`: attempt number.
- `job.correlation_id`: unique per attempt, stable throughout dispatch, process execution, logs and results.
- `trace_id` and `span_id`: OpenTelemetry context, not interchangeable with correlation ID.

Propagate correlation via a controlled environment variable (e.g. `SCHEDULER_CORRELATION_ID`) and structured process wrapper logging. A child script can optionally read and log this value. Include IDs as structured attributes on spans and logs; do not generate random IDs in replayed orchestration code.

### Instrumentation

- Traces: run start, dispatch, command execution, retries, failures, joins, operator actions.
- Metrics: queued/running/failed jobs, attempt duration, dispatch latency, node availability, retry counts.
- Logs: structured application events, command output references, node/run/job/attempt IDs.
- Resource attributes: `service.name`, `service.instance.id`, `host.name`, environment, node ID.
- Use W3C trace context for distributed spans. Durable replay may split execution over time; use stable links/correlation IDs rather than assuming one continuously active span across a long-running workflow.
- Do not export secrets or full command output as span attributes. Respect telemetry cardinality limits and sampling.

### Development

Run **standalone Aspire Dashboard separately** from the scheduler (no Aspire AppHost dependency). Send OTLP from scheduler processes to the configured receiver. Typical CLI defaults: UI `localhost:18888`, OTLP gRPC `localhost:4317`, OTLP HTTP `localhost:4318`. For multiple physical nodes, use a reachable hostname, not each node's own `localhost`.

### Production

Use Azure Monitor/Application Insights OpenTelemetry export configured via environment and secret-managed connection string. Do not run Aspire as a required production component. Application Insights usually uses a workspace-based resource; the requirement is **no Log Analytics workspace for local testing**, not a promise that production Application Insights works without a workspace.

### Dashboard integration

The scheduler UI displays each job's **last attempt status**, `correlationId`, `traceId`, exit code and link/copy action. The user can search the correlation ID in Aspire or Application Insights. Historical runs retain their original IDs even after the DAG definition changes.

## 11. Security and operations

- Run agents under dedicated least-privilege Windows service identities; use gMSA where appropriate.
- Restrict commands to configured approved paths and executable types. No arbitrary shell text from web users.
- Separate viewer/operator/admin roles; audit every retry, skip, cancel and definition publication.
- TLS for APIs and database/storage endpoints; restrict dashboard network exposure.
- Managed identity for Azure resources where possible; rotate credentials otherwise.
- Secure command output and avoid logging secrets, environment variables or connection strings.
- Configure retention for run history, process logs, task hub state and telemetry independently.
- Health checks for database, task hub, dispatcher and agent heartbeat.
- Graceful service stop must not falsely mark a running external process as successful.
- Provide runbook for lost node, orphan process, stale lease, provider outage, failed upgrade and schema migration.

## 12. Suggested solution layout

```text
scheduler/
  SCHEDULER_SPECIFICATION.md
  README.md
  .github/
    copilot-instructions.md
  docs/
    architecture.md
    decisions/
    operations.md
  src/
    Tockoo.Contracts/
    Tockoo.Dag/
    Tockoo.Orchestration/
    Tockoo.Persistence/
    Tockoo.Dispatch/
    Tockoo.Agent/
    Tockoo.Api/
    Tockoo.Web/
    Tockoo.Telemetry/
  tests/
    Tockoo.Dag.UnitTests/
    Tockoo.Orchestration.Tests/
    Tockoo.Persistence.IntegrationTests/
    Tockoo.Dispatch.IntegrationTests/
    Tockoo.EndToEnd.Tests/
  samples/
    dag.json
  deploy/
    windows-service/
    local/
```

Recommended interfaces:

- `IDagDefinitionRepository`: publish, retrieve, list revisions, snapshot.
- `IDagValidator`: schema/reference/cycle/security validation.
- `IOrchestrationBackendFactory`: SQL/Azure Storage DTFx backend selection.
- `IRunRepository`: run/job/attempt state and query projections.
- `ICommandDispatcher`: submit/claim/complete/reconcile machine-targeted commands.
- `ICommandExecutor`: launch and monitor approved local processes.
- `INodeRegistry`: machine identity and health.
- `ITelemetryConfiguration`: environment-specific export setup.

## 13. Delivery plan and acceptance tests

### Phase 1 — DAG domain and deterministic scheduler

- Build schema, validation, state machine and eligibility evaluator.
- Test cycles, missing dependencies, duplicate IDs, fan-out/in, mixed hard/soft edges, failure propagation, no premature starts.

### Phase 2 — Durable single-node execution

- Add DTFx provider factory and run snapshot persistence.
- Implement local command executor and attempt recording.
- Test service restart, replay determinism, timeout, retry, non-zero exit code, no rerun of completed predecessors.

### Phase 3 — Multi-node routing

- Add node agents, durable machine-targeted dispatcher, leases, heartbeat and reconciliation.
- Prove a job assigned to Node B **never** runs on Node A.
- Test node loss before claim, during execution and after process exit before acknowledgement.

### Phase 4 — Provider and DAG repository choices

- Integration tests for SQL task hub and Azure Storage task hub (Azurite locally).
- Integration tests for JSON, SQL and Blob DAG repositories.
- Test immutable snapshots, revision conflicts, provider outage, and provider-switch cutover restrictions.

### Phase 5 — UI, history and operator controls

- Build full DAG graph, solid/dashed edges, breadcrumbs, run history and task logs.
- Test selected historical run renders its original definition, status and correlation IDs.
- Test operator retry unblocks hard dependants without rerunning successful jobs.

### Phase 6 — Telemetry and hardening

- Test standalone Aspire OTLP in development and Azure Monitor export in deployment.
- Confirm `runId`, `jobId`, `attempt`, `correlationId` appear consistently in logs, spans and UI.
- Add authentication, audit, retention, throttling, security and disaster-recovery tests.

### Definition of done

- All acceptance tests pass in local and multi-node environments.
- No command executes on the wrong machine.
- A failed hard dependency blocks its dependants; a failed soft dependency allows its dependants **after terminal failure**.
- A Windows Service restart preserves completed work and safely reconciles in-flight attempts.
- Switching configuration between SQL and Azure Storage works for **new task hubs/runs**, without silently losing or migrating active state.
- Historical runs remain inspectable after definition changes.
- Correlation ID connects UI attempt details, process output and OTEL telemetry.
- No operational API permits unauthorised command execution.

## 13A. Phased implementation checklist (GitHub Copilot work tracker)

Use this checklist as the delivery backlog. Mark an item `[x]` only after the corresponding implementation, automated tests and documentation have been committed. Each phase should end with a runnable demonstration and an explicit go/no-go gate. **Do not mark requirements complete based on generated code alone.**

### Phase 0 — Repository and technical proof of concept

- [x] Create the solution, projects, test projects, central package management, editor configuration and CI workflow.
- [x] Pin supported .NET SDK and NuGet package versions; verify the current DTFx SQL and Azure Storage provider APIs against official samples.
- [x] Run a minimal self-hosted DTFx orchestration with SQL persistence.
- [x] Run the same minimal orchestration with Azure Storage/Azurite and document emulator limitations.
- [x] Prove Windows Service hosting and graceful shutdown on a Windows test machine.
- [x] Record architecture decisions for status store, dispatch store, security and provider cutover.
- [x] **Gate:** a persisted activity completes and survives service restart on both provider configurations.

### Phase 1 — DAG domain and validation

- [x] Define strongly typed DAG, job, dependency, retry and node models with JSON schema versioning.
- [x] Implement validation for cycles, missing IDs, duplicate IDs, unknown nodes, command policies and limits.
- [x] Implement pure, deterministic readiness evaluation for hard and soft dependencies.
- [x] Implement explicit run/job state transitions, including blocked, failed, skipped and waiting-for-intervention.
- [x] Implement immutable DAG revision snapshots and content hashes.
- [x] Add unit tests for fan-out, fan-in, mixed edges, terminal failure and all-invalid DAGs.
- [x] **Gate:** test suite proves no downstream job starts before its dependency conditions are met.

### Phase 2 — Durable orchestration and local execution

- [x] Implement a generic DTFx orchestrator using a frozen DAG snapshot.
- [x] Implement application-owned run, job and attempt persistence with optimistic concurrency.
- [x] Implement a local executable runner for `.exe`, `.bat`, `.cmd` and `.ps1` with safe argument handling.
- [x] Add timeouts, cancellation, async stdout/stderr capture, exit codes and log limits.
- [x] Add bounded automatic retries, manual retry commands and durable external events.
- [x] Test deterministic replay, crashes and non-zero exit codes; ensure successful predecessors are not rerun.
- [x] **Gate:** a failed job can be retried without restarting the whole DAG.

### Phase 3 — Multi-node execution and node affinity

- [x] Implement durable machine-targeted dispatch with idempotency keys and atomic claims.
- [x] Implement Windows machine agents with stable IDs, heartbeat, leases and bounded concurrency.
- [x] Ensure commands can be claimed only by the designated node.
- [x] Implement result acknowledgement, lease expiry and in-flight process reconciliation.
- [x] Test node outage before claim, during execution and after process completion.
- [x] Test concurrent fan-out across multiple nodes and fan-in after both branches finish.
- [x] **Gate:** integration tests prove no job ever executes on the wrong machine and duplicate delivery is safely handled.

### Phase 4 — Provider and DAG repository flexibility

- [x] Implement configuration-driven SQL/Azure Storage DTFx backend selection.
- [x] Implement `IDagDefinitionRepository` for JSON, SQL Server and Azure Blob.
- [x] Implement publication, immutable revisions, ETag/row-version concurrency and definition retrieval.
- [x] Keep provider switching independent from DAG source switching.
- [x] Test SQL, Azure Storage/Azurite and all DAG sources in a configuration matrix.
- [x] Document draining/cutover: active orchestration state is not migrated by changing provider configuration.
- [x] **Gate:** a new run succeeds with each supported backend/source combination.

### Phase 5 — Dashboard, history and operator controls

- [x] Implement authenticated API endpoints for DAG catalogue, run list, graph, job attempts and logs.
- [x] Render the full DAG with solid hard edges, dashed soft edges, status colours and machine assignments.
- [x] Add breadcrumbs for every root-to-selected-job path without duplicating DAG nodes.
- [x] Add run history with paging, filtering, duration, outcomes and revision-aware drill-down.
- [x] Add last-run status, per-job attempts, exit code, stdout/stderr and correlation ID display.
- [x] Implement audited retry, resume, cancel and authorised skip operations.
- [x] Add node-health display and live polling with clear stale-state indicators.
- [x] **Gate:** an operator can diagnose a failed historical run and safely retry the failed job from the UI.

### Phase 6 — OpenTelemetry and production readiness

- [x] Instrument run, job, attempt, dispatch and node lifecycle with structured traces, logs and metrics.
- [x] Propagate run ID, job ID, attempt ID, correlation ID and W3C trace context end-to-end.
- [ ] Verify traces, logs and metrics in a separately hosted Aspire Dashboard over OTLP.
- [ ] Verify deployed telemetry reaches Application Insights using secret-managed configuration.
- [ ] Add authentication, role-based authorisation, TLS, least-privilege identities and command allow-lists.
- [ ] Add audit, retention, log redaction, health checks, alerts and operational runbooks.
- [ ] Run load, failover, recovery, security and disaster-recovery tests.
- [ ] **Gate:** the full acceptance suite passes on multiple Windows nodes, with documented operational handover.

### Release readiness

- [ ] All phase gates passed and linked to CI test evidence.
- [ ] No unresolved critical defects or security findings.
- [x] Provider configuration and migration limitations documented.
- [ ] Operator guide and deployment instructions verified on a clean machine.
- [ ] A sample DAG demonstrates hard/soft dependencies, fan-out/in, failure/retry, history and trace correlation.

**Status notes.** Evidence for ticked items is the test suite, which passes in full on Linux and Windows, together with the Windows service install test ([CI run, commit a0bf856](https://github.com/hollmat1/Tockoo/actions/runs/52707784556)). Open items and why:

- *Aspire*: traces were checked in a live dashboard; logs and metrics were not looked at.
- *Application Insights*: the exporter is implemented but has never sent to a real resource.
- *Security*: API keys, dashboard sign-in, HTTPS (with a self-signed certificate), roles and command policy are tested. Windows sign-in, certificates from the Windows store and a domain or gMSA service account are not.
- *Operations*: audit, retention, redaction, health checks and runbook exist; no alerts are set up.
- *Load, failover and disaster recovery*: crash recovery and a database outage during a job are tested. One load check ran a 400-job DAG and 30 small runs together in 13 seconds on a 4-core machine without duplicates or deadlocks; there has been no sustained load test, and failover to a second database server and restore from backup are untested. "Multiple nodes" were separate processes on one machine, not separate machines.
- *Azurite*: started with `--skipApiVersionCheck`, because the storage SDK can be newer than the emulator. It says nothing about production throughput.

## 14. GitHub Copilot implementation instructions

1. Treat this document as the requirements baseline, not as already implemented code.
2. Create an ADR for any material architecture deviation.
3. Prefer small vertical slices with executable tests over generating the entire solution at once.
4. Check current DTFx package names, API signatures and provider capabilities against official documentation before writing integrations. Previous chat snippets were illustrative and may not compile.
5. Never assume DTFx natively provides machine-affinity routing, a DAG scheduler, SQL/Blob definition repository, per-job dashboard projections or pause/resume semantics. These are application responsibilities.
6. Keep orchestration replay deterministic; put I/O in activities/services.
7. Treat external command execution as at-least-once and design reconciliation before automatic retry.
8. Keep orchestration provider, DAG repository and dispatch provider independently configurable.
9. Build automated tests for failure semantics, fan-out/in, history fidelity and node isolation before adding UI polish.
10. Do not introduce credentials, invented APIs, placeholder production security or undocumented exactly-once guarantees.

## 15. Open decisions

- Whether the dispatch layer uses SQL (simplest on-prem) or a separate broker for Azure Storage-only deployments. **Azure Storage task hub does not itself guarantee per-machine command routing.**
- Whether the application-owned status store is always SQL or also supports a second backend. This specification assumes SQL initially.
- Definition of terminal `Skipped` for soft dependencies; default is not accepted.
- Behaviour when an operator retries a failed upstream after soft downstream jobs have completed; default is no automatic invalidation.
- ~~Recurrence triggers, schedules, time zones and missed-run policy~~: decided. See "Schedules" in section 5.
- Supported command sandbox/allow-list policy, process tree cancellation and maximum log size.
- ~~Dashboard hosting topology~~: decided. The dashboard can share a host with any other role in every environment.
- Authentication provider: Windows sign-in and API keys are implemented; Entra ID is not.

## 16. Official references

- DTFx concepts: https://github.com/Azure/durabletask/blob/main/docs/concepts/core-concepts.md
- DTFx quickstart: https://github.com/Azure/durabletask/blob/main/docs/getting-started/quickstart.md
- Azure Storage DTFx provider: https://github.com/Azure/durabletask/blob/main/docs/providers/azure-storage.md
- Microsoft SQL DTFx provider: https://github.com/microsoft/durabletask-mssql
- Standalone Aspire Dashboard: https://aspire.dev/dashboard/standalone/
- OpenTelemetry with Aspire: https://learn.microsoft.com/dotnet/core/diagnostics/observability-otlp-example
- OpenTelemetry with Application Insights: https://learn.microsoft.com/dotnet/core/diagnostics/observability-applicationinsights

---

**Document intent:** A durable implementation specification for VS Code + GitHub Copilot. No codebase has been generated by this document alone.
