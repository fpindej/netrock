# Aspire 17, RustFS, and Auth Refresh Fixes

**Date**: 2026-12-11
**Scope**: A 4-PR stack. It upgrades Aspire to 17 to clear security advisories, replaces the removed MinIO image with RustFS, makes refresh token rotation atomic, and fixes frontend request replay after a token refresh.

## Summary

The build flagged critical and high CVEs in the Aspire and .NET packages. While the stack was being verified, two more problems surfaced: local orchestration hung because the `minio/minio` image no longer exists on Docker Hub, and users were logged out, or saw "User is not authenticated", after the access token expired. A backend race in refresh token rotation and two frontend replay bugs caused the logouts. Both are fixed. Already-instantiated projects need a new migration for the refresh token columns.

## Changes Made

### PR1 `chore/aspire-17-upgrade` (b195d5f, b7fdf40)

| File | Change | Reason |
|------|--------|--------|
| `src/backend/Directory.Packages.props` | Aspire to 17.0.1, .NET packages to 10.0.16; pin `Microsoft.Bcl.Cryptography` and `System.Security.Cryptography.Pkcs` transitively | Critical CVE in Aspire.Dashboard.Sdk 13.4.6 (GHSA-4g86-54fm-h9h8). High CVEs in Aspire.Hosting (GHSA-f7vh-h5g3-7jrh), Identity 10.0.11, Microsoft.Bcl.Cryptography 10.0.2 and System.Security.Cryptography.Pkcs 10.0.0 |
| `src/backend/MyProject.AppHost/MyProject.AppHost.csproj` | `Aspire.AppHost.Sdk` to `Microsoft.NET.Sdk` plus `Aspire.Hosting.AppHost`/`Aspire.Hosting.Dotnet`; `AspireCliInvocationMode=DnxPinned` | `Aspire.AppHost.Sdk` is obsolete (ASPIRE012). Pinning the CLI makes every build use the same version, 17.0.1 |
| `src/backend/MyProject.AppHost/Program.cs` | `AddProject<T>` to `AddDotnetProject(path)` | Required by the new hosting model |
| `.github/workflows/ci.yml` | Cache `~/.aspire`; explicit `dnx aspire.cli@<version> -- setup` step | Every AppHost build provisions the CLI bundle (120s cap, ASPIRE009 on failure). A separate step makes a slow download show up on its own instead of as a build error |
| `.github/dependabot.yml` | Aspire group (`Aspire.*`, `CommunityToolkit.Aspire.*`) | Aspire packages move in lockstep |
| `.config/dotnet-tools.json` | `dotnet-ef` to 10.0.16 | Match the runtime packages |
| `init.sh`, `init.ps1` | Message that the first build provisions the CLI bundle | The first build can take a minute |
| `docs/development.md`, `docs/troubleshooting.md` | Document the `aspire run` hand-off and `ASPIRE_SUPPRESS_CLI_RUN_HOOK=1` | In Aspire 17, `dotnet run` hands off to `aspire run`. The variable turns that off |

### PR2 `fix/storage-rustfs` (b0ed460)

| File | Change | Reason |
|------|--------|--------|
| `src/backend/Directory.Packages.props` | MinIO toolkit package to `CommunityToolkit.Aspire.Hosting.RustFs` 17.0.0 | MinIO OSS is archived and its toolkit package is deprecated |
| `src/backend/MyProject.AppHost/Program.cs` | RustFS resource pinned to `rustfs/rustfs:1.0.7` (toolkit default 1.0.0), new `<slug>-rustfs-data` volume, `PrimaryEndpoint` for the endpoint | The storage container never started, so the stack hung on `WaitFor`. A new volume name means an old MinIO volume is never mounted |
| `src/backend/MyProject.Infrastructure/Features/FileStorage/Extensions/ServiceCollectionExtensions.cs` | S3 client checksum set to `WHEN_REQUIRED` | Compute and validate checksums only when the operation requires them |
| Docs, skills, `FILEMAP.md` | MinIO references updated to RustFS | Keep docs accurate |

### PR3 `fix/auth-refresh-race` (4cb7ecb)

| File | Change | Reason |
|------|--------|--------|
| `.../Authentication/Models/RefreshToken.cs`, `.../Configurations/RefreshTokenConfiguration.cs` | `UsedAt` column; concurrency tokens on `Used`, `Invalidated`, `ReissueCount` | Two concurrent refreshes of the same token must not both succeed. Instantiated projects need a migration |
| `.../Authentication/Services/TokenSessionService.cs` | Claim and successor insert in one `SaveChanges`. Within the grace window, a losing request gets a sibling token with the same absolute expiry, at most 5 per token. Outside the window, all sessions are revoked as before | Concurrent refreshes previously either both rotated or tripped reuse detection |
| `.../Authentication/Options/AuthenticationOptions.cs`, `src/backend/MyProject.WebApi/appsettings.json` | `ReuseGracePeriod` option (default 30s, range 0-2min) | Lets each deployment tune the reuse window |
| `.../Authentication/Extensions/RefreshTokenRevocationExtensions.cs` | Shared `RevokeUserSessionsAsync`: non-cancellable, retries on conflicts, repeats a bulk fallback until no rows change, detaches pending token edits and verifies the security stamp rotation (retry, then log and throw) | Revocation must never fail open, even on conflicts or client disconnects |
| `.../Jobs/RecurringJobs/ExpiredRefreshTokenCleanupJob.cs` | Keep used tokens until the grace window has passed | Cleanup must not delete tokens the grace path still reads |
| Backend tests | `TokenSessionServiceTests`, `ExpiredRefreshTokenCleanupJobTests`, `AuthenticationOptionsValidationTests`, plus a contract test that pins the `auth_not_authenticated` wire code | The frontend now depends on that code (PR4) |
| `docs/security.md` | Document the grace window | Explain the reuse-detection tradeoff |

