# Department numbering rollout and recovery

## Database migrations

| Migration | SQL Server and PostgreSQL |
|---|---|
| M0468 | Adds a department and family reservation table keyed by the normalized number digest |
| M0469 | Records original and replacement call numbers against permanent call IDs |
| M0470 | Adds durable call renumbering jobs and indexes for job pickup and history |
| M0471 | Adds per-family activation and recorded owners. Installs guards on the numbered source tables |
| M0472 | Adds the reassignment job mode and transfer audit. Existing jobs default to preserve-ownership mode |
| M0473 | Adds expiring server-side reviews, operation audit, normalized history lookups and call-date snapshots for recovery |
| M0474 | Tracks acknowledgement progress for call-number notifications |

The migrations preserve source data, keys, existing counters, manual protocol numbers and existing explicit display numbers. A department and family start unfenced. The upgraded service still checks reservations and existing source values while the family is unfenced. On activation, reservations are seeded from existing active, archived and deleted rows. Call history is also seeded. New writes then reserve a value in the same transaction as the entity write. The database guards enforce that contract.

SQL Server needs JSON support for the existing `OPENJSON` paths and transaction identifiers. PostgreSQL uses its built-in JSON and transaction identifier functions. Use the normal Resgrid FluentMigrator setup for each engine. Review planned schema changes and run the fixtures against the deployed engine versions before cutover.

## Upgrade order

1. Back up the database and rehearse restore in an isolated environment. List API, MVC and worker instances, imports, integrations, bulk tools, and any other process that can write a number.
2. Pause the renumbering worker and apply M0468 through M0474. Confirm the upgraded worker host runs the Call Renumbering Jobs command. Retain the existing number sequence tables and their counters.
3. Deploy the upgraded MVC, API, worker and console binaries. Drain older writers and old archived request processing before activation. Confirm ordinary dispatch create, archived retries, RMS finalization and document creation against the upgraded build.
4. Dry-run each department and family. The result includes source rows, unassigned numbers, duplicate assignments and reservations. Use `--Apply` for a resumable reservation and ownership inventory ahead of cutover. Use `--ListDisputes` to identify the source table and permanent IDs associated with a duplicate from that inventory. Existing duplicate rows remain readable with their published numbers and share a reserved key. Review historical documents using stable IDs.
5. During the department's maintenance window, activate one family at a time. The final inventory runs under database locks and commits together with its activation row. Activation checks the required guards are enabled. Run it with the application stopped or drained for the affected family. Shared source table locks can delay writes from other departments during that operation.
6. Pilot on each engine. Include a department using a November numbering year, a high-volume dispatch department, and one using grouped RMS numbering. Check ordinary allocation, new names after a template change, restoration of a previous template, built-in floors, manual protocol blank and alarm requests. Compare source counts with the inventory and check direct legacy writes are refused.
7. From **Department numbering**, run a preview on a small year before approving a large rewrite. Check saved template, local dates, changed count, and downloaded mapping. Confirm using the saved preview and a reason. Verify the job and its call history after it completes.

```sh
dotnet run --project Tools/Resgrid.Console -- --ReconcileDepartmentNumbers --DepartmentId=12 --Family=call
dotnet run --project Tools/Resgrid.Console -- --ReconcileDepartmentNumbers --DepartmentId=12 --Family=call --Apply
dotnet run --project Tools/Resgrid.Console -- --ReconcileDepartmentNumbers --DepartmentId=12 --Family=call --ListDisputes
dotnet run --project Tools/Resgrid.Console -- --ReconcileDepartmentNumbers --DepartmentId=12 --Family=call --Activate
```

Family values are `call`, `rms-record`, `work-order`, `invoice`, `bid`, `time-report`, `records-request`, `occupancy`, `inspection`, `permit`, `investigation`, `evidence`, `alarm-request`, and `protocol`. The RMS family shares a reservation domain across operational and NERIS incident records. The console command uses the deployment's normal database configuration. Restrict the dispute report to operators with access to its underlying records.

