# Release notes operations

Resgrid stores CI receipts and publishable release notes in the Author Core database. BackOffice composes and publishes
them. The public changelog shows the approved public edition. EU and self-hosted deployments use a separate replication
path. Published text does not control software deployment.

The system covers public images and apps only: Core, Omni and Relay. Internal repositories and projects never post
receipts, so register producers only for public repositories. Everything a release publishes, its SBOMs included, is
public.

## How the pieces connect

- The release workflows of Core, Omni and Relay post a private build receipt to the Author API
  (`Resgrid.Web.Services`, `POST /api/v4/ReleaseNotes/Builds`), then attach the SBOMs of that build to it
  ([SBOMs](#sboms)). `int-RASF` does the same for the releases it records.
- BackOffice runs the Core release-note services in-process against the same database. Publishers draft notes, select
  receipts, record shipments and publish there.
- Web, the API and the apps read the published catalog once `UseCatalog` is on.
- An EU Mirror polls the Author `Feed`. Self-hosted images embed the public snapshot that Core CI fetches at build time.

The notes of every build come from the `## Summary` section of the merged pull request, as laid out in each repository's
`.github/pull_request_template.md`. An empty Summary falls back to the pull request title, and a commit that no pull
request produced falls back to its subject. The rest of the pull request description is never published.

## Setup order

1. Deploy a build that carries migrations 501 and 507 ([Set up a catalog](#set-up-a-catalog)).
2. Configure the Author hosts with `UseCatalog` still off ([Configure the Author instance](#configure-the-author-instance)).
3. Issue producer credentials and register them ([Register CI producers](#register-ci-producers)).
4. Grant the BackOffice roles and, optionally, drafting inference ([Configure BackOffice](#configure-backoffice)).
5. Set the repository variables and secrets ([Configure GitHub Actions](#configure-github-actions)).
6. Verify each credential, merge a pull request in each repository and confirm its receipt in the Build inbox
   ([Verify and troubleshoot](#verify-and-troubleshoot)).
7. Publish the first release in BackOffice ([Publish and track shipments](#publish-and-track-shipments)), then set
   `UseCatalog=true` on every Core host and BackOffice.
8. Optionally set up the EU Mirror and the self-hosted snapshot ([Replication and offline import](#replication-and-offline-import)).

## Set up a catalog

Run Core migration 501 (`M0501_ReleaseNotes` on SQL Server, `M0501_ReleaseNotesPg` on PostgreSQL) with the normal
database upgrade. It seeds the legacy release as Core 2026.12.1 with its existing translations and dashboard duration.
The initial seed appears only in the authenticated catalog. The original dismissal state still counts as read after
cutover. Verify the 4.1058.0 build floor against deployment records.

## Configure the Author instance

Configure the Core hosts and BackOffice using `RESGRID__ReleaseNotesConfig__<Field>` (or the equivalent JSON key).
BackOffice loads the same static Core configuration as the Core hosts, so most fields can live in the shared
configuration secret. In the Read by column, *All* means every Core host and BackOffice, and *API* means
`Resgrid.Web.Services`.

| Field | Example | Read by | Purpose |
|---|---|---|---|
| Mode | Author | All | Author, Mirror, Snapshot, or Off. Build intake, `Feed` and `PublicSnapshot` answer only in Author mode |
| UseCatalog | true | All | Switch readers from the legacy What’s New manifest to the database. Keep it off until the first release is published |
| FeedSource | us-prod-1 | All | Source epoch, chosen by operators. Required on Author: without it `Feed` and `PublicSnapshot` return 404. A Mirror or Snapshot installation sets the Author’s value. Change it after an authoritative restore |
| FeedScope | restricted | Mirror, Snapshot | Scope consumed by a mirror or imported offline. Defaults to `public` |
| Hosting | saas | All | Leave blank on Resgrid-run deployments, which are detected automatically. Set selfhosted on a stand-alone installation |
| AllowedLinkHosts | resgrid.com,docs.resgrid.com,academy.resgrid.com | All | Exact HTTPS destination hosts for markdown links, docs links, and media. The example is the default |
| AllowedPublicOrigins | https://resgrid.com,https://www.resgrid.com | API | Exact HTTPS browser origins allowed by credential-less CORS on anonymous public endpoints |
| PreviewDepartmentIds | 123,456 | All | Authoring departments eligible for direct preview |
| BuildProducers | JSON array | API | Registered CI producers. See [Register CI producers](#register-ci-producers) |
| ReplicationReaders | JSON array | API | Installations allowed to read `Feed`. See [Replication and offline import](#replication-and-offline-import) |
| FeedUrl | https://api.example/api/v4/ReleaseNotes/Feed | Mirror | Catalog a Mirror polls |
| FeedToken | secret | Mirror | Replication credential, sent as `X-Resgrid-Release-Replication` |
| SyncMinutes | 15 | Mirror | Mirror poll interval, clamped to 1–59 |
| InferenceEndpoint | https://llm.internal/v1 | BackOffice | OpenAI-compatible base URL for draft assistance. Blank disables drafting |
| InferenceModel | | BackOffice | Model name sent to the endpoint |
| InferenceApiKey | secret | BackOffice | Credential for the endpoint |
| InferenceAllowPrivateEndpoint | true | BackOffice | Allow an endpoint on a private or internal address, which is otherwise refused |
| InferenceDailyTokenBudget | 100000 | BackOffice | Combined input and output allowance for drafting, reset at midnight UTC. Set 0 to disable |
| RunningBuild | 4.1066.0 | All | Optional override for deployments where the entry assembly does not carry the image build |
| DevelopmentBuildIsNewest | false | All | Development only: a build without a 4.x version still shows items gated by a build floor |
| BuildRetentionDays | 90 | Not read | Reserved. No job prunes unlinked failed CI receipts yet |
| CompositionRetentionDays | 30 | Not read | Reserved. No job prunes old AI composition drafts yet |

Production and QA Author instances use distinct source epochs, producer identities and credentials. Enable the reader
switch after the migrations, deployment version and feed are verified.

## Register CI producers

Issue a distinct random credential for each producer, and a separate set for QA. A credential must be 32 to 256
characters. Put the credential in a CI secret and configure only its SHA‑256 hex digest on the Author API. Restrict its
environment to trusted publisher jobs.

```bash
TOKEN=$(openssl rand -hex 32)
printf '%s' "$TOKEN" | sha256sum | cut -d' ' -f1
```

```powershell
$token = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(32)).ToLower()
[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($token)))
```

The `BuildProducers` setting is a JSON array. An entry has `name`, `provider`, `project`, `product`, `tokenSha256`,
`pipelines` and `refs`. Names identify the deduplication scope, so keep them stable. Pipeline strings match the
workflow `name:` exactly; `refs` entries match either an exact ref (e.g. `refs/heads/master`) or a prefix wildcard ending
in `*` (e.g. `refs/tags/responder-v*`, `refs/tags/v*`). The setting is not validated at startup: malformed JSON makes
every producer fail with 401, so check it before deploying.

For the Core workflow use provider `github`, project `Resgrid/Core`, pipeline `Dotnet` and ref `refs/heads/master`.
For Omni use project `Resgrid/Omni`, product `omni`, pipelines `Release` and `OTA update (hotfix)`, and refs
`refs/heads/master` and `refs/heads/hotfix`. For Relay use project `Resgrid/Relay`, product `relay`, pipeline `Release`
and refs `refs/heads/master`, `refs/heads/main` and `refs/tags/v*`; a manual Relay run records the branch it was started
from, so add that ref too if pre-releases from other branches should reach the inbox. Relay receipts list every archive
under its platform (`windows`, `linux`, `macos`) and the Docker image as `relay` with platform `docker`, which shipment
confirmation and appliance nomination match on.

```json
[
  {"name": "github-core", "provider": "github", "project": "Resgrid/Core", "product": "core",
   "tokenSha256": "<digest>", "pipelines": ["Dotnet"], "refs": ["refs/heads/master"]},
  {"name": "github-omni", "provider": "github", "project": "Resgrid/Omni", "product": "omni",
   "tokenSha256": "<digest>", "pipelines": ["Release", "OTA update (hotfix)"],
   "refs": ["refs/heads/master", "refs/heads/hotfix"]},
  {"name": "github-relay", "provider": "github", "project": "Resgrid/Relay", "product": "relay",
   "tokenSha256": "<digest>", "pipelines": ["Release"],
   "refs": ["refs/heads/master", "refs/heads/main", "refs/tags/v*"]}
]
```

For `int-RASF` delivery integration (which replaced Changerawr), register a producer with provider `rasf`,
pipeline `release-notes`, the repository project name, and `refs` matching the release tag pattern (e.g. `refs/tags/*`).
Use distinct QA values. Register it only for the public repositories above: an internal repository must not post
release notes receipts.

## Configure BackOffice

Uncomment the release-notes block in `int-BackOffice/deploy/k8s/backoffice.deployment.yaml`: `Author` on the US
production desk and `Mirror` on EU, which is read-only. Provision the Keycloak roles `Backoffice.Releases` for
publishers (draft, publish, withdraw) and `Backoffice.OnPremReleases` for nomination operators; `Backoffice.SuperAdmin`
holds both, and nominations are offered only on the Author desk. Any BackOffice role can open the page. Publishing,
withdrawal and nomination require recent step-up, so publishers need a working step-up method. Draft assistance is
optional; see [Publish and track shipments](#publish-and-track-shipments).

## Configure GitHub Actions

Set the **variable** `RESGRID_RELEASE_NOTES_URL` to the Author `/api/v4/ReleaseNotes/Builds` endpoint and the **secret**
`RESGRID_RELEASE_PRODUCER_TOKEN` to the repository’s own credential. The workflows read the URL from `vars`: stored as a
secret it counts as empty, and the submit step is skipped without an error. When the URL is empty, or the submit fails, the
workflow keeps the receipt as a 14-day run artifact (`release-receipt*`, or `ota-release-receipt-*` for Omni OTA) for
replay.

| Repository | Where to set them | Workflow and receipts |
|---|---|---|
| Core | Environment `BuildEnv` | `Dotnet` on push to master: one receipt per image, with its digest |
| Omni | Each variant environment: `responder`, `unit`, `ic`, `dispatch`, `bigboard` | `Release` (job `release`) and `OTA update (hotfix)` (job `update`): one receipt per variant. A variant environment without them only keeps the artifact |
| Relay | Environment `BuildEnv` | `Release` on push to master or main, `v*` tags and manual runs: one receipt with every archive and the Docker image |

Each workflow also sends its SBOMs with the receipt (see [SBOMs](#sboms)); it needs no further secrets. The SBOM files
are kept in the same replay artifact.

In Core, optionally set the repository variable `RESGRID_RELEASE_PUBLIC_SNAPSHOT_URL` to the Author
`/api/v4/ReleaseNotes/PublicSnapshot` endpoint to embed the public snapshot in distributable images. Set it at
repository level: the snapshot job runs without an environment and cannot see environment variables.

## Verify and troubleshoot

Producers can verify their credential and configured scope without submitting a build by calling
`GET /api/v4/ReleaseNotes/Builds/Verify` with the `X-Resgrid-Release-Producer` header. A 200 returns the bound name,
project, product, pipelines and refs.

```bash
curl --fail-with-body --header "X-Resgrid-Release-Producer: ${RESGRID_RELEASE_PRODUCER_TOKEN}" \
  "${RESGRID_RELEASE_NOTES_URL}/Verify"
```

Once every credential verifies, merge a pull request in each repository, read the submit step of its run, and look for
the receipt in the BackOffice Build inbox. The `POST /api/v4/ReleaseNotes/Builds` endpoint accepts one schema 1 JSON
receipt per producer, project, pipeline, run, attempt and job.

| Status | Meaning |
|---|---|
| 201 | Receipt recorded; the body has its UUID |
| 200 | Exact retry of a recorded receipt; same UUID |
| 400 | The receipt is invalid |
| 401 | Unknown credential, or `BuildProducers` is missing or malformed |
| 403 | The project, product, pipeline or ref is outside the credential’s scope |
| 404 | The API host is not in Author mode |
| 409 | A different payload already uses the same key |

Replay the original receipt file after a network failure. A changed receipt needs a new attempt.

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

For private draft assistance, configure `InferenceEndpoint`, `InferenceModel`, and `InferenceApiKey` on BackOffice, and
`InferenceAllowPrivateEndpoint` when the endpoint is on an internal address. Review and redact each input. Draft jobs
record source fingerprints, the prompt revision and model usage. Requests reserve their maximum token allowance before
calling inference. Requests without a usage response keep that charge for the day.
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

## SBOMs

A release publishes the software bill of materials (SBOM) of each artifact it ships, from the newest build of that
artifact. Producers attach SBOMs to their build receipts; the Author picks the release's SBOMs when it goes live; anyone
can download them.

### Attach SBOMs to a receipt

After the receipt is recorded, `POST /api/v4/ReleaseNotes/Builds/{buildId}/Sboms` with the same producer header attaches
one SBOM to it. A producer can attach SBOMs only to its own receipts.

- The body is a CycloneDX (1.2 or later) or SPDX (2.2 or later) JSON document, at most 50 MiB. Send it with
  `Content-Encoding: gzip` to save bandwidth; the 50 MiB limit applies to the expanded document.
- `subject` is the name of the receipt artifact the SBOM describes. Add `platform`, `architecture` or `variant` when
  several artifacts share a name. Leave `subject` out for an SBOM of the whole build: it stands in for every artifact
  of that build that has none of its own.
- A build has one SBOM per subject. The stored document is exactly what was uploaded, kept once however many builds
  share it.

| Status | Meaning |
|---|---|
| 201 | SBOM attached; the body has its `sha256`, format, spec version and component count |
| 200 | The same document is already attached for that subject |
| 400 | Not a supported SBOM, a malformed gzip body, text that looks like a credential, or a subject that matches no artifact (or several) |
| 401 | Unknown credential |
| 404 | No such receipt for this producer, or the API host is not in Author mode |
| 409 | A different document is already attached for that subject |
| 413 | Larger than 50 MiB |
| 415 | A `Content-Encoding` other than gzip |

`scripts/release-notes/submit-build.py` attaches SBOMs after the receipt: repeat `--sbom ARTIFACT=PATH` for each
artifact, or `--sbom PATH` for the whole build. A failed SBOM does not undo the receipt; the script exits non-zero so
the replay artifact is kept, and replaying the same files is safe.

```bash
python3 scripts/release-notes/submit-build.py release-build.json \
  --sbom resgridwebcore=release-sbom.cdx.json
```

What each producer sends:

| Producer | SBOMs |
|---|---|
| Core `Dotnet` | Syft scan of each pushed image by digest, attached to that image's artifact |
| Relay `Release` | Syft scan of each archive (extracted) and of the Docker image, each attached to its artifact |
| Omni `Release` | The App Bundle and IPA SBOMs (`<package>.cdx.json`), and the app's npm production packages as the whole-build SBOM for the web export, Docker image and Electron installers |
| Omni `OTA update (hotfix)` | The app's npm production packages as the whole-build SBOM |
| `int-RASF` | The SBOM uploaded for each receipt artifact's digest, and the whole-version SBOM (or the factory SBOM of the commit) as the whole-build SBOM |

Generation is advisory everywhere: a failed scan sends the receipt without that SBOM.

### Which SBOMs a release publishes

Each time a release is saved Live (**Go live** or **Publish changes**), the Author sets its SBOMs from its builds; an
editor cannot set them. It considers the shipped builds (or the selected builds when nothing has shipped yet) that
succeeded and belong to the same product, and for Omni the same variant. Each artifact, by name, variant, platform and
architecture, comes from the newest of those builds: its own SBOM from that build, otherwise that build's whole-build
SBOM. An older build's SBOM never stands in for a newer build. A build with no artifacts contributes its whole-build
SBOM.

The **Go Live & Lifecycle** tab in BackOffice lists the SBOMs going live would publish and warns about artifacts without
one. The warning does not block going live. To add a missing SBOM, attach it to that build and publish changes. The
Build inbox lists each receipt's SBOMs.

### Download

`GET` or `HEAD /api/v4/ReleaseNotes/Sboms/{sha256}` is anonymous. It serves an SBOM only while a live release lists it,
gzip-compressed when the client accepts gzip, with its hash as the `ETag`. `PublicRelease` lists each release's SBOMs with
an absolute `url`; the member release views list them with a relative `Path`. An Omni release lists the SBOMs of the
platforms the reader can see.

A Mirror carries the SBOM list in its feed and redirects downloads to the Author origin of its `FeedUrl`. A self-hosted
installation (`Snapshot`) shows the list without downloads.

Allow 50 MiB request bodies to `/api/v4/ReleaseNotes/Builds/*/Sboms` on any proxy in front of the Author API (for
nginx, `client_max_body_size 50m`).

## Replication and offline import

Set `ReplicationReaders` on the Author API to a JSON array containing `name` and `tokenSha256` for each authorized
installation, for example `[{"name": "eu-prod", "tokenSha256": "<digest>"}]`. Issue the reader credential the same
way as a producer credential, 32 to 256 characters. On a restricted Mirror set `Mode=Mirror`, `UseCatalog=true`,
`FeedUrl` to the Author `/api/v4/ReleaseNotes/Feed`, `FeedToken` to the matching secret, `FeedScope=restricted` and
`FeedSource` to the Author’s value. On a public Mirror use `/PublicSnapshot` and omit the replication credential. Both
modes check the expected `FeedSource`. Rotate identities independently and remove obsolete reader grants from the list.

The worker schedules the Mirror poll (worker 109) only in Mirror mode, every `SyncMinutes`. A failed poll preserves the
imported dataset. A fresh full snapshot reconciles it after a cursor reset. Keep the same scope when updating an offline
appliance catalog. Set `RESGRID_RELEASE_PUBLIC_SNAPSHOT_URL` in Core CI to embed the public snapshot in distributable
images. A self-hosted installation runs `Mode=Snapshot`, `UseCatalog=true`, `Hosting=selfhosted`, `FeedScope=public`
and the Author’s `FeedSource`; its worker imports the embedded snapshot at startup.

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