### PR4 `fix/auth-ssr-refresh-retry` (4d22f3a)

| File | Change | Reason |
|------|--------|--------|
| `src/frontend/src/lib/auth/middleware.ts` | `onRequest` stores a pristine clone in a `WeakMap` keyed by openapi-fetch's per-call options. After a refresh, it replays the clone without a cookie header, for all methods including multipart. It replays only when the 401 carries `auth_not_authenticated` (or is a body-less HEAD 401). Business 401s pass through without a refresh | Fixes bugs A and B below |
| `src/frontend/src/lib/auth/middleware.test.ts`, `auth.test.ts` | Cover replay, the cookie header, method coverage and the 401 filter | Regression protection |

- **Bug A**: SvelteKit 2.70's server `fetch` mutates the Request it receives. `normalize_fetch_input` returns the same object and sets a cookie header, and an explicit header takes precedence over newly set cookies. As a result, the SSR retry after a successful refresh sent the expired access token again. With remember-me off, reloading `/profile` after expiry redirected through `/login` to `/dashboard`.
- **Bug B** (the reported "token doesn't refresh after expiry" symptom): mutations were never retried after a successful refresh. The first save after idle showed "User is not authenticated" even though the session was still valid.

## Decisions & Reasoning

### RustFS replaces MinIO

- **Choice**: `CommunityToolkit.Aspire.Hosting.RustFs` with the image pinned to 1.0.7
- **Alternatives considered**: SeaweedFS, Garage and LocalStack toolkit packages; pinning an old MinIO tag
- **Reasoning**: An old MinIO tag is impossible because the image is gone. RustFS is S3-compatible and has a maintained Aspire toolkit package, so the existing S3 client keeps working with one checksum setting changed.

### Reuse grace window instead of immediate revoke-all

- **Choice**: Within `ReuseGracePeriod`, issue a sibling token. Outside it, revoke all sessions.
- **Alternatives considered**: The previous behaviour, which revoked all sessions on any reuse
- **Reasoning**: Two tabs, or SSR plus a browser call, legitimately present the same token at the same time. Revoking all sessions logged users out everywhere and deleted the cookies the winning request had just set. A short reuse window is the standard Okta/Auth0 approach. The security review accepted it as the remaining tradeoff.

### Replay only on `auth_not_authenticated`

- **Choice**: Refresh and replay only for that wire code, which a backend contract test pins
- **Alternatives considered**: The previous behaviour, which refreshed on any 401 and never replayed mutations
- **Reasoning**: Business 401s must reach the caller unchanged and must not trigger a refresh. Limiting replay to the authentication failure code lets every method, mutations included, recover from an expired access token.

## Diagrams

```mermaid
sequenceDiagram
    participant A as Request A
    participant B as Request B
    participant API as Refresh endpoint
    participant DB as Database

    A->>API: refresh(token T)
    B->>API: refresh(token T)
    API->>DB: claim T + insert successor (single SaveChanges)
    DB-->>API: A wins
    API-->>A: new token pair
    API->>DB: claim T for B
    DB-->>API: concurrency conflict / already used
    alt within ReuseGracePeriod and ReissueCount < 5
        API->>DB: insert sibling (same absolute expiry)
        API-->>B: sibling token pair
    else outside window
        API->>DB: revoke all sessions, rotate security stamp
        API-->>B: 401
    end
```

## Verification

- Baseline on master, in an instantiated app with a 1-minute access token: a Playwright matrix covered reload, client navigation, profile reload, a mutation and two tabs, each with remember-me on and off. Mutation failed in both modes, profile reload failed with remember-me off, and two tabs failed in both modes, ending in `session_expired`.
- Pre-init: 1151 backend and 300 frontend tests pass. Format, lint and check are clean.
- `init.sh` with build and tests passes (1151 backend tests).
- `dotnet run` (handed off to `aspire run`) starts Postgres 18.6, RustFS 1.0.7, pgAdmin 9.19 and Mailpit. `/health/ready` reports PostgreSQL and S3 as Healthy.
- The full matrix passes in both modes. The backend log shows the grace path ("claimed by a concurrent request", then "issued sibling token") and no revocations.
- Avatar upload, get and delete through RustFS return 200/200/200, then 404.
- Browser avatar upload after expiry: PUT 401, then refresh 200, then PUT 200.

## Follow-Up Items

- [ ] `aspire run` writes `src/backend/<Name>.AppHost/aspire.config.json` on first run. Decide whether to commit it or gitignore it.
- [ ] Anonymous page loads still attempt a refresh that fails fast with `TokenMissing`. Skip the attempt when no refresh cookie is present.
- [ ] The concurrency paths are tested on InMemory only. Add a real-Postgres (Testcontainers) test.
- [ ] Bundle provisioning on the first build of a clean machine is verified only by CI.
- [ ] Check Rider/VS debugging of the API under `AddDotnetProject` manually.
- [ ] Per-user session epoch (refresh tokens carry the epoch, revocation increments it) to close the remaining bulk-fallback window structurally.
