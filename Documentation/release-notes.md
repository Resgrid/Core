# Release notes operations

Resgrid stores CI receipts and publishable release notes in the Author Core database. BackOffice composes and publishes
them. The public changelog shows the approved public edition. EU and self-hosted deployments use a separate replication
path. Published text does not control software deployment.

## Set up a catalog

Run Core migration 501 on SQL Server or PostgreSQL. It seeds the legacy release as Core 2026.12.1 with its existing
translations and dashboard duration. The initial seed appears only in the authenticated catalog. The original dismissal
state still counts as read after cutover. Verify the 4.1058.0 build floor against deployment records.

Configure the Core hosts and BackOffice using `RESGRID__ReleaseNotesConfig__<Field>` (or the equivalent JSON key).

| Field | Example | Purpose |
|---|---|---|
| Mode | Author | Author, Mirror, Snapshot, or Off |
| UseCatalog | true | Switch readers from the legacy What’s New manifest to the database |
| FeedSource | us-prod-1 | Source epoch, chosen by operators. Change it after an authoritative restore |
| FeedScope | restricted | Scope consumed by a mirror or imported offline |
| Hosting | saas | Set selfhosted on a stand-alone installation |
| AllowedLinkHosts | resgrid.com,docs.resgrid.com,academy.resgrid.com | Exact HTTPS destination hosts for markdown links, docs links, and media |
| AllowedPublicOrigins | https://resgrid.com,https://www.resgrid.com | Exact HTTPS browser origins allowed by credential-less CORS on anonymous public endpoints |
| PreviewDepartmentIds | 123,456 | Authoring departments eligible for direct preview |
| InferenceDailyTokenBudget | 100000 | Combined input and output allowance for drafting, reset at midnight UTC. Set 0 to disable |
| BuildRetentionDays | 90 | Retention period (days) for pruning unlinked failed CI receipts |
| CompositionRetentionDays | 30 | Retention period (days) for pruning old AI composition draft records |
| RunningBuild | 4.1066.0 | Optional override for deployments where the entry assembly does not carry the image build |

Production and QA Author instances use distinct source epochs, producer identities and credentials. Enable the reader
switch after the migrations, deployment version and feed are verified. Provision `Backoffice.Releases` for publishers
and `Backoffice.OnPremReleases` for nomination operators. Publishing, withdrawal and nomination require recent step-up.

## Register CI producers

Issue a distinct random credential for each producer. Put the credential in a CI secret and configure its SHA‑256 hex
digest on the Author API. Restrict its environment to trusted publisher jobs. The `BuildProducers` setting is a JSON
array. An entry has `name`, `provider`, `project`, `product`, `tokenSha256`, `pipelines` and `refs`. Names identify
the deduplication scope. Pipeline strings match the receipt exactly; `refs` entries match either an exact ref
(e.g. `refs/heads/master`) or a prefix wildcard ending in `*` (e.g. `refs/tags/responder-v*`, `refs/tags/v*`).
For the Core workflow use provider `github`, project `Resgrid/Core`, pipeline `Dotnet` and ref `refs/heads/master`.
For `int-RASF` delivery integration (which replaced Changerawr), register a producer with provider `rasf`,
pipeline `release-notes`, the repository project name, and `refs` matching the release tag pattern (e.g. `refs/tags/*`).
Use distinct QA values.

Set `RESGRID_RELEASE_NOTES_URL` to the Author `/api/v4/ReleaseNotes/Builds` endpoint. Set
`RESGRID_RELEASE_PRODUCER_TOKEN` to the configured credential. Producers can verify their credential and configured
scope without submitting a build by calling `GET /api/v4/ReleaseNotes/Builds/Verify` with the
`X-Resgrid-Release-Producer` header. The `POST /api/v4/ReleaseNotes/Builds` endpoint accepts one schema 1 JSON receipt per
producer, project, pipeline, run, attempt and job. Success returns 201 and a receipt UUID. An exact retry returns the
same UUID with 200. A different payload using the same key returns 409. Replay the original receipt file after a network
failure. A changed receipt needs a new attempt.

See the [schema 1 receipt format](../scripts/release-notes/build-receipt.v1.schema.json). To submit an existing payload
manually, use the same producer header as the publisher script.

```bash
curl --fail-with-body --request POST \
  --header 'Content-Type: application/json' \
  --header "X-Resgrid-Release-Producer: ${RESGRID_RELEASE_PRODUCER_TOKEN}" \
  --data-binary @receipt.json "${RESGRID_RELEASE_NOTES_URL}"
```

GitHub Actions can prepare a receipt with `scripts/release-notes/github-receipt.py`. Use the same
`scripts/release-notes/submit-build.py` publisher from any agent. Build completion and production confirmation are
separate actions. Add immutable digests and artifact versions when available, and omit customer data and logs.

A TeamCity build-finish step can create and submit the same receipt. Supply the TeamCity parameters through the runner’s
argument mechanism or environment variables. The script takes the exact project, pipeline and ref bound to the
producer. Preserve the resulting file as a private artifact for retry.

