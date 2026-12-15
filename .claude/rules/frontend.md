---
paths:
  - "src/frontend/**"
---

# Frontend rules

Extends the CLAUDE.md hard rules. Copy the nearest existing feature (forms: `#lib/components/settings/ChangePasswordForm.svelte`; detail page with secondary data: `routes/(app)/admin/roles/[id]/`). Page wiring and nav: `/new-page` (`.claude/skills/new-page/SKILL.md`).

## API and errors

- API-first: if the backend lacks data you need, propose the endpoint; do not work around it.
- Types come from `#lib/api/v1.d.ts` (generated: `/gen-types`, `.claude/skills/gen-types/SKILL.md`) aliased in `#lib/types/index.ts`. Server loads use `createApiClient(fetch, url.origin)`; client code uses `browserClient`.
- File uploads use native `fetch()` + `FormData`, not `browserClient` (openapi-fetch breaks multipart); `refreshAll()` after success.
- Branch on the ProblemDetails `code`, never on `detail` text: `getErrorMessage(error, fallback, messagesByCode)` / `getErrorCode()`; unknown codes fall back to `detail`, `title`, then the fallback. Forms with validation and rate limits use `handleMutationError()` with `createCooldown()`/`createFieldShakes()`.
- Auth middleware (`#lib/auth/middleware.ts`) refreshes only on a 401 with code `auth_not_authenticated` (or a body-less 401 on `HEAD`), deduplicates the refresh, and replays once from a pristine clone captured in `onRequest` (safe for all methods: the challenge fires before the endpoint runs). Business 401s (wrong password, 2FA code) are never refreshed. Never retry with the already-sent `Request`: SvelteKit's server `fetch` mutates it with the stale cookie.
- Secondary fetch failures return `[]` plus a `*LoadFailed` flag that the component must show as an `Alert`; only the primary entity failure throws.
- Server env vars are declared in `src/env.ts` (`defineEnvVars`, dynamic and private, so read at runtime) and read through `#lib/config/server.ts` (`$app/env/private`), which is server-only; never export it from the `#lib/config/index.ts` barrel.

## Admin pages and navigation