## Compatibility

- Existing templates, identifiers, API property names and integer types retain their contracts. Built-in number floors advance numeric and display values together for restored built-in financial formats. New floors accept gaps and surrounding history stays reserved.
- Protocols preserve manual entry, including blank when appropriate. Saving an explicit automatic numeric-only template selects automatic issuance. A stored legacy-equivalent template from before this distinction retains its manual interpretation until saved explicitly.
- Existing unqualified RMS configuration import keys keep their prior interpretation. Grouped formats accept a key such as `records.run.group.24.next` for a group ID belonging to the department. Review the proposed pattern, shared scope, and floor together in the import workspace. A missing group or an invalid lower floor refuses the write.
- Published department definitions have versioned floor keys. For definition `incident.logs` version 2, use `records.definition.department.incident.logs.2.next` for the department fallback scope or `records.definition.group.24.incident.logs.2.next` for group 24. These keys select the same fallback counters as issuance and leave per-incident counters scoped to their calls. Export the configuration again after a new definition version is published.
- Existing links, signed RMS snapshots, external exports and printed numbers retain their original references. Call number history resolves prior assignments for authorized administrators. Use the permanent call ID when one old number was historically assigned to several calls.

### Archived-call API client migration

V4 clients that send `RecalculateCallNumbers: true` to `Calls/SaveArchivedCall` receive HTTP 403 for new archived calls, before any call is saved. Omit `RecalculateCallNumbers` or send `false`. Completed receipts still replay the original result, and a previously saved request can finish its outstanding steps. To change historical numbering, use the administrator review workflow in Department Call Settings.

## Job handling and recovery

Queued work is durable. The worker locks a job row while applying the approved rewrite and commits the number-only update, claims, history and job status together. Terminating a worker before commit releases the lock and rolls those writes back. The next worker can pick up the job. Duplicate submissions with the same job ID return its stored state. Cancel pending jobs through the job page.

Reviews expire after 15 minutes. Each is stored on the server with its department, administrator, policy, reference date and mapping digest. A changed template, window, eligible call set or proposed mapping requires a fresh review. The worker rechecks administrator authority and defers when a dispatch write holds the department lock. The default policy preserves matching numbers, assigns free numbers to eligible mismatched or disputed calls, and keeps historical values reserved. The review is paged in sets of 100 and its downloadable mapping is logged.

The refresh phase advances the per-call cache version and checkpoints completed search projection batches. After each batch commits, the worker uses the committed call-number history to notify connected clients. It checkpoints each accepted notification and reuses its job-and-call event ID on retry. Delivery is at least once if the worker loses the acknowledgement or stops before saving it.

A cache, search or delivery failure retries with backoff. After five consecutive failures the operation enters **Refresh failed**. Once the dependency is available, use **Resume refresh** on the jobs page to continue from the saved progress. The operation audit distinguishes an unapplied rewrite from a committed rewrite awaiting refresh. Setting `RESGRID:WorkerConfig:CallRenumberingEnabled` to false stops new and queued rewrites while leaving dispatch and committed projection work available.

Use **Review recovery** after the original job completes. The inverse checks current numbers, the saved window, later history and ongoing eligibility. History written under M0473 carries the exact logged date. Earlier history can be checked against the original job's year and the currently stored date. A moved call, new hold, intervening assignment, occupied original number or an originally blank number can block the entire inverse. Review and confirm the inverse as its own operation. Use permanent call IDs and the original operation record when investigating a blocked correction.

## Opt-in historical call number reassignment

Set `RESGRID:WorkerConfig:CallNumberReassignmentEnabled` to true in MVC and the renumbering worker after upgrading both and activating the department's `call` numbering family. The option defaults to false. Leave `CallRenumberingEnabled` enabled for approved jobs to run. Turning off reassignment stops pending transfers and permits committed projection work to finish.