```bash
python3 scripts/release-notes/teamcity-receipt.py \
  --project "${TEAMCITY_PROJECT}" --pipeline "${TEAMCITY_BUILD_CONFIG}" \
  --build-id "${TEAMCITY_BUILD_ID}" --version "${BUILT_VERSION}" \
  --ref "${BUILT_REF}" --commit "${BUILT_COMMIT}" --product core --status succeeded \
  --notes source-notes.md --artifacts artifacts.json --output receipt.json
python3 scripts/release-notes/submit-build.py receipt.json
```

## Publish and track shipments

Open **Releases → Release notes** in BackOffice. Select the product and, for Omni, the variant. Reserve the draft and
lock the version before a distributable build. After CI completes, select contributing receipts in Build inbox. Record
the actual production or store shipment with its final artifact build and destination. Product download destinations
(`Targets[].Destination`) are validated against a dedicated product allowlist (Apple App Store, Google Play,
`https://github.com/Resgrid/Omni/releases/...`, `https://github.com/Resgrid/Relay/releases/...`, plus `AllowedLinkHosts`)
so external store/release hosts never need to be opened in editorial markdown prose. A Core build needs its real
deployment evidence. Each available Omni platform needs evidence for its own matching variant and version.
For Omni, review the outstanding changes on each target, record cherry-pick change aliases, explicit exclusion
dispositions, or shipment rollbacks as needed, and document the checked source range when the receipt history
is missing or ambiguous. Android, iOS, web, desktop and OTA targets track their own delivery coverage.
Reviewed historical Changerawr exports can be imported through the BackOffice **Import History** drawer (`HistoricalImport`),
which permits publishing reviewed historical records without live CI shipment receipts while excluding them from
appliance nomination.

For private draft assistance, configure `InferenceEndpoint`, `InferenceModel`, and `InferenceApiKey` on BackOffice.
Review and redact each input. Draft jobs record source fingerprints, the prompt revision and model usage. Requests reserve
their maximum token allowance before calling inference. Requests without a usage response keep that charge for the day.
The model returns English suggestions with source receipt references. Accepted items start
as member-only. Review the final text, mark each public item explicitly, and write the public title and summary.
Keep release boundaries, release notes and artifacts separate from internal source text.

The anonymous endpoints `Public`, `PublicRelease`, and `PublicSnapshot` (supporting both `GET` and `HEAD`) return the
separate public edition with credential-less CORS restricted to `AllowedPublicOrigins`. `int-Public` fetches `Public`
and `PublicRelease` at runtime. `PublicSnapshot` exports the same approved audience for an installation. `Feed` requires
a replication credential and publishes member-visible content, including admin items. Service-authenticated Relay clients
(such as `SystemApiKey` sessions) can query `GetRelayUpdate` and `GetRelayWhatsNew` to read public Relay update notices
and summaries without member read state or preview exposure. The receiving Core still checks member and department
permissions. Keep restricted exports and credentials out of CI and public images.

## Replication and offline import

Set `ReplicationReaders` on the Author API to a JSON array containing `name` and `tokenSha256` for each authorized
installation. On a restricted Mirror configure `FeedUrl` with `/Feed`, `FeedToken` with the matching secret and
`FeedScope=restricted`. On a public Mirror use `/PublicSnapshot` and omit the replication credential. Both modes
check the expected `FeedSource`. Rotate identities independently and remove obsolete reader grants from the list.

The scheduled worker polls Mirror catalogs. A failed poll preserves the imported dataset. A fresh full snapshot
reconciles it after a cursor reset. Keep the same scope when updating an offline appliance catalog. Set
`RESGRID_RELEASE_PUBLIC_SNAPSHOT_URL` in Core CI to embed the public snapshot in distributable images.

Transfer offline snapshots through a trusted channel and verify the checksum separately. Use the Core console to
validate before applying. Set `Mode=Snapshot`, `FeedSource` and `FeedScope` for the file being transferred.

```text
Resgrid.Console --ImportReleaseNotes --File=/path/to/verified/snapshot.json
Resgrid.Console --ImportReleaseNotes --File=/path/to/verified/snapshot.json --Apply
```

## Appliance nominations

A publisher records when an exact digest set shipped to production. An on-prem release operator can nominate a Core or
Relay release and inspect its immutable artifact set and publication hash in BackOffice. Core nominations verify exact
matching digests across the same deployed commit for all six mandatory Core images (`resgridwebcore`, `resgridwebservices`,
`resgridwebevents`, `resgridwebmcp`, `resgridwebtts`, `resgridworkersconsole`) and also capture optional sidecar images
(`resgridwebbroker`, `resgridtrackergateway`, `resgridsealing`) when present in the production receipt set. Historical
imports and the legacy initial seed cannot be nominated. Revocation stays on the nomination record and writes a
BackOffice audit entry (`ReleaseNominationCreated` / `ReleaseNominationRevoked`).
Appliance qualification, signing, and site offers use the companion appliance stack. Keep production distribution
disabled until that stack verifies the nominated set and enforces its revocation state.