- `adminRoutes` in `#lib/config/routes.ts` pairs each admin path with its permission and `scope` (`'Tenant'` = Administration, `'Platform'` = Platform); the scope must equal the backend `[PermissionScope]` of the permission's class (`routes.test.ts` parses `AppPermissions.cs`).
- Labels and icons come from `adminPageNav` in `#lib/components/layout/admin-nav.ts`. Sidebar, command palette and dashboard list pages through `getAdminSections(user)`; section links open `getAdminSectionLanding(user, scope)` and hide when it is `undefined`.
- Breadcrumbs: every new page needs `segmentLabels` and `segmentHrefs` entries in `ContentHeader.svelte` (not type-checked).
- Page guards: `` if (!hasPermission(user, adminRoutes.X.permission)) throw redirect(303, `/${routes.dashboard}`) ``. Frontend guards are UX only; the backend is authoritative.
- Roles admin UI target (#603 decision; the current rank fields and `admin_roles_rank*` strings are not migrated yet): new roles UI work shows role order as levels, never rank numbers, sliders or number fields. Ties are one shared level, rank 0 is "No authority" (where new roles start), roles move by relative placement through the server (clients never do rank arithmetic). The only number is a read-only "API rank: N" line on role detail. The backend keeps integer `rank` in every response.

## i18n

- Keys `{domain}_{feature}_{element}`, in the matching feature file under every locale dir in `src/messages/` (en, cs). Nav labels are `nav_*`. `import * as m from '#lib/paraglide/messages.js'`.
- Counts need plural variants (`declarations`/`selectors`/`match`; en `one`/`other`, cs `one`/`few`/`many`/`other`); copy `admin_roles_userCountLabel` (`plurals.test.ts` guards). Format dates and numbers with `getLocale()` from `#lib/paraglide/runtime.js`, never a bare `toLocaleString()`.
- Locales live in `project.inlang/settings.json`; its plugins load from `./node_modules/` (pinned devDependencies), never a CDN URL (`src/inlang-settings.test.ts`).
- `pnpm run check` compiles Paraglide first and must report 0 errors.

## Breakpoints

Mobile-first: base styles at 320px, then `sm:`/`md:`/`lg:`/`xl:`. Verify at 320, 375, 768, 1024, 1440 and 2560 wide, portrait and landscape, light and dark.

## Layout and styling

- `h-dvh`, not `h-screen`. Page content `max-w-7xl mx-auto`; content grids `lg:grid-cols-2` (not `xl:`); dialog grids start `grid-cols-1`. Padding scales `p-4 sm:p-6 lg:p-8`, gaps `gap-2 sm:gap-3 lg:gap-4`. `min-w-0` on text flex children, `shrink-0` on icons and badges.
- Action buttons: default size (no `size="sm"`/`"lg"`), `w-full sm:w-auto`, wrapper `flex flex-col gap-2 sm:flex-row sm:justify-end`.
- Dialogs: keep the shadcn `dialog-content` width (`max-w-[calc(100%-2rem)] sm:max-w-lg`); fit content instead of `overflow-y-auto`.
- Colors only from semantic tokens (`bg-background`, `bg-muted`, `text-muted-foreground`, `text-primary`, `text-destructive`, `border`, `border-destructive`, `ring`; defined in `src/styles/themes.css`), never `text-gray-*`, `bg-white` or hex. Muted backgrounds use `/40`-style opacity.
- Minimum font `text-xs`. Animations `motion-safe:`. Safe areas always with a fallback: `env(safe-area-inset-top, 0px)`, bottom-fixed `pb-[max(...,env(safe-area-inset-bottom,0px))]`.
- Logical CSS covers `start-*`/`end-*`, `text-start`/`text-end`, `border-s`/`border-e` and `gap-*` instead of `space-x-*`, including in generated shadcn components.
- Adding a shadcn component: run `pnpm dlx shadcn-svelte@latest add <name>` in `src/frontend` (checked with CLI 1.8.2). It needs every alias in `components.json`, `hooks` and `lib` included, or it stops with "Invalid import alias". It warns that the `default` style is unsupported and generates the `nova` style. It writes `.js` specifiers (`#lib/utils.js` fails `svelte-check` because `utils` is a folder; the project imports `.ts` barrels), so before committing: rewrite `#lib/utils.js` to `#lib/utils/index.ts` and `#lib/components/ui/<name>/index.js` to `.../index.ts`, convert physical padding and margin classes (`pl-*`, `pr-*`, `ml-*`, `mr-*`) to logical ones, run `pnpm run format`, and revert its `package.json`/`pnpm-lock.yaml` edits (1.8.2 downgraded `tailwind-variants` to `^3`) unless the component needs a new dependency. Until `components.json` moves to a supported style (an open follow-up), also compare the generated classes with a sibling `ui/` component and align sizes, radius, and focus and hover states to the existing look, keep interactive parts at 44px on touch (next bullet), and check it with `/polish-ui`.
- Dense desktop lists may be compact for a fine pointer if they reach 44px on touch via `pointer-coarse:min-h-11`. `ui/sidebar` does this (32px rows with a mouse, 44px on a coarse pointer and in the mobile sheet, wider icon rail); keep those commented divergences when regenerating the shadcn sidebar (`sidebar.test.ts` pins them).
- The `ui/dialog` and `ui/sheet` close buttons are 44px, re-anchored so the icon stays put, and `ui/command/command-dialog.svelte` fits that button into its search row; keep those commented divergences when regenerating (`dialog.test.ts`, `sheet.test.ts`, `command.test.ts`).

## Code

- SvelteKit 3: the Kit config (adapter, CSP) lives in the `sveltekit({...})` plugin in `vite.config.ts` (there is no `svelte.config.js`). Imports use the `#lib/*` subpath import from `package.json` with the file extension: `#lib/utils/index.ts`, `#lib/components/ui/button/index.ts`, `.svelte` for components, `.js` for Paraglide output and `#lib/api/v1.js` for the generated types. Use `$app/env` (not `$app/environment`), `$app/state` (not `$app/stores`) and `refreshAll` (not `invalidateAll`).
- `routes` and `adminRoutes[*].path` in `#lib/config/routes.ts` are Kit `Path` values without a leading slash: components use `resolve(routes.x)`, server `redirect()` uses `` `/${routes.x}` `` (never `resolve()` on the server: it returns relative paths during a request). `goto()` only takes internal routes; external navigation uses `window.location.href`. `redirect()` to another origin needs Kit's `external` opt-in; none exists today, keep it that way unless a flow truly requires it.
- Reactive state only in `.svelte.ts` files under `#lib/state/`; pure helpers stay in `.ts`.
- `noUncheckedIndexedAccess` is on: guard index access.
- ESLint runs type-aware on every `.ts` and `.svelte` file with `@typescript-eslint/no-unnecessary-condition` as an error (shadcn `ui/` excluded): drop `?.`/`??` on values the types say are present; guard globals the DOM types declare but SSR or restricted browsers lack with an explicit `typeof` check.
- Two TypeScripts: `pnpm run check` type-checks with TypeScript 7 (`@typescript/native`, via `svelte-check --tsgo` and the `contentMappers` entry in `tsconfig.json`), while `typescript` stays on 6 for the tools that need its classic `ts.*` compiler API (typescript-eslint, openapi-typescript) and for editors (`tsserver` is 6). `pnpm run check` is authoritative when the editor and CI disagree. TypeScript 7 mode does not infer types for route exports, so annotate every `load`, `actions`, `handle` and `GET`-style export with its `./$types` type (all current ones are). Do not move `typescript` to 7 or drop `contentMappers`.

## Tests

- Vitest, co-located `foo.test.ts`, explicit `import { describe, it, expect, vi } from 'vitest'`. Environment is `node` with `restoreMocks: true`; `src/test-setup.ts` mocks `$app/navigation`, `$app/paths` (`resolve` mirrors Kit), `$app/env` and `$app/state` globally; mock `#lib/config/server.ts` per test. `vi.mock` paths use the same `#lib/...` specifier, extension included, as the import.
- No DOM environment is installed. Component tests render with `render()` from `svelte/server` and assert on the HTML (copy `lib/components/ui/sidebar/sidebar.test.ts`). Load functions are tested directly (`page.server.test.ts` / `layout.server.test.ts` next to the route).
- No conditional tests, no `any` in tests, no new test frameworks or packages without asking.
