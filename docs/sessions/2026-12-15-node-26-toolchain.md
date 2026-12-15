# Node 26 Toolchain

**Date**: 2026-12-15
**Scope**: Move the frontend runtime, CI and init minimum to Node 26 LTS, update the lint tooling, and replace the `runed` Kit peer exception with a scoped override. Stacked on the SvelteKit 3 migration (#683); TypeScript stays on 6 in this layer.

## Summary

The frontend image, CI and the init preflight run on Node 26, the active LTS since 2026-10-28, with `@types/node` 26 to match. Node 25+ no longer bundles corepack, so the image, the init CI jobs and the docs install it before `corepack enable`. `runed` resolves to a single 0.38.0 that peers Kit 3, so the only peer exception left is `openapi-typescript>typescript`.

## Changes Made

| File | Change | Reason |
|------|--------|--------|
| `src/frontend/Dockerfile` | `node:26-alpine` for both stages; `npm install -g corepack@0.37.0 && corepack enable` | Node 26 LTS; the `node:26` image has no corepack |
| `.github/workflows/ci.yml`, `.github/workflows/init-scripts.yml` | `node-version: 26`; the init jobs install corepack before enabling it | Same runtime as the image; init's preflight needs the pinned pnpm |
| `init.sh`, `init.ps1` | Minimum Node major 26; `init.ps1` formats the major into its error; the pnpm hint installs corepack first | Local dev matches the runtime; the hard-coded `24` in `init.ps1` could drift from `NodeMinMajor` |
| `src/frontend/package.json`, `pnpm-lock.yaml` | `engines.node` >=26 (enforced by `engine-strict` in `.npmrc`); `@types/node` ^26.6.12, `typescript-eslint` ^8.76.0, `prettier` ^3.10.3; `bits-ui>runed` and `svelte-toolbelt>runed` overrides to ^0.38.0; `runed>@sveltejs/kit` peer exception removed | `pnpm install` on an older Node stops with a clear engine error; Types follow the runtime; latest lint tooling; a real Kit 3 peer instead of an exception |
| `.github/workflows/docker.yml` | `.dockerignore` (both stacks), the frontend `.npmrc`, the backend `Directory.Build.props` and `nuget.config`, and `docker.yml` itself trigger the Docker builds | The image builds read them; a broken ignore file, npm setting, build prop or workflow edit went unnoticed until the next Dockerfile, project or lockfile change |
| `README.md`, `src/frontend/README.md`, `docs/initialization.md`, `docs/troubleshooting.md`, `.init/overlay/README.md`, `.claude/hooks/session-start.mjs`, `.github/ISSUE_TEMPLATE/bug_report.yml`, `.init/overlay/.github/ISSUE_TEMPLATE/bug_report.yml` | Node 26+, corepack installed with npm before `corepack enable` | Prerequisites match what init checks |
| `.github/dependabot.yml`, `review-dependabot` skill | `@types/node` follows Node 26; the runed overrides and when to drop them | Keep the Dependabot policy true to the code |
| `src/frontend/src/routes/api/[...path]/+server.ts` | Comment only: the undici bug was in Node 24.14 - 24.15, buffering stays | Behaviour unchanged |

## Decisions & Reasoning

### Node 26 as the minimum for init and local dev

- **Choice**: Raise `MIN_NODE_MAJOR` / `NodeMinMajor` to 26 together with the image and CI.
- **Alternatives considered**: Keep 24 as the local minimum while the image runs 26.
- **Reasoning**: Node 26 is the active LTS and 24 moves to maintenance. `@types/node` 26 describes APIs that Node 24 may lack, so a lower local minimum would let code that uses a Node 26 API type-check but fail on a developer's Node 24 while passing in the image.

### Install corepack explicitly

- **Choice**: `npm install -g corepack@0.37.0` before `corepack enable` in the Dockerfile and the init CI jobs; docs and hints say the same.
- **Alternatives considered**: `npm install -g pnpm@<version>`, or `pnpm/action-setup` everywhere.
- **Reasoning**: Node 25+ no longer bundles corepack (`node:26-alpine` has none). Corepack keeps `packageManager` in `package.json` as the single pnpm pin; installing pnpm directly would add a second one. The corepack version is pinned for reproducible images.

### Scoped runed override instead of a peer exception

- **Choice**: `"bits-ui>runed": "^0.38.0"` and `"svelte-toolbelt>runed": "^0.38.0"` in `pnpm.overrides`; delete `runed>@sveltejs/kit` from `peerDependencyRules.allowedVersions`.
- **Alternatives considered**: Keep the peer exception until bits-ui updates; a global `runed` override.
- **Reasoning**: runed 0.38.0 is the first release that peers Kit 3. bits-ui 2.24.1 (latest) and its `svelte-toolbelt` 0.10.7 both depend on `runed ^0.35.1`, so both edges need the override or a 0.35 copy with a Kit 2 peer remains. bits-ui imports only `Context`, `ElementSize`, `IsMounted`, `Previous`, `useDebounce` and `watch`, and svelte-toolbelt only `watch`; 0.36 - 0.38 changed `PersistedState`, `IsIdle`, `IsInViewport`, `resource` and `runed/kit`, none of which they use. The new zod `^4.1.0` peer is met by zod 4.6.7. Strict peers stay on, and `pnpm ls runed` shows a single 0.38.0. Scoping to the two parents keeps any future direct `runed` use on its own range.

### openapi-typescript exception kept

- **Choice**: Keep `openapi-typescript>typescript: 6`.
- **Alternatives considered**: Install openapi-typescript from an upstream PR branch (#2818, #2774 or #2872).
- **Reasoning**: 7.13.0 is the latest release and still peers TypeScript 5. Support for 6 and 7 exists only in open PRs (openapi-ts/openapi-typescript#2818, #2774, #2872); installing from a branch is not worth it for a dev-only generator. Codegen of an OpenAPI 3.1 spec with a nullable field and an enum works on Node 26 with TypeScript 6.

### TypeScript stays on 6

- **Choice**: No TypeScript change in this layer.
- **Alternatives considered**: Move to TypeScript 7 in the same layer.
- **Reasoning**: typescript-eslint 8.76.0 still peers `>=4.8.4 <6.1.0`. TypeScript 7 is the next layer of the stack.

## Follow-Up Items

- [ ] Drop both runed overrides once bits-ui and svelte-toolbelt depend on `runed >=0.38`.
- [ ] Drop `openapi-typescript>typescript` once a release peers TypeScript 6.
- [ ] The corepack pin in the Dockerfile and `init-scripts.yml` is not tracked by Dependabot; bump it by hand.
- [ ] After merge, run the Dependabot npm update job once and confirm it picks Node 26 from `engines.node` (dependabot-core #16913); a `.node-version` file is the fallback if it fails with `ERR_PNPM_UNSUPPORTED_ENGINE`.
