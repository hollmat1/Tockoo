# Tockoo

A self-hosted scheduler that runs programs, batch files and PowerShell scripts on specific Windows machines, in the order a dependency graph (DAG) allows. It survives restarts, retries failed jobs, keeps full history and has a web dashboard. Runs are orchestrated by the Durable Task Framework (DTFx).

- [Specification](SCHEDULER_SPECIFICATION.md), including the progress checklist
- [Architecture](docs/architecture.md) and [decisions](docs/decisions/README.md)
- [Operations](docs/operations.md): installing, configuring, recovering

## Try it locally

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

## Start a DAG on a schedule

Add a cron schedule to the definition and publish it:

```json
"schedule": { "cron": "0 2 * * MON-FRI", "timeZone": "Europe/London" }
```

The dashboard shows the next start and lets operators pause it. See [Operations](docs/operations.md#schedules) for overlapping and missed starts. DAGs without a schedule start only by hand.

## Tests

```powershell
dotnet test
```

The end-to-end tests start real host processes. They need `TOCKOO_TEST_SQL` (a connection string that may create databases) and Azurite on its default ports, and are skipped when the variable is not set.
