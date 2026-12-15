# Frontend Barrel Imports

**Date**: 2026-12-15
**Scope**: Follow-up to the SvelteKit 3 migration (#683, #636). Import `#lib` barrels and generated modules by name instead of through `/index.ts` and `.js` suffixes. Frontend only, no behaviour change.

## Summary

The SvelteKit 3 migration moved `$lib` to the Node subpath import `#lib/*`, which needs a full file path, so every barrel import read `#lib/components/ui/alert/index.ts` and every Paraglide import `#lib/paraglide/messages.js`. The `package.json` `imports` map now names each barrel and generated module, so the same imports read `#lib/components/ui/alert` and `#lib/paraglide/messages`. Single source files still keep their extension (`#lib/config/server.ts`, `#lib/utils/jobs.ts`), as Node requires; components, `.svelte` files included, are imported only through their folder's barrel. About 880 specifiers in 313 files were rewritten by script, `vi.mock` targets included.

## Changes Made

| File | Change | Reason |
|------|--------|--------|
| `src/frontend/package.json` | `imports`: exact keys for the `api`, `auth`, `config`, `state`, `types` and `utils` barrels, `api/v1` and the three Paraglide modules; `#lib/components/*` -> `<folder>/index.ts`; two exact `noop.js` keys for the shadcn CLI; `#lib/*` kept for single files | Barrels and generated modules resolve by name in Node, Vite, Vitest, ESLint and svelte-check |
| `src/frontend/src/**` | `#lib/<path>/index.ts` -> `#lib/<path>`, `#lib/paraglide/{messages,runtime,server}.js` and `#lib/api/v1.js` without `.js` | Readable imports; mock strings kept in step with the imports they replace |
| `.claude/rules/frontend.md`, `src/frontend/README.md`, `FILEMAP.md`, `docs/troubleshooting.md` | Barrel-name rule, new key for a new barrel folder under `src/lib`, updated shadcn fix-up and examples | Keep the docs in step with the map |

## Decisions & Reasoning

### Exact keys plus one components pattern

- **Choice**: One exact key per barrel folder directly under `src/lib` and per generated module, one `#lib/components/*` pattern for every component folder, `#lib/*` for the rest.
- **Alternatives considered**: A generic `#lib/*` -> `*/index.ts` pattern; keeping the suffixes.
- **Reasoning**: Node picks an exact key first, then the pattern with the longest prefix, and `*` matches across `/`, so `#lib/components/ui/button` and `#lib/components/layout` both reach their `index.ts`. A generic barrel pattern would break every single-file import. The cost is that a file inside a component folder is reachable only through its barrel (none is imported directly today), and a new barrel folder directly under `src/lib` needs its own key.

### Exact `noop.js` keys for the shadcn CLI

- **Choice**: `"#lib/components/noop.js"` and `"#lib/components/ui/noop.js"`, pointing at files that do not exist.
- **Alternatives considered**: A `"#lib/components/*.js"` wildcard (the first version of this PR); changing `components.json` aliases; documenting a manual move of the generated folder.
- **Reasoning**: shadcn-svelte 1.8.2 locates the `components` and `ui` aliases by resolving `<alias>/noop.js` through `imports` and dropping the last 8 characters, so under `#lib/components/*` alone a real `add` installed into `ui/noop.js/<name>`. The wildcard fixed the CLI but made TypeScript auto-import write `#lib/components/<x>/index.js` (measured with the TS 6 language service and svelte-language-server). Exact keys fix the CLI (`add toggle` installs into `ui/toggle`) and auto-import then writes `#lib/components/layout` and `#lib/components/ui/button`. The CLI never reads the file, so the targets need not exist.

### Developer-experience comparison

- Before settling, both styles were measured for a forker: TS 6 language service and svelte-language-server auto-import, the shadcn CLI, and adding a feature folder, a top-level `lib` folder, a single-file import and a rename by following the docs only.
- Explicit suffixes (#683): auto-import from routes writes deep files for barrel symbols (`#lib/utils/ui.ts`, `#lib/api/client.ts`), and an extensionless slip fails `check` but passes `build`, Vitest and ESLint.
- Barrel names: auto-import writes the barrel (`#lib/utils`, `#lib/api`, `#lib/types` ahead of the lucide `User` icon), deep imports into component folders fail loudly in `check` and `build`. The cost is one `imports` key per new top-level barrel folder; forgetting it fails only `check`.
- Shared by both: VS Code's default `shortest` preference writes relative paths inside `src/lib`, and some symbols suggest the wrong package first; these are documented in the rules.

### ESLint guard

- `no-restricted-imports` rejects `#lib/**/index.ts`, `#lib/**/index.js`, `#lib/utils.js`, `#lib/paraglide/*.js` and `#lib/api/v1.js`, so the old spellings and the shadcn CLI output fail `lint` instead of resolving silently through `#lib/*`.

### shadcn fix-up

- A real CLI run (1.8.2, `add toggle-group`) in a scratch copy still writes `#lib/utils.js` and `#lib/components/ui/toggle/index.js` and still downgrades `tailwind-variants` to `^3`. The fix-up is now `#lib/utils.js` -> `#lib/utils` and `#lib/components/ui/<name>/index.js` -> `#lib/components/ui/<name>` (dropping `/index.js`, not only `.js`). With it, `pnpm run check` reported 0 errors.

## Follow-Up Items

- [ ] Drop the two `noop.js` keys once shadcn-svelte no longer locates aliases by resolving `<alias>/noop.js` (check with a real `add` run).
