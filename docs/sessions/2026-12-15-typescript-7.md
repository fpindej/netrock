# TypeScript 7 Type Checking

**Date**: 2026-12-15
**Scope**: Type-check the frontend with TypeScript 7 side by side with TypeScript 6. Stacked on the Node 26 toolchain layer, itself on the SvelteKit 3 migration (#683).

## Summary

`pnpm run check` now runs `svelte-check --tsgo`, which type-checks `.ts` and `.svelte` files with TypeScript 7.1 (`@typescript/native`) through the Svelte content mapper. `typescript` stays on 6 for the tools that need its JavaScript API. The check reports the same result as before (0 errors, the 9 known warnings) in about 3 s instead of 5 s.

## Changes Made

| File | Change | Reason |
|------|--------|--------|
| `src/frontend/package.json`, `pnpm-lock.yaml` | `@typescript/native` as `npm:typescript@7.1.1-rc`, `@sveltejs/ts-content-mapper` ^0.2.0; `check` and `check:watch` pass `--tsgo` | TypeScript 7 type check next to TypeScript 6 |
| `src/frontend/tsconfig.json` | `contentMappers: [{ "package": "@sveltejs/ts-content-mapper", "include": ["src/**/*"] }]` | TypeScript 7 sees `.svelte` files only through a content mapper; `include` keeps it to the app's own files, so dependencies are read from their published `.d.ts` |
| `.claude/rules/frontend.md`, `review-dependabot` skill, `.github/dependabot.yml`, `src/frontend/README.md` | Document the two TypeScripts and how to review their bumps | Keep the setup from being undone by a well-meant bump |

## Decisions & Reasoning

### Side by side instead of `typescript` 7

- **Choice**: Keep `typescript` ^6 and add TypeScript 7 as `@typescript/native`, the layout svelte-check recommends.
- **Alternatives considered**: `typescript` 7.0.2 or 7.1.1-rc as the only TypeScript.
- **Reasoning**: TypeScript 7 ships no classic `ts.*` compiler API (its new API under `typescript/unstable/*` is not what these tools use). With it as `typescript`, typescript-eslint 8.76 stops ("does not support TS 7.0", canary too) and openapi-typescript 7.13 crashes on `ts.factory`. SvelteKit and svelte-check also need 7.1 or later, so 7.0.2 fails outright.

### Pin the 7.1 release candidate

- **Choice**: `7.1.1-rc`, exact.
- **Alternatives considered**: Wait for 7.1 stable.
- **Reasoning**: svelte-check's content-mapper mode needs 7.1, and only the RC exists today. It only runs in `pnpm run check`; builds, tests, lint and codegen do not touch it (typescript-eslint 8.76 lists `@typescript/native` as an optional peer for an experimental backend that stays off), so a regression shows up as a check failure, not as a runtime change. Dropping this layer reverts to TypeScript 6 checking with no other effect. Move to `^7.1` when it ships.

### Verified, not assumed

- A planted type error in a `.ts` file, one in a `.svelte` script and one in `.svelte` markup were all reported by `--tsgo`.

### Editors stay on TypeScript 6

- **Choice**: Leave `tsserver` (and so editor diagnostics) on TypeScript 6.
- **Alternatives considered**: Point editors at `@typescript/native`.
- **Reasoning**: The Svelte language tools and typescript-eslint need TypeScript 6 in the editor. svelte-check warns of minor diagnostic differences between the two, so `pnpm run check` is the authority; TypeScript 7 mode also does not infer route export types, which every route already annotates.

## Follow-Up Items

- [ ] Move `@typescript/native` from `7.1.1-rc` to `^7.1` once TypeScript 7.1 is stable.
- [ ] Move `typescript` to 7 and drop `@typescript/native` once typescript-eslint supports TypeScript 7 (typescript-eslint/typescript-eslint#10940) and openapi-typescript ships TypeScript 7 support.