In **Call Settings**, select a reference date in the department's numbering year and choose **Preview historical number reassignment**. The preview sorts existing numbers chronologically among eligible closed calls that share the same rendered scope. Deleted, active, pending, disputed, previously shared and protected calls are ineligible, as are calls linked to an active RMS legal hold. Departments with enrolled or transitioning Advanced Data Protection are ineligible. Reassignment keeps every issued number reserved and preserves sequence counters and floors.

Review the mappings and donor call IDs before approving. An active department administrator must enter a reason and check the approval box. The worker revalidates the approver, eligibility and exact mapping. Each committed transfer records the number, both permanent call IDs, the approver, time, reason and job ID. Search by number in **Call Number History** to see permitted before-and-after assignments. External copies retain their original text, so use permanent call IDs to cross-reference them.

**Review recovery** creates a new inverse preview. Approve it separately. A later number change, changed call date or a new protection can block the entire inverse. Both operations remain in history. M0472 refuses schema rollback after a reassignment job or audit entry exists.

M0473 requires an approval record at the database write boundary. Pending reassignment jobs created under M0472 need a new review. Existing completed transfers remain available in history and can be reviewed for recovery. Compatible preserve-ownership jobs retain their mode and run only when their recalculated mapping still agrees with the approval.

## Rollback and monitoring

- Pause and drain all renumbering workers before rolling back M0474. Downgrade rewinds unfinished jobs with pending notifications to their last acknowledged call, so the older worker can reproject and send the remaining updates. The update is scoped to the pending and failed states using the job-state index, with at most one unfinished job per department. The column removal takes a schema lock, so run the downgrade in a maintenance window.
- Before activation, stop reconciliation and retain whatever was inventoried. Preserve M0468–M0473 after recorded history, ownership or jobs exist. Down migrations protect recorded history and approvals.
- After activation, disable new maintenance if needed and inspect committed job IDs. Keep claims, owners, guards, counters and history authoritative. Roll back to a compatible application build that can reserve numbers in its write transaction. Earlier writers cannot publish changes into an activated family. Restore from a backup only through the deployment's incident procedure.
- Monitor creation latency, rejected source writes, duplicate totals, deadlocks, worker failures, stale previews and projection lag. A guard error means a writer tried to change a numbered row without a usable reservation. Inspect the writer and the committed source row before retrying.
- Run the focused database fixtures on both engines at release. Their synthetic dataset exercises aggregate and preview reads over 100,000 calls and batches the maxima for 800 grouped RMS scopes. Use an environment representative of production to measure full creation and rewrite throughput, p95/p99 dispatch latency, database locking and transaction log or WAL growth before broad deployment. A local fixture result is not a production capacity claim.

### Implementation by phase

| Phase | Current implementation |
|---|---|
| P0 | Scoped call creation and edits, legacy archived-request binding, and a separate, administrator-only historical workflow |
| P1–P3 | Existing per-family counters, a common normalized claim key, reconciliation and source guards, and transactional call, financial, protocol, prevention and RMS allocation |
| P4 | Revision-checked numbering settings, grouped RMS floors, versioned definition floor imports, and the department numbering overview |
| P5 | Durable review and approval, background execution, ownership and operation history, paged previews, cache and client refresh, and reviewed inverse recovery |
| P6 | Disposable database qualification and the staged upgrade and rollback procedure above. Production rehearsal, pilot metrics, browser acceptance and retirement of compatibility paths are rollout activities |

### Verification in this checkout

The solution build passed with build-time web asset compression disabled. The focused run passed 666 tests with 41 platform- or provider-specific skips. Disposable SQL Server and PostgreSQL fixtures exercised upgrade and rollback, ownership fencing, durable approval and audit, atomic exchanges, blocked and successful recovery, protected and held calls, legacy Unicode aliases and archived-call compatibility. The run also covered projection retries and versioned RMS definition floors.

On the synthetic 100,000-call fixtures, the settings count and narrow preview read took 39 ms and 75 ms on PostgreSQL and 372 ms and 535 ms on SQL Server. These are single local measurements and exclude full rewrite execution, cache refresh and dispatch contention.
