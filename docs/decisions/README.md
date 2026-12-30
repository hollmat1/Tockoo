# Decisions

| # | Decision | Why |
|---|---|---|
| 1 | Status store and dispatch are SQL Server only, for every task hub and DAG source. | The specification assumes it, and one transaction can then cover state, dispatch and events. An Azure Storage task hub still needs SQL. |
| 2 | One executable with roles instead of one per component. | The dashboard may share a production host. One package to install and upgrade; splitting is a setting. |
| 3 | Events reach DTFx through an outbox, never directly from the API or agents. | A crash between "saved" and "told the orchestrator" would otherwise lose results. |
| 4 | Scheduling rules live in a pure class outside DTFx. | It can be tested exhaustively without infrastructure, and replay safety is easy to see. |
| 5 | An expired lease never causes a redispatch. | It does not prove the process stopped. Only commands that never started are requeued. |
| 6 | Changing the task hub provider does not move runs. **Resume** restarts one run from its stored state on the current hub. | Explicit, audited and per run. Generations stop the old hub from interfering. |
| 7 | Published content is pinned by hash at first run, for every source. | Files and blobs can be edited behind the API's back. |
| 8 | Sign-in is Windows (Negotiate) or API keys. Without a choice the web role refuses to start. | No insecure default. Entra ID can be added as another mode. |
| 9 | The dashboard is plain JavaScript embedded in the assembly. | No Node.js build, no CDN, works offline and under a strict content policy. |
| 10 | .NET 10 (LTS). | Longest support available for the stable provider packages. |
| 11 | `Database:AutoMigrate` is on by default. | Simple upgrades. Turn it off where the service account may not change the schema. |
| 12 | Reads for the dashboard use snapshot isolation; startup turns on `ALLOW_SNAPSHOT_ISOLATION`. | Lock-based reads deadlocked with scheduling steps and stalled runs for five seconds. |
| 13 | Every table, constraint and index name starts with `Tockoo_`. | The database can be shared without name clashes. DTFx keeps its own tables in the separate `dt` schema. |
| 14 | Cron schedules are part of the versioned definition. The web role starts them, and a unique index allows one run per DAG and time. | Schedule changes are reviewed and audited like job changes, and the web role is the one that reads the DAG source. |
| 15 | `failurePolicy` defaults to `complete`. | A failed run must not hold up the schedule. Its failed jobs can still be retried after it has ended. |
| 16 | A DAG names the DAGs it starts after (`startAfter`). The transaction that ends a run marks it as ready, and the web role starts the follower. | The upstream DAG needs no change, and a crash can neither lose nor repeat a start. A single job waiting for another DAG, and passing data, are left out. |
