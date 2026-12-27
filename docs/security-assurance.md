# Security assurance for NETrock v3

## Decision for a deployment owner

**Use controlled staging only.** Before admitting customers, record evidence for every P0 gate and commission an independent professional assessment of the deployed application. Retest fixes and require zero unresolved critical or high findings.

Keep staging internal, with synthetic records and the assistant off. Test integrations in isolation with synthetic payloads. Before exposing staging to a network, verify unique secrets, TLS, trusted proxies, database role separation and operator MFA. Leave external identity providers disabled unless their MFA and recovery policies meet the same standard.

The supported starting point is one API process, a primary PostgreSQL 18 database and an explicitly trusted frontend. One workspace is the installation default. Multiple workspaces use the same permission checks. Each adopter is responsible for preserving those checks in new features.

This assessment compares the shipped [v3.0.0 baseline](https://github.com/fpindej/netrock/releases/tag/v3.0.0) with the changes tracked under [#863](https://github.com/fpindej/netrock/issues/863). It combines automated checks, AI-assisted review and synthetic rehearsals. No customer data, existing application databases or real provider credentials were used. No independent professional penetration test, ASVS certification or evaluation of a particular cloud deployment took place.

### What changed since the previous reviews

- [#816](https://github.com/fpindej/netrock/issues/816) established a single-workspace PostgreSQL baseline. It could not prove isolation of memberships introduced later. Keep the fast tests and require the database suite with skip and discovery checks in release CI.
- [#590](https://github.com/fpindej/netrock/issues/590) introduced explicit workspace routes. The platform operator provisions and recovers workspaces. Operating one still requires a separate membership. Owning a workspace authorizes local administration. A role called Admin means only the permissions assigned in that workspace.
- [#832](https://github.com/fpindej/netrock/issues/832) specified multiple replicas and real upgrades. Two hosts with independent database pools exercise revocation, and the populated upgrade is rehearsed separately. Process-local caches and rate limits still limit this recommendation to one API process. Track horizontal scaling separately in [#886](https://github.com/fpindej/netrock/issues/886).

## Deployment gates

Severity below describes potential impact if a control is missing. Exposure depends on how the application is deployed. The gate owner should record the date, release commit, result and a redacted evidence link.

| Priority and owner | When it matters | Required evidence |
| --- | --- | --- |
| P0 · Identity operator | High impact for projects initialized before the changes or using shared sample secrets | Supply unique external JWT and OAuth encryption secrets before startup. Check repository history, CI artifacts and backups for previous copies. Rotate any exposed values. Prove an independent sign-in path first, plan fresh sign-ins and replace encrypted OAuth credentials. Verify the assistant uses a separate secret. |
| P0 · Access administrator | High impact for privileged sessions | Record TOTP enrollment and a successful two-factor sign-in for every platform role holder, including delegated roles, and each workspace owner. Require a review of Connected Accounts before granting access. Recheck after recovery, an administrative 2FA reset or a role change. Verify MFA and recovery policies on every enabled provider. NETrock does not enforce enrollment. Without local 2FA or a platform role, an owner can still be linked by verified email. See [OWASP MFA guidance](https://cheatsheetseries.owasp.org/cheatsheets/Multifactor_Authentication_Cheat_Sheet.html). |
| P0 · Database operator | High impact for every installation | Rehearse preparation and restore on an isolated copy with synthetic records. Use a distinct offline owner, restricted application login and protected backup identity. Verify forced policies under the runtime login, separate workspaces, full row counts after restore and erasure replay. Verify database and backup access restrictions, including the Data Protection key ring. |
| P0 · Deployment operator | High impact when the proxy, application or object store is reachable across a trust boundary | Supply an explicit API base, configure trusted proxy addresses, restrict direct access and require TLS across boundaries. Test forwarded client identity, rejected origins, callback addresses, object privacy and per-client throttling. Verify old avatar objects before changing buckets. |
| P0 · Application owner | High impact on ported or custom functionality | Deploy the API before the web client. Confirm cookie clients no longer read token fields. In staging rehearse transfer, lock, removal, stale tabs, same-name local roles, refused reads and writes, and recovery with a second verified operator. Verify that every custom route declares its scope and denies missing authority. |
| P0 · Privacy and service owners | High impact whenever email, telemetry or external models handle private content | Inspect a synthetic message and trace in each intended sink. Check retention, redaction and who can read queued mail and reset links. Keep external AI off until recipients, billing, key rotation, permitted content and deletion terms are approved. Run the model and key tests before enabling it. |
| P1 · Release owner | Every change to images, dependencies, plugins, trusted actions or runner permissions | Repeat dependency and image scans against the shipped artifacts. Review lockfile and action-pin changes, restrict workflow writes and untrusted code, verify provenance and review runtime tool downloads. |
| P1 · Operations | Continuous | Monitor rejected startup, unusual login failures, stale jobs, retention runs and missed backups. Exercise key loss, rollback, restore and delayed deletion. Verify the history job is enabled, scheduled and unpaused. Record a successful run and compare synthetic row counts. Schedule [invitation cleanup](expired-invitation-cleanup.md) separately, verify its count and exit status, and repeat after restore. |
| Before scale-out · Platform team | Multiple API replicas, shared proxy clients or replica lag | Enforce shared limits, synchronize or disable process-local caches, keep authorization on the primary and repeat revocation and configuration changes across instances. Test actual routing, load, retries and failure handling. |

See [Before you ship](before-you-ship.md) for individual settings and the [workspace cutover](workspace-cutover.md) for existing v2.6.3 projects. An upgrade from v3.0.0 and an upgrade from v2.6.3 have different starting schemas. Do not repeat initial preparation against an already populated project as a substitute for its upgrade procedure.

### What the trust model assumes

The application can read secrets needed for sign-in, provider calls and chat decryption. Protect the running process as well as storage. Row security constrains scoped operations, but the application sets the session context. Database administrators, migration owners, a compromised runtime process or arbitrary SQL under its credentials are outside the isolation guarantee. Never issue runtime credentials to tenants. Treat application-level filters, transaction-local context, composite keys and row policies as complementary controls.

Before using sensitive customer data, commission an independent assessment of the deployed application and its extensions. Include operator recovery, authorization following membership changes, browser and proxy boundaries, files and exports, custom jobs, third-party data flows and backup restore. Repeat after material changes. Record the scope and remediation retest. This review cannot predict the assurance of future generated applications.

## Trust boundaries

```mermaid
flowchart TB
    browser["Browser tabs"] -->|HttpOnly cookies| web["SSR and API proxy"]
    web --> api["HTTP API"]
    native["Direct client"] -->|Bearer token| api
    api --> checks["Current session and account"]
    checks --> platform["Platform role"]
    checks --> member["Workspace membership"]
    checks --> self["Own account"]
    platform --> ops["Accounts and roles, providers,<br/>jobs, audit and assistant settings,<br/>provisioning and limited diagnostics"]
    member --> local["Local permissions<br/>and ownership"]
    self --> account["Profile and credentials"]
    ops --> db[("PostgreSQL")]
    local --> db
    account --> db
    offline["Offline preparation"] -->|Owner login| db
    db --> worker["Background worker"]
    worker --> mail["Mail service"]
    local --> ai["Assistant policy<br/>and budget"]
    ai -->|Selected content| provider["AI provider"]
    account --> files["Private objects"]
    api --> identity["Identity provider"]
    api --> telemetry["Logs, metrics and traces"]
```

The API and worker use restricted database credentials. Only the separate preparation process uses the database owner login. The worker reads queued payloads from Hangfire storage. Telemetry and external providers have their own access and retention rules.

A browser route selects the requested workspace. Authentication establishes an account. Each service must still authorize that account for the operation and workspace. A membership identifier changes on rejoin. A role label, an open tab, a platform grant and a diagnostics session each fail to establish workspace authority by themselves.

## Verification matrix

References use [OWASP ASVS 5.0.0](https://asvs.owasp.org/). They identify related requirements, without claiming conformance. Names in the last column identify test classes under [backend tests](../src/backend/tests), frontend specs or rehearsals. [Tenant isolation verification](tenant-isolation-tests.md) gives the fixture details and [security](security.md) describes the contracts.

| Control and ASVS reference | Permitted operation | Denial, race or failure to check | Evidence and limits |
| --- | --- | --- | --- |
| Browser session · V3.3.1, V3.3.4, V7.4.1 | Cookie login and rotation deliver Secure HttpOnly credentials. Native clients can explicitly supply refresh tokens. | Cookie renewal must never copy credentials to JSON. Reject a revoked session. | `login.spec.ts`, `BearerSessionTests`, `SessionRevocationPostgresTests`. Page scripts can still issue authorized requests. |
| Identity · V6.4, V6.5, V9.1, V10.2 | Password, second factor and linked provider sign-in | Account locked or promoted during callback, concurrent 2FA enrollment, state reused concurrently, expired challenge, competing sign-ins | `ExternalAuthServiceTests`, `ExternalAuthServiceCreateUserPostgresTests`, `TwoFactorServiceTests`, `AuthenticationServiceConcurrencyPostgresTests`. External identity providers were simulated. See the separate trust decision below. |
| Browser origin · V3.4, V3.5, V4.1 | Same-origin request and intentional JSON allow-list | Wrong origin, stale cookies, backend unavailable, invalid configuration | `proxy.test.ts`, `hooks.server.test.ts`, `CorsOptionsValidationTests`. The real edge and its forwarded headers need deployment testing. |
| Workspace · V8.3.1–3, V8.4.1 | Two tabs, two workspaces and same-name roles retain distinct permissions | Old token after removal, concurrent edit after suspension, operator without membership | `WorkspaceAdmissionTests`, `WorkspaceAuthorityPostgresTests`, `workspace.spec.ts`. Two independent pools check committed changes on the next request. |
| Invitations · V8.3, V15.4.2 | Verified recipient accepts the specific workspace and reviewed role once | Unknown or unverified account, expiry, revoked inviter, changed grant, competing accepts | `WorkspaceInvitationsPostgresTests`, `WorkspaceInvitationApiTests`. A workspace invitation sends no mail. |
| Administration · V8.3.2, V15.4.2 | Local owner assigns grants and transfers ownership | Foreign role, stale membership, account changed during save, competing acceptance | `WorkspaceMembersPostgresTests`, `WorkspaceOwnerTransferPostgresTests`, `WorkspaceOwnerAcceptancePostgresTests`. Recheck after lock waits. |
| Containment · V7.4.2, V8.4.2, V16.3 | Eligible peer releases the identified administrative lock | Self-recovery, stale incident, only recoverable owner locked, invalid operator session | `AdminLockPostgresTests`, `PlatformOperatorRecoveryPostgresTests`. Unlocking an account does not reinstate suspended ownership. |
| Support · V8.3.3, V16.3 | Original operator session reads aggregate counts for up to 15 minutes | Wrong session, expiry, revocation and failed audit write | `WorkspaceSupportGrantPostgresTests`. Audit failure rolls back the grant. An already authorized read can finish after revocation. |
| Persistence · V8.4.1, V15.4 | Scoped row reads and writes, separate database operator | Missing context, foreign references, rollback, policy drift, retry | `WorkspaceDirectoryRowSecurityPostgresTests`, `WorkspaceDirectoryVerificationPostgresTests`, `WorkspaceRenamePostgresTests`. External poolers were not evaluated. |
| Files · V5.2, V5.3.2, V14.3.2 | Owner uploads a synthetic image and retrieves WebP with no-store | Operator sees the same 404 as a missing avatar. Owner loses access after deletion. | [Avatar workflow](../src/frontend/e2e/avatar.spec.ts). A private local object store does not establish production bucket policy. |
| Jobs and audit · V8.3, V16.2.5 | Restricted worker and separate workspace activity feed | Role or policy drift, cross-workspace receipts and retries | `HangfireRestrictedRolePostgresTests`, `WorkspaceAuditPostgresTests`, `AuditAuthorityScopesTests`. There is no general tenant file service or bulk export in this release. |
| Assistant privacy · V8.4.1, V13.3.2, V14.2 | Owner of a conversation reads and appends to it with a permitted provider | Same account in another workspace, another membership, changed destination, rotation and interrupted delivery | `WorkspaceAssistantConnectionPostgresTests`, `WorkspaceAssistantHistoryServicePostgresTests`. Real provider adapters use synthetic HTTP responses. |
| Usage · V2.3, V15.4.2 | Four counters advance together | Concurrent reservations at the limit, held locks, failed increments, rejoin | `AssistantReservationPostgresTests`. Independent vendor billing and actual prices were outside scope. |
| Operations · V12.3, V13.3, V15.2 | Explicit inputs, fresh install and initialized migrations | Missing configuration, empty test discovery, skipped PostgreSQL and missing migrations | [CI](../.github/workflows/ci.yml), [initializer checks](https://github.com/fpindej/netrock/blob/master/.github/workflows/init-scripts.yml) and the evidence below. No production service was contacted. |

### How to interpret access changes

- **One identity, two workspaces.** A person can own A and have a basic role in B. Removing their A membership after a transfer invalidates access to A, including its conversations. The account and B membership survive. A later invitation creates a different membership. A stale browser must refresh, and must never retry the A operation against B.
- **New user.** Wait for the person to verify their registration or complete the platform account invitation. An invited account can already be marked email-confirmed while setup is pending. Invited platform role holders must use the set-password link first. In multiple-workspace mode the owner then invites the person from Members. An earlier unbound invitation cannot be redeemed. Revoke and reissue it. A single-workspace installation can already give the new account its initial membership. Check the roster before inviting. Keeping account creation separate prevents a workspace owner from administering another person's credentials.
- **Incident.** Locking the last recoverable owner freezes ordinary workspace admission. Another eligible operator can recover the account, but ownership needs a separate resolution. The operator is a trusted recovery authority. A support grant supplies counts only and never grants membership or access to conversation text.
- **External identity.** An existing link can sign the person in. Automatic linking requires a verified address on both sides. Local 2FA and platform roles each require linking while signed in. Workspace authority alone does not. A link created before promotion remains trusted. Only the account holder can review or remove it in Settings. External sign-in does not prompt for the local second factor or qualify as a recent interactive local sign-in. Review previously linked providers as part of each privilege change.
- **Recent local sign-in.** A password alone qualifies when local two-factor authentication is off. When enabled, complete the second step with an authenticator or recovery code. A proof less than 15 minutes old is required for peer operator recovery, opening or revoking diagnostics, workspace provisioning, issuing or withdrawing a first-owner offer, suspension, resumption and offering an ownership transfer. The holder can end their own diagnostic access with a current session. A refresh never renews the proof. An external-only owner must set a local password and sign in with it before offering a transfer. Setting the password alone does not establish a recent local sign-in.

### Browser, storage and logs

The production web client checks form origins. Authentication cookies use `SameSite=None`, so do not rely on the browser withholding them on cross-site requests. The JSON proxy and direct API middleware check a supplied origin and allow a missing origin. An origin check cannot establish identity for a non-browser client. Limit allowed origins and restrict direct API ingress. Test registration, sign-in, callback and refresh through the actual proxy. Inspect [the transport rules](security.md#transport-cors-and-csrf) before changing cookie attributes.

Form recovery can keep names and role descriptions in session storage. The recovery window is 30 minutes from the last change, scoped by account and resource. It is not a guaranteed physical deletion time. Phone, bio and invitation email stay in memory. Treat profile data and browser drafts as private. Cached profile fields cannot authorize access. Keep personalized responses out of shared caches.

The global audit log is intentionally available across accounts to a platform auditor. It is distinct from a workspace receipt. IDs, timestamps, admin-entered reasons and job payloads can be personal data. Request completion logs omit query strings. The export path can include scopes, formatted messages and dependency traces. Inspect each sink separately against the [OWASP logging guidance](https://cheatsheetseries.owasp.org/cheatsheets/Logging_Cheat_Sheet.html). Never copy raw request or response content into an issue.

## Assistant delivery and who pays

```mermaid
sequenceDiagram
    participant App as Browser
    participant API as NETrock
    participant DB as PostgreSQL
    participant AI as Provider
    alt Local navigation
        App->>App: Check destination and navigate
    else Question
        App->>API: Session, workspace, membership,<br/>model, payer and question
        API->>DB: Check access and key revision<br/>Reserve usage
        alt Denied or over limit
            API-->>App: Refuse before dispatch
        else Reservation committed
            API->>AI: Limited context and selected key
            loop During streaming
                API->>DB: Check every 2 seconds and before<br/>delivery if the last check is stale
                alt Access still valid
                    AI-->>API: Answer fragments
                    API-->>App: Text
                else Revocation or failed check
                    API->>AI: Request cancellation
                    API-->>App: Stop delivery
                end
            end
            opt Completed with history allowed
                API->>DB: Recheck access and<br/>save encrypted turn
            end
        end
    end
```

Workspace policy can only narrow platform policy. Ownership alone grants no chat access. A personal key belongs to the account, so rotating it affects all workspaces using that revision. Removing it remains available after losing access. A deployment key is used only when selected and permitted. Single-workspace mode permits shared payment for tiered models when the account otherwise qualifies. In multiple-workspace mode, tiered models need personal keys unless the operator explicitly allows sharing. The configured model lists determine which grants are required. Verify the lists against the models you offer.

A workspace request consumes four daily counts together, for the deployment, account, workspace and account within the workspace. These limits still apply with a personal key. By default a workspace gets the full deployment limit in single mode and half, rounded up, in multiple mode. The deployment limit caps an override. A platform connection check sends a fixed question and uses only deployment and account counts. Counts measure requests. They cannot establish actual vendor spend.

Treat prompts and replies as untrusted text. Local navigation checks known destinations. Model output has no authority to open arbitrary routes, run jobs or change roles. The direct provider request includes product instructions, question, language and optional page label. With saved context it can include up to six earlier exchanges within 12,000 characters. Users can paste secrets despite these limits. Review [the deployment guide](assistant.md) and [OWASP prompt injection guidance](https://cheatsheetseries.owasp.org/cheatsheets/LLM_Prompt_Injection_Prevention_Cheat_Sheet.html) before adding tools or retrieval.

Separate encryption purposes protect saved text and credentials. Scope, timestamps, revisions and counts remain available in storage. Plan a migration or deliberate deletion before replacing the assistant encryption secret. Keep rollback keys protected for retained backups. Local deletion cannot revoke credentials or erase content already sent to a provider.

The API checks authority during delivery at two-second intervals and before completion. It checks again before writing history. A provider can receive the prompt before a revocation. A client can receive already authorized text fragments before the next check. Cancellation cannot recall either. A reserved request still counts against daily limits. Operators must separately assess provider retention, billing and credential revocation.

## Deletion and privacy

| Change | Removed or refused | What remains, and who owns follow-up |
| --- | --- | --- |
| Suspend a workspace member | Live access is denied. Suspension alone does not erase their chats. | History remains subject to retention. The owner decides whether to remove membership. |
| Remove a workspace membership | Its local assignments, saved conversations and exchanges cascade. A new membership starts with empty history and no recovered grants. Earlier invitations bound to this account in this workspace cannot restore access. | Membership removal does not delete the account, personal credentials, unrelated workspaces or daily account usage. The budget survives leaving and rejoining. |
| Delete an account | Owners have to transfer first. The last platform operator is protected. A permitted deletion removes memberships and their history, personal keys, legacy history, legacy assistant action approvals and account-specific counters. | A new account starts with new counters. Shared workspace and deployment totals remain. Invitations addressed to the deleted account become unbound. Receipts, audit records, queued mail, provider records and backups have separate lifetimes. Operators must check avatar deletion failures and reapply erasures after restores. |
| Let a workspace invitation expire | The offer is hidden and cannot be accepted after 72 hours. Only a verified account bound at issuance can redeem an active offer. | The address can remain indefinitely without [owner maintenance](expired-invitation-cleanup.md). A successful purge removes invitations expired for more than 24 hours. Reissue replaces the row. Removing the issuer membership or the referenced role can also remove the invitation. |
| Disable saved history | Stops saving, without deleting prior chats. | The hourly cleanup job removes dormant history after the retention period (30 days by default). It depends on enabled scheduling, an unpaused job and a successful worker run. A refused workspace purge does not roll back earlier legacy cleanup. |

Tests include `WorkspaceAssistantHistoryPostgresTests`, `WorkspaceInvitationsPostgresTests`, `ExpiredInvitationCleanupPostgresTests`, `AssistantReservationPostgresTests`, `AssistantPersonalKeyServiceTests` and `WorkspaceAuthorityPostgresTests`. For the deletion rules, see `AccountDeletion`, `AssistantActionApprovalConfiguration`, `AssistantWorkspaceUsageConfiguration` and `WorkspaceInvitationConfiguration`.

Local data deletion cannot retract a previous disclosure to a configured external service. Verify the provider's retention and deletion process before enabling use with customer data.

## Review outcomes and limitations

| Decision | Risk and exposure | Evidence and remaining responsibility |
| --- | --- | --- |
| [#874](https://github.com/fpindej/netrock/pull/874) · Separate development secrets | High impact when an initialized project's configuration leaves the developer machine or is reused elsewhere | Fresh development keys go to User Secrets. Base API settings are blank. Missing signing or OAuth encryption material fails validation before database setup. Existing applications and Git history require operator action. User Secrets is for development only. |
| [#876](https://github.com/fpindej/netrock/pull/876) · Separate cookie and token delivery | High impact if a script running on the application origin can read reusable session credentials | Cookie-based renewal with the flag omitted or explicitly false returned empty token fields and fresh Secure HttpOnly cookies. Direct native login and explicit body refresh returned tokens without cookies. This change limits credential exposure. It cannot stop code already running on the origin from issuing requests. |
| [#887](https://github.com/fpindej/netrock/pull/887) · Require explicit linking on protected accounts | High impact when an external identity tries to link by email to an account with local 2FA or any platform role | In separate PostgreSQL tests, another transaction enabled 2FA or assigned a platform role during the callback. Both the stale save and a new callback failed. The invitation survived without a new login link or session. Existing links remain valid after promotion. Review them before granting access. |
| [#877](https://github.com/fpindej/netrock/pull/877) · Separate local infrastructure from published inputs | High impact when deploying generated manifests without checking network and storage assumptions | Exported manifests checked for secret references, distinct database identities, explicit API routing and storage inputs. No cloud deployment, production bucket or external proxy was tested. |
| [#873](https://github.com/fpindej/netrock/pull/873) · Preserve authority while streaming | High availability and billing impact when sending billable requests through real provider adapters | Disposable PostgreSQL and synthetic HTTP exercised the provider adapters, successful answers, personal key changes and changes to history access. Rechecks use authorization details independently of the consumed provider credential. A failed recheck stops delivery. |
| [#879](https://github.com/fpindej/netrock/pull/879) · Check the retention policy inside the purge transaction | High data-loss impact if the deployed policy changes between startup and cleanup. Requires privileged drift. | The job checks the exact policy under lock. A refused workspace purge leaves workspace history untouched. The legacy purge commits separately. This check is specific to the job. Restrict DDL and alert on grant and policy changes elsewhere. |
| [#871](https://github.com/fpindej/netrock/pull/871) and [#880](https://github.com/fpindej/netrock/pull/880) · Make roles and references explicit | Elevated risk when an operator acts on similar labels or an account is still being verified | The server checks eligibility when adding grants. UI tests cover revoked lookup access, name collisions, masked addresses and ID disclosure. The account finder requires list and PII access. Someone who already knows the account ID can nominate with workspace management authority. The nominee must accept. |
| [#878](https://github.com/fpindej/netrock/pull/878) · Pin workflow actions and require real database tests | Release risk when a dependency changes or a required suite silently disappears | At review time 58 uses resolved to verified upstream action commits. Three push-only change detection paths retain read-only checkout credentials to fetch prior history. Empty test discovery, missing required migrations, a missing export path and a skipped database test each failed their negative control. |
| [#881](https://github.com/fpindej/netrock/pull/881) · Clear expired invitation addresses | Privacy exposure increases with time and volume | The offline owner can purge eligible rows under forced policies. Reruns, lock contention, refusal on drift and rollback were tested. Nothing schedules this automatically. The deployment owner sets the interval and checks the outcome. |
| [#882](https://github.com/fpindej/netrock/pull/882) and [#883](https://github.com/fpindej/netrock/pull/883) · Bound proxy destinations | High impact if an upstream redirect or a misconfigured base changes where credentials go | Built web client and synthetic loopback services verified a path prefix, rejection of an invalid base and refusal of redirects. Use the final API URL directly. Restrict network egress and protect DNS and configuration access. |

### What the checks cannot establish

- The API can set transaction-local database scope. The workspace table inventory catches unclassified tables and missing forced policies. Each existing policy family has a separate verifier. Adding a new table still requires writing and registering its exact verifier. A generic check for any policy would be insufficient. Scope callers and operator scripts need code review on every extension. See [OWASP multitenant guidance](https://cheatsheetseries.owasp.org/cheatsheets/Multi_Tenant_Application_Security_Cheat_Sheet.html).
- Authentication rechecks current sessions on the primary. A cached profile can still be stale for a minute and another instance can keep old provider settings for five minutes. Per-process rate limits multiply with instances. The two-host revocation test does not cover distributed throttling, external poolers or replica lag.
- The backend and frontend images use unprivileged final users. An isolated build-context check excluded synthetic environment files. Action pins leave container tags, transitive downloads and runner controls outside the guarantee. NuGet including transitive packages and pnpm reported no known advisories in the scanned release candidate graphs. Repeat scans at release and deployment. See [GitHub Actions secure use](https://docs.github.com/en/actions/reference/security/secure-use).
- The local object store, mail sink, provider doubles and captured application output do not establish the access policy on production files, notification services, telemetry, retention or backups. The deployment owner must verify these independently.

## Release evidence

The combined candidate for [#884](https://github.com/fpindej/netrock/pull/884), [#885](https://github.com/fpindej/netrock/pull/885) and [#887](https://github.com/fpindej/netrock/pull/887) ran locally in isolated environments. These counts describe the supplied fixtures, not distinct security guarantees.

| Run | Result |
| --- | --- |
| Template and fresh Bash initialization with a generated migration | Each passed 4,706 tests with zero skips using the strict PostgreSQL runner. Each run included 171 unit, 3,607 component, 35 architecture and 893 API tests. |
| Web client | 1,924 tests passed. Type checking, lint, formatting, production build and regeneration of the committed client types passed. |
| Fresh multiple-workspace app | All ten Chromium tests passed. A second process recovered the original workspace and selected mode. Direct API checks covered both cookie and token sign-in and renewal. |
| Publish and dependencies | The initialized Aspire manifest separated owner and runtime connections and marked both, storage credentials and both authentication keys as secrets. The scans covered 12 NuGet projects and the frontend dependency graph. |

- **First run and restart ([#884](https://github.com/fpindej/netrock/pull/884)).** On macOS, Bash and PowerShell each prepared fresh single and multiple installations. Each of the four disposable stacks retained the selected mode and workspace ID on a second launch without an environment override. Each started with one pending workspace and no memberships. All ten Chromium tests passed once per combination. The single-mode test checks that creation is unavailable after onboarding. Multiple mode also exercises a second workspace and revocation. These runs cover behavior, not flakiness or performance.
- **Connection reuse ([#885](https://github.com/fpindej/netrock/pull/885)).** `WorkspaceScopeReusePostgresTests` uses production row policies with matching identifiers in two workspaces. Two prepared queries on one PostgreSQL 18 connection each returned the selected workspace, then no rows without a binding after cancellation. A write to the other workspace failed. A retry in its own scope succeeded with the same restricted role. Both reset settings passed. Forced generic planning is a test condition. The cancellation applies to a blocked statement in the transaction, not to the queries themselves.

## Reproducing the evidence

Start from an exported revision in a new directory with isolated home, secrets and environment. Use synthetic identities, disposable storage and a local provider double. Run [strict PostgreSQL verification](development.md#real-postgresql-tests) on the template, then again after initialization with a generated migration. Run the frontend test, lint, type and build commands from [the developer guide](development.md#verify-before-a-pr). Use [the disposable Chromium procedure](tenant-isolation-tests.md#browser-verification) with a new stack for each mode.

The populated v2.6.3 rehearsal checks the generated migration, synthetic data and permission catalog on a restored synthetic v2.6.3 database. Offline tests cover legacy lock reconciliation, peer-unavailable operator recovery, workspace cutover and the separate multiple-workspace transition. This proves behavior on the supplied fixtures only. Repeat against every adopter's custom schema before rollout.
