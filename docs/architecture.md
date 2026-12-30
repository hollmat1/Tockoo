# Architecture

One program, `Tockoo.Host`, plays any combination of three roles, set by `Host:Roles`:

| Role | Does | Talks to |
|---|---|---|
| `Web` | Dashboard, API, DAG catalogue | Status database, DAG source |
| `Orchestrator` | Decides what runs next (DTFx worker), relays events, sweeps leases, retention | Status database, task hub |
| `Agent` | Runs commands addressed to this machine | Status database |

All three in one Windows service is a supported production layout. So is one service with everything plus agent-only services on the other machines, or a separate web host.

## How a run flows

1. The API stores the run, a copy of its DAG and a `Start` event in **one transaction**.
2. The event relay creates the DTFx orchestration. All later news (results, lost leases, operator actions) reaches it through the same `Tockoo_RunEvents` outbox, in order and at least once.
3. The orchestration feeds events to `SchedulingEngine`, a pure state machine, and gets a plan: state changes plus jobs to dispatch.
4. One activity applies the plan in one transaction. Plans are numbered, so repeating one has no effect.
5. The agent whose node ID matches claims the command, runs it, and stores its result together with a `JobCompleted` event.

Because of this, neither the API nor the agents need access to the task hub, and the status database is always the authority.

## Guarantees and their limits

- **Right machine only.** Commands carry a target node; claiming, starting and completing all check it in SQL, and the agent checks again.
- **No silent repeats.** A command that started is never started again automatically unless its result is known to be a failure, or the job is marked `"idempotent": true`.
- **Not exactly once.** If a machine loses power mid-command nobody can know what it did. The attempt ends as `Unknown` and an operator decides.
- On Windows, a command and everything it starts belong to a job object. If the agent dies, Windows ends them, so there are no orphans. Scripts therefore cannot leave background processes behind.

## Rules beyond the specification

- `failurePolicy`: `waitForIntervention` (default) keeps a run open while a failed job blocks others; `complete` ends it.
- A run ends as `Failed` if any job stayed blocked or none succeeded, and as `CompletedWithFailures` if everything that could run did.
- Retrying a failed job in an ended run reopens that run from its stored state as a new orchestration *generation*. Older generations can no longer change it.
- A manual retry starts a fresh automatic-retry budget.
- `acceptSkipped` on a soft dependency lets a skipped upstream count as finished.
- Batch files: arguments containing quotes, `%`, `!` or line breaks are refused, because `cmd.exe` cannot quote them safely.
