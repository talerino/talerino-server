# Talerino independent release review · 2026-12-31

**Verdict — No. Keep this build in pre-release.** An incomplete key store can lead to replacement keys. A nightly backup can report success without including the keys needed for recovery. Hold stable promotion until R-01 through R-04 are resolved and a restore has been demonstrated on an empty replacement machine.

Reviewed commit `3b725cae0e7254eca0b2b23b236d3759b12a2465`  
Previous commit `87b656429f774f2609ab2053c47af24e8656c1ac`  
[Comparison of 158 changed files](https://github.com/talerino/talerino-server/compare/87b6564...3b725ca)

This is a partial independent engineering review of selected source files at the pinned revision. It does not certify security or runtime isolation. All line references use that revision.

## Evidence and limits

The GitHub connector supplied the comparison and selected source files. A complete checkout was unavailable. The environment lacked .NET, PostgreSQL and Docker. No live Talerino instance was contacted.

| Check | Result |
|---|---|
| deploy/backup.test.sh | Passed with stand-ins |
| deploy/ensure-settings.test.sh | Passed with stand-ins |
| deploy/publish.test.sh | Passed with stand-ins |
| Bash syntax of retrieved deployment scripts | Passed |
| Additional mixed-source backup case | Failed with stand-ins, see R-02 |
| dotnet test ctrack.slnx and Docker integration suites | Not run |

## Findings

| ID | Severity | Area | Finding | Evidence |
|---|---|---|---|---|
| R-01 | High | First start | A partially populated key store can trigger generation for existing data. | Confirmed in code |
| R-02 | High | Backup | The nightly script can succeed without document and sign-in recovery artifacts. | Reproduced |
| R-03 | High | Backup | Validation does not read complete document contents. | Confirmed in code |
| R-04 | High | Updates | An absent copy directory permits migration without a copy. | Confirmed in code |
| R-05 | Medium | First start | Concurrent preparation shares temporary names and lacks an installation-wide lock. | Confirmed in code |
| R-06 | Medium | Recovery | Environment overrides replace stored values without coordinating migration. | Confirmed in code |
| R-07 | Medium | Undo | Separate database renames leave an interruption window. | Confirmed in code |
| R-08 | Medium | Plugins | Manual update instructions omit plugin container recreation. | Confirmed in code and guide |
| R-09 | Medium | Releases | Stable promotion can succeed without Docker Hub publication. | Confirmed in code |
| R-10 | Medium | Browser storage | Mobile sharing puts receipts into persistent browser Cache Storage. | Confirmed in code |
| R-11 | Low | Installation | Beginner recovery instructions depend on advanced deployment guides. | Confirmed in documentation |
| R-12 | Medium | Calendar | An exhausted repeating event may create an obsolete planned cost. | Suspected |

### R-01 · Incomplete key storage

`src/Ctrack.Migrator/Prepare.cs:46–103`

Preparation checks for PG_VERSION and refuses missing non-bank keys on an initialized database only when the stored dictionary is empty. A partial dictionary is treated as an older installation needing new keys. The parser also accepts empty values. Administrators restoring incomplete storage could lose access to existing records.

Test each required key missing, empty, malformed and unreadable in a disposable initialized fixture. Require failure before any persistent changes. Validate a versioned manifest before generation. Permit new keys only for explicitly identified transitions where existing records could not depend on them.

### R-02 · Missing recovery artifacts despite success

`deploy/backup.sh:14–24,41–65` and `deploy/backup.test.sh:1–35`

The script loads volume keys only when CTRACK_SIGNIN_KEY is absent from .env. Mixed configurations can therefore skip retrieval of other required keys. The artifact writes are conditional.

Reproduction used the existing test harness through line 30. In its temporary stack/.env, keep CTRACK_SIGNIN_KEY and remove CTRACK_FILES_KEY and CTRACK_PASSWORD_KEY. Leave the simulated show-keys output unchanged. Run the harness backup function with A=1 and inspect BACKUP_DIR.

The script exited successfully and printed `backup 20261231T143220Z done`. The output contained the main and admin database dumps, files archive and manifest. Both files-*.key.age and signin-*.keys.age were absent. Four artifacts were produced instead of six. Docker, age and remote storage were simulated. This verifies artifact selection only.

Resolve all effective keys before starting, validate every required artifact before declaring success and include the mixed-source case in the suite. A user relying solely on this copy may lack the material necessary to restore documents and sign-in.

### R-03 · Document verification

`src/Ctrack.Migrator/SystemBackup.cs:113–149,157–173`, `src/Ctrack.Core/FileVault.cs:129–134`, `src/Ctrack.Migrator/Program.cs:26–36`

MissingAsync checks filenames and whether a wrapped document key opens. It does not authenticate the complete stored file. The separate restore checker performs a deeper check. Users with damaged storage may see a reassuring backup status before discovering an unreadable document.

Test a synthetic damaged document with unchanged metadata and a valid key. Distinguish archive creation, key checks, full content verification and successful restoration. A background verification pass is acceptable if the status stays explicit.

### R-04 · Missing update-copy storage

`src/Ctrack.Migrator/BeforeUpdate.cs:26–40`, `src/Ctrack.Migrator/Program.cs:63–74`, `deploy/docker-compose.yml:93–94`

An unavailable directory returns null before the existing database and pending migrations are examined. The caller treats null as permission to proceed. The supplied stack normally mounts the directory. An explicit CTRACK_COPY_BEFORE_UPDATE=false override also exists.

Test an initialized disposable database with a pending migration and unavailable copy storage. Require unchanged migration history and an unsuccessful exit. Establish whether a copy is needed before evaluating storage, then fail closed unless an explicit documented bypass applies.

### R-05 · Concurrent preparation

`src/Ctrack.Migrator/Prepare.cs:55–100,163–177`

Independent preparers can read the same initial state and share .new filenames. Individual file replacement does not serialize generation and distribution. Actual loss was not reproduced.

Run concurrent preparation in a disposable installation and interrupt it at each write stage. Verify convergence of all service configurations on one stored key set. Lock the master volume before reading and keep the lock through durable storage and repeatable distribution.

### R-06 · Changing initialized secrets

`src/Ctrack.Migrator/Prepare.cs:66–94,125–146`, `deploy/docker-compose.yml:74–75`

Environment values take precedence. Changed values replace stored values after a .before copy. This operation does not re-encrypt records or change established PostgreSQL role passwords. Operators editing .env may lose access or see database authentication failures.

Test changes against a populated synthetic installation. Ordinary startup should refuse unexpected changes with recovery guidance. Give password changes, original-key recovery and intentional rotation separate operations.

### R-07 · Interrupted database replacement

`src/Ctrack.Migrator/BeforeUpdate.cs:77–92`

Undo restores into a separate database and retains the original. The two independent renames can leave the production name absent after interruption. Permanent loss was not established.

Interrupt a disposable restore between renames and verify safe completion or reversal on restart. Persist names and recovery progress, and recognize incomplete replacements before starting another restoration.

### R-08 · Manual plugin updates

`docs/easy-install.md:59`, `deploy/start-stack.sh:14–25`, `deploy/docker-compose.yml:155–171`

Pulling images and starting existing containers does not recreate them. The automated script explicitly prepares new plugin containers and restores the previous running set. Manual installations may retain older plugin versions.

Compare the running image with the new stack after following only the manual procedure. Document equivalent recreation and restart steps, including legacy bank-key migration where applicable.

### R-09 · Stable publication

`.github/workflows/stable.yml:41–51`, `deploy/docker-hub.sh:5–10`, `deploy/publish.test.sh:35–37`

With no Docker Hub token the helper exits successfully. GitHub promotion can continue. The existing test specifically expects this behavior. Docker Hub users may remain on an older release.

If Docker Hub is required, stop promotion when publication is unavailable. Otherwise identify it as optional and report each distribution channel separately. Verify promoted manifests against recorded tested digests.

### R-10 · Shared receipt storage

`web/public/sw.js:14–32`, `web/src/shared.ts:21–40`

The mobile share handler stores incoming images, PDFs and filenames in Cache Storage. The 24-hour retrieval check depends on application processing. A guaranteed deletion deadline was not established. No cross-account exposure or ordinary financial API caching was demonstrated.

Document temporary local storage and test cleanup after import, cancellation, termination, logout and expiry.

### R-11 · Beginner recovery journey

`docs/easy-install.md:33–67`, `docs/operations.md:82–91,136–188`

Home operators must consult advanced deployment instructions for essential recovery operations. Walk through a two-file installation on an empty replacement machine and publish the complete verified sequence alongside the beginner guide.

### R-12 · Exhausted event schedule

`src/Ctrack.Api/EventEndpoints.cs:88–100`

The due-date expression falls back to the original date when event_day returns null. A recurring event with no remaining occurrences may create an active overdue cost. This is a hypothesis pending execution.

Create an already-ended repeating event and add an expected payment. Check whether an active cost appears. If confirmed and unintended, distinguish exhausted schedules from single events.

## Numbered claims

| Claim | Result | Basis |
|---|---|---|
| A1 No replacement keys for existing data | Broken | R-01 |
| A2 Preserve all legacy keys including bank | Not checked | Legacy import exists, upgrade matrix not run |
| A3 Container secret isolation | Not checked | Runtime boundaries unverified |
| A4 Interruption and concurrency never lose data | Not checked | R-05, loss not reproduced |
| A5 Password fidelity and safe handling through every layer | Not checked | Complete stack unavailable |
| B1 Account disclosure through response or timing | Not checked | No independent authentication assessment |
| B2 Console administrator cannot access user accounts | Not checked | Same limitation |
| B3 Reset preserves second factor and recovery codes | Not checked | Same limitation |
| B4 Confirmed reset destinations only | Not checked | Same limitation |
| B5 Link reuse, guessing and destination integrity | Not checked | Same limitation |
| B6 Mail and quota limits | Not checked | Same limitation |
| B7 Address and link handling in logs and mail history | Not checked | Same limitation |
| C1 Mandatory copy before database changes | Broken | R-04 |
| C2 Undo preserves database and exact permissions | Not checked | R-07, permission equivalence untested |
| C3 Restricted copy access and retention | Not checked | Mounts and cleanup exist, runtime unverified |
| C4 Same build everywhere and safe retries | Broken | R-09 disproves universal publication. Retry and digest equivalence unverified |
| C5 Workflow permissions and command input safety | Not checked | No adversarial assessment |

## Recheck of PR #170

Static assessments apply to the inspected paths. PostgreSQL-backed regression tests remain outstanding.

| Prior ID | Assessment | Evidence |
|---|---|---|
| F-01 | Partly fixed | Missing files and unusable wrapped keys are detected. R-02 and R-03 remain. |
| F-02 | Partly fixed | db/migrations/0061_review_fixes.sql:6–23 and ForecastEndpoints.cs:199–218 consider matching communities and filter shared initialization. Other output paths unverified. |
| F-03 | Partly fixed | 0061_review_fixes.sql:25–76 accounts for skips and final occurrences. R-12 needs execution. |
| F-04 | Fixed in inspected code | Endpoints.cs:337–374 and Instalments.cs:51–64 return on replay or conflict before continuing creation. |
| F-05 | Fixed for agreed semantics | 0061_review_fixes.sql:78–92 checks version, assigned agent and reading state in the update. Late acceptance is reasonable for an immutable version still owned by the same agent with no completed result. |
| F-06 | Fixed in inspected code | Notifications.cs:86–98 excludes delivered reminders before limiting to 20. |
| F-07 | Fixed in inspected code | InventoryEndpoints.cs:452–453 returns before scheduling the demo external lookup. |
| F-08 | Partly fixed | CostCentreEndpoints.cs:137 and ExportEndpoints.cs:257 condition amounts on detail visibility. Other paths unverified. |
| F-09 | Fixed in inspected code | ForecastEndpoints.cs:105–121 validates budget currency before inserting. |

## Installation, image and plugin coverage

The README and easy-install journey document stack download, minimal .env configuration, startup, first account, key export, second invitation and destructive removal. The entire sequence was assessed from text and selected code only. Backup setup and replacement-machine restoration need a beginner walkthrough. See R-04, R-07 and R-08 for updates and undo. Total key-volume loss has a guard when PostgreSQL is initialized. Partial key loss is covered by R-01. Documents require the original files as well as keys.

WebPages.cs:45–55 sets immutable caching for assets and revalidation for other static content. No general response cache was observed in the service worker. R-10 covers incoming shared files. Full browser, CSP, API headers and container reachability remain unverified.

Compose references bank and example plugin builds 101. Neither external repository nor deployed isolation was independently assessed. Community invitation identity, administrator and cross-user privacy, email recovery, real names, addresses, keys and server addresses across the full repository remain unchecked. No independent security approval is given.

## Release acceptance

1. Resolve R-01 through R-04. Preserve initialized keys, require recovery artifacts, verify documents and prevent unprotected migrations.
2. Test concurrent preparation, interrupted undo, intentional rotation, manual plugin upgrades and the calendar edge case.
3. Run the complete .NET suite with PostgreSQL 17 and all deployment suites. Record fresh x86-64 and ARM installations and an upgrade from the previous published version.
4. Restore to an empty machine, compare known balances, open restored documents and demonstrate sign-in. Record the last successful verification separately from backup creation.
5. Obtain independent authentication, privacy and deployed plugin-boundary verification before general release.
