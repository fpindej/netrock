# Frontend Barrel Imports

**Date**: 2026-12-15
**Scope**: Follow-up to the SvelteKit 3 migration (#683, #636). Import `#lib` barrels and generated modules by name instead of through `/index.ts` and `.js` suffixes. Frontend only, no behaviour change.

## Summary

The SvelteKit 3 migration moved `$lib` to the Node subpath import `#lib/*`, which needs a full file path, so every barrel import read `#lib/components/ui/alert/index.ts` and every Paraglide import `#lib/paraglide/messages.js`. The `package.json` `imports` map now names each barrel and generated module, so the same imports read `#lib/components/ui/alert` and `#lib/paraglide/messages`. Single source files still keep their extension (`#lib/config/server.ts`, `#lib/utils/jobs.ts`), as Node requires; components, `.svelte` files included, are imported only through their folder's barrel. About 880 specifiers in 313 files were rewritten by script, `vi.mock` targets included.

## Changes Made

| File | Change | Reason |
|------|--------|--------|
| `src/frontend/package.json` | `imports`: exact keys for the `api`, `auth`, `config`, `state`, `types` and `utils` barrels, `api/v1` and the three Paraglide modules; `#lib/components/*` -> `<folder>/index.ts`; `#lib/components/*.js` for the shadcn CLI; `#lib/*` kept for single files | Barrels and generated modules resolve by name in Node, Vite, Vitest, ESLint and svelte-check |
| `src/frontend/src/**` | `#lib/<path>/index.ts` -> `#lib/<path>`, `#lib/paraglide/{messages,runtime,server}.js` and `#lib/api/v1.js` without `.js` | Readable imports; mock strings kept in step with the imports they replace |
| `.claude/rules/frontend.md`, `src/frontend/README.md`, `FILEMAP.md`, `docs/troubleshooting.md` | Barrel-name rule, new key for a new barrel folder under `src/lib`, updated shadcn fix-up and examples | Keep the docs in step with the map |

## Decisions & Reasoning

### Exact keys plus one components pattern

- **Choice**: One exact key per barrel folder directly under `src/lib` and per generated module, one `#lib/components/*` pattern for every component folder, `#lib/*` for the rest.
- **Alternatives considered**: A generic `#lib/*` -> `*/index.ts` pattern; keeping the suffixes.
- **Reasoning**: Node picks an exact key first, then the pattern with the longest prefix, and `*` matches across `/`, so `#lib/components/ui/button` and `#lib/components/layout` both reach their `index.ts`. A generic barrel pattern would break every single-file import. The cost is that a file inside a component folder is reachable only through its barrel (none is imported directly today), and a new barrel folder directly under `src/lib` needs its own key.

### `#lib/components/*.js` for the shadcn CLI

- **Choice**: Add `"#lib/components/*.js": "./src/lib/components/*.js"`, one key beyond the planned map.
- **Alternatives considered**: Changing `components.json` aliases; documenting a manual move of the generated folder.
- **Reasoning**: shadcn-svelte 1.8.2 locates the `ui` and `components` aliases by resolving `<alias>/noop.js` through `imports` and dropping the last 8 characters. Under `#lib/components/*` that resolved to `ui/noop.js/index.ts`, so a real `add toggle-group` run installed into `src/lib/components/ui/noop.js/toggle-group`. No alias under `#lib/components` avoids the pattern. The `.js` key has the same prefix and a longer key, so both Node and the CLI's resolver prefer it for `.js` specifiers, and the CLI installs into `ui/<name>` again. No app specifier ends in `.js` under `#lib/components`, and a Node resolve check confirmed barrels still map to `index.ts`.

### shadcn fix-up

- A real CLI run (1.8.2, `add toggle-group`) in a scratch copy still writes `#lib/utils.js` and `#lib/components/ui/toggle/index.js` and still downgrades `tailwind-variants` to `^3`. The fix-up is now `#lib/utils.js` -> `#lib/utils` and `#lib/components/ui/<name>/index.js` -> `#lib/components/ui/<name>` (dropping `/index.js`, not only `.js`). With it, `pnpm run check` reported 0 errors.

## Follow-Up Items

- [ ] Drop the `#lib/components/*.js` key once shadcn-svelte no longer locates aliases by resolving `<alias>/noop.js` (check with a real `add` run).
