# SvelteKit 3 Migration

**Date**: 2026-12-15
**Scope**: Move the reference client (`src/frontend`) to `@sveltejs/kit` 3 and `@sveltejs/adapter-node` 6 (#636), starting from `npx sv migrate sveltekit-3`, then work through every manual task and update the docs and skills that describe the frontend.

## Summary

The frontend runs on SvelteKit 3.5 and adapter-node 6.0.7. The Kit config and CSP now live in `vite.config.ts`, `$lib` became the `#lib/*` subpath import with file extensions, environment variables are declared in `src/env.ts`, and route constants are Kit `Path` values. The public origin stays runtime-configurable through `ORIGIN`, and `pnpm audit` drops from 6 advisories (four in Kit, one in `cookie` <0.7) to one low esbuild advisory.

## Changes Made

| File | Change | Reason |
|------|--------|--------|
| `src/frontend/package.json`, `pnpm-lock.yaml` | Kit `^3.5.3`, adapter-node `^6.0.7`, `@sveltejs/load-config` (ESLint reads the Kit config through it), `imports` `#lib/*`, two `pnpm.peerDependencyRules.allowedVersions` entries | Kit 2 had no fix for the remaining advisories; strict peers stay on |
| `src/frontend/vite.config.ts` (`svelte.config.js` deleted) | `sveltekit({ preprocess, adapter, csp })`; `paths.origin` deliberately unset | Kit 3 no longer reads `svelte.config.js`; `paths.origin` would bake the origin into the image |
| `src/frontend/tsconfig.json` | Extends `$app/tsconfig` with explicit `include`; `rewriteRelativeImportExtensions` removed | `$app/tsconfig` replaces the generated config; the flag raises TS2877 on `#lib/*.ts` imports |
| `src/frontend/src/env.ts` (new), `#lib/config/server.ts` | `defineEnvVars` declares `API_URL`, `TURNSTILE_SITE_KEY`, `PUBLIC_TURNSTILE_SITE_KEY`, `ALLOWED_ORIGINS` as dynamic, private and optional; `server.ts` imports them from `$app/env/private` | `$env/*` is deprecated; dynamic vars are still read when the server starts |
| About 320 files under `src/frontend/src` | `$lib/x` -> `#lib/x/index.ts` / `.svelte` / `.ts`, Paraglide and `v1.d.ts` as `.js`; `$app/environment` -> `$app/env` | Kit 3 drops the `$lib` alias and renames the module |
| `#lib/config/routes.ts` and its consumers | `routes` and `adminRoutes[*].path` are `Path` values without a leading slash (`satisfies Record<string, Path>`); server `redirect()` uses `` `/${routes.x}` `` | `resolve()` treats a leading `/` as a route ID; the constants are now checked against the real routes |
| Every `invalidateAll` site, `test-setup.ts` | `refreshAll` | `invalidateAll` is deprecated; nothing uses `page.state`, so keeping it changes nothing (logout included) |
| `routes/(app)/admin/users/+page.svelte` | `replaceState` -> `replace`, `keepFocus` -> `reset: false`, `page.url.searchParams` copied through `page.url.search` | Renamed `goto` options; `page.url` is read-only |
| `routes/(public)/login/+page.svelte` | `replaceState(...)` -> `goto(..., { shallow: true, replace: true })` | `replaceState` is deprecated; no navigation hooks are registered, so the new hook firing is harmless |
| `src/test-setup.ts`, `test-utils.ts`, `hooks.server.test.ts`, `layout.server.test.ts`, `admin/layout.server.test.ts` | Mocks `$app/env` (not `$app/environment`), `refreshAll`, a `resolve` that mirrors Kit 3, `cookies.parse`; drops `base`, `assets`, `pushState`, `replaceState` | The old `$app/environment` mocks no longer intercepted anything |
| `routes/api/proxy.test.ts` | New test: a bodiless 204 passes through with a null body, no invented content type and its `Set-Cookie` | Kit 3 strips 2xx-empty bodies; the backend returns 204 for forgot, reset, verify and resend |
| `.github/workflows/ci.yml`, `.github/dependabot.yml` | `frontend-checks` runs `pnpm run build`; npm majors of `@types/node` and `typescript` ignored | The adapter, CSP and `src/env.ts` only run in a production build; the holds are enforced, not just documented |
| `docs/before-you-ship.md`, `docs/troubleshooting.md` | `ORIGIN` at runtime, one hostname per deployment, `ALLOWED_ORIGINS` covers only JSON requests, `ADDRESS_HEADER` with `XFF_DEPTH` | Kit 3 CSRF also checks bodiless requests; adapter-node ignores `XFF_DEPTH` without `ADDRESS_HEADER` (pre-existing) |
| `docs/security.md`, `security-conventions` skill, `.env.example`, `src/env.ts`, `config/server.ts` | List SvelteKit's `csrf.checkOrigin` as the first CSRF layer; describe `ALLOWED_ORIGINS` as JSON-only for the `/api` proxy | The old wording suggested `ALLOWED_ORIGINS` for reverse proxy domains, which Kit 3 rejects for form, multipart and bodiless requests |
| `components.json` | shadcn aliases `#lib/...` | shadcn-svelte 1.6+ detects `#lib` subpath imports |
| `CLAUDE.md`, `FILEMAP.md`, `.claude/rules/frontend.md`, `.claude/skills/*`, `docs/*.md`, `src/frontend/README.md` | `#lib` paths with extensions, `vite.config.ts` and `src/env.ts` rows, `refreshAll`, ORIGIN at runtime, Path-based routes, Dependabot policy for TypeScript 7 and `@types/node` | Keep the conventions true to the code |

## Decisions & Reasoning

### ORIGIN stays a runtime env var

- **Choice**: Leave `paths.origin` unset. adapter-node reads `ORIGIN` at runtime, or derives the origin from `PROTOCOL_HEADER`/`HOST_HEADER`. Floor the adapter at `^6.0.7`.
- **Alternatives considered**: Set `paths.origin` from an env var at build time, as the migration guide suggests.
- **Reasoning**: adapter-node 6.0.0 removed `ORIGIN`, and 6.0.2 restored it for the case where `paths.origin` is unset (`handler.js`: `origin || parse_origin(env('ORIGIN'))`). `paths.origin` is serialized into the build, so one image could not serve several deployments. Against `node build`, a multipart POST with `ORIGIN=https://app.example.test` returned 200 for a matching `Origin` and 403 for any other; header mode behaved the same behind a simulated TLS proxy. Kit 3 also rejects bodiless unsafe requests (no `Content-Type`) without a matching `Origin`: browsers always send one, so logout still works, and the SSR refresh POST passes because Kit's server `fetch` sets `Origin` to the request origin. A non-browser client posting a bodiless request to the `/api` proxy without `Origin` now gets 403. The same check rejects bodiless requests from a second hostname (`www` next to an apex `ORIGIN`) before the proxy's `ALLOWED_ORIGINS` runs, so `ALLOWED_ORIGINS` now relaxes only JSON requests: such deployments redirect to one host or use `PROTOCOL_HEADER`/`HOST_HEADER` (documented in Troubleshooting).

### Route constants are `Path` values

- **Choice**: `routes.dashboard = 'dashboard'`; components call `resolve(routes.dashboard)`, server redirects use `` `/${routes.dashboard}` ``.
- **Alternatives considered**: Route IDs (`'/(app)/dashboard'`); keeping slashed pathnames and casting at each `resolve()`.
- **Reasoning**: Route IDs cannot be redirect locations. Casting gives up the new type check. Server code avoids `resolve()` because `paths.relative` defaults to true, so it returns `../dashboard`-style paths during a request.

### CSP drops the bare `nonce` token

- **Choice**: `script-src: ['self', 'https://challenges.cloudflare.com']` with `mode: 'nonce'`.
- **Alternatives considered**: Keep `'nonce'` and cast it past the new type.
- **Reasoning**: Kit never treated it as a keyword. The built master header was `script-src 'self' nonce https://challenges.cloudflare.com 'nonce-...'`, which allows a host literally named `nonce`. The new header is identical apart from that token. Kit still appends the per-request `'nonce-...'`.

### No `handleError` hook and no external redirects

- **Choice**: Keep Kit's default `handleError`, and add no `external` option to any `redirect()`.
- **Alternatives considered**: A custom `handleError`; `{ external: [...] }` on the OAuth routes.
- **Reasoning**: The default handler returns `{ status: 500, message: 'Internal Error' }` for unknown errors. It logs only those, so expected `error(...)` 4xx are not logged as crashes. Every `error()` call already passes a string message. All 15 `redirect()` calls are internal. The OAuth start uses `window.location.href` in the browser, and the callback redirects to `/settings` or `/dashboard`. Kit 3 now refuses external redirects by default, which closes an open-redirect class.

### Cookies unchanged

- **Choice**: No code change.
- **Reasoning**: The app never calls `cookies.set`/`delete`. Backend cookies reach the browser as raw `Set-Cookie` through the proxy. For SSR fetches, Kit re-serializes them with `cookie` v2: a `__Secure-` refresh cookie kept `Path`, `HttpOnly`, `Secure`, `SameSite=None`, `Max-Age` and `Expires` in a round-trip check.

### Peer exceptions instead of relaxed strict peers

- **Choice**: `runed>@sveltejs/kit: 3` and `openapi-typescript>typescript: 6`.
- **Reasoning**: `bits-ui` 2.24.1 pins `runed` 0.35, whose peer is Kit 2, but it only imports `$app/environment` (a Kit 3 shim), `$app/navigation` and `$app/state`. `openapi-typescript` 7.13 peers TypeScript 5 while the repo is on 6. TypeScript 7 stays out (typescript-eslint peers `<6.1.0`). `@types/node` stays on 24, the `node:24` runtime in the Dockerfile and CI.

## Diagrams

```mermaid
flowchart TD
    R[Request to node build] --> P{paths.origin set at build?}
    P -- yes --> O1[Use baked origin, ignore ORIGIN]
    P -- no, this template --> E{ORIGIN env set?}
    E -- yes --> O2[request.url uses ORIGIN]
    E -- no --> H[Origin from HOST_HEADER or Host, PROTOCOL_HEADER or https]
    O2 --> C{Form, multipart, text/plain or bodiless POST/PUT/PATCH/DELETE?}
    H --> C
    C -- Origin matches --> OK[Handled]
    C -- Origin differs or missing --> F[403 Cross-site form submission]
```

## Follow-Up Items

- [ ] Drop the `runed>@sveltejs/kit` peer exception once `bits-ui` ships a `runed` that peers Kit 3, and `openapi-typescript>typescript` once it peers TypeScript 6.
- [ ] TypeScript 7 and `@types/node` 26 when typescript-eslint and the Node runtime allow it.
- [ ] Check the first `shadcn-svelte add` after this change: generated imports may need the `#lib` file extensions added.
- [ ] Nine `state_referenced_locally` svelte-check warnings predate this change (same count on master).
- [ ] `pnpm audit` still lists GHSA-g7r4-m6w7-qqqr (low, `vite>esbuild`, Windows dev server only).
