# MyProject frontend

MyProject uses SvelteKit, Svelte 5, TypeScript, Tailwind CSS 4 and shadcn-svelte. Start the [full stack](../../README.md#quick-start) with Aspire.

<!-- {INIT_IF_SINGLE} -->In single-workspace mode, new ordinary accounts join without permissions. The owner assigns local roles.
<!-- {INIT_IF_MULTIPLE} -->In multiple-workspace mode, new ordinary accounts need a separate workspace invitation from the owner.

## Tech Stack

| Layer     | Technology                                     |
| --------- | ---------------------------------------------- |
| Framework | SvelteKit + Svelte 5 (Runes)                   |
| Language  | TypeScript (Strict)                            |
| Styling   | Tailwind CSS 4                                 |
| UI        | shadcn-svelte (bits-ui)                        |
| i18n      | Paraglide JS                                   |
| API       | openapi-typescript + openapi-fetch (type-safe) |

## Getting Started

### Prerequisites

- Node.js 26+ with pnpm through corepack: `npm install -g corepack && corepack enable` (Node 25+ no longer bundles corepack)
- .NET 10 SDK for API type generation

### Installation

```bash
pnpm install
```

### Development

```bash
pnpm run dev
```

### Generate API Types

When the backend API changes, regenerate the TypeScript types:

```bash
pnpm run api:generate
```

This builds the backend and exports its OpenAPI spec in process. It needs the .NET SDK, but no running API, database or Docker.

### Build

```bash
pnpm run build
```

## Project Structure

```
src/
├── lib/
│   ├── api/           # API client, error handling, generated types
│   ├── auth/          # Authentication utilities
│   ├── components/    # UI components (grouped by feature)
│   │   ├── ui/        # shadcn base components
│   │   ├── admin/     # Admin management components
│   │   ├── auth/      # Login, Register components
│   │   ├── common/    # Shared components
│   │   ├── dashboard/ # Dashboard widgets
│   │   ├── layout/    # Header, Sidebar, Navigation
│   │   ├── oauth/     # OAuth provider components
│   │   ├── profile/   # Profile page components
│   │   └── settings/  # Settings and security components
│   ├── config/        # Configuration (i18n, server, routes)
│   ├── hooks/         # Svelte hooks and reactive utilities
│   ├── schemas/       # Zod validation schemas
│   ├── state/         # Reactive state (.svelte.ts files)
│   ├── types/         # Type definitions
│   └── utils/         # Pure utility functions
├── messages/          # i18n translation files ({locale}/*.json per feature)
└── routes/
    ├── (app)/         # Authenticated routes
    ├── (public)/      # Public routes (login)
    └── api/           # API proxy routes
```

### Feature-Based Organization

Components and features are grouped by domain, making it easy to:

- **Add features**: Create a new folder under `components/` with related components
- **Remove features**: Delete the folder and its references (routes, translations, imports)

For example, to remove the profile feature entirely:

1. Delete `src/lib/components/profile/`
2. Delete `src/routes/(app)/profile/`
3. Remove profile-related keys from `auth.json` in each locale directory under `src/messages/`
4. Remove any imports referencing profile components

## Working with the Codebase

### Key Patterns

**Svelte 5 Runes** - Use `$state`, `$props`, `$derived`, `$effect`:

```svelte
<script lang="ts">
	interface Props {
		user: User;
	}

	let { user }: Props = $props();
	let count = $state(0);
	let doubled = $derived(count * 2);
</script>
```

**API Calls** - Use the type-safe client:

```typescript
import { browserClient } from '#lib/api';

const { response, data, error } = await browserClient.GET('/api/users/me');
```

**Translations** - Use Paraglide with type-safe keys:

```svelte
<script lang="ts">
	import * as m from '#lib/paraglide/messages';
</script>

<h1>{m.auth_login_title()}</h1>
```

**Styling** - Use Tailwind with logical properties for RTL support:

```html
<!-- Use logical properties -->
<div class="ms-4 ps-2 text-start">
	<!-- Avoid physical properties -->
	<div class="ml-4 pl-2 text-left"></div>
</div>
```

✅ Logical: `ms-*`, `me-*`, `ps-*`, `pe-*`, `text-start`  
❌ Physical: `ml-*`, `mr-*`, `pl-*`, `pr-*`, `text-left`

### Adding UI Components

Check [shadcn-svelte](https://shadcn-svelte.com/) before creating custom components:

```bash
pnpm dlx shadcn-svelte@latest add <component-name>
```

The CLI output needs a fix-up before committing (`.js` import specifiers, physical padding and margin classes, the `nova` style and a `tailwind-variants` downgrade in `package.json`). Follow the shadcn bullet under Layout and styling in [`.claude/rules/frontend.md`](../../.claude/rules/frontend.md).

### Import Conventions

```typescript
// Use barrel exports
import { Header, AppSidebar } from '#lib/components/layout';
import { browserClient } from '#lib/api';

// Other single files keep their extension
import { SERVER_CONFIG } from '#lib/config/server.ts';

// Don't import files inside a component folder (does not resolve)
import Header from '#lib/components/layout/Header.svelte';
```

✅ Import barrels and generated modules by name (`#lib/api`, `#lib/components/layout`, `#lib/paraglide/messages`); the `imports` map in `package.json` points them at `index.ts` or the generated file. A new barrel folder directly under `src/lib` needs its own key there; component folders are covered by the `#lib/components/*` pattern  
❌ Don't import `.svelte` files from a component folder; use its barrel

## Adding a workspace destination

1. Keep the route under `/t/[tenantId]`. In its server load, await the authenticated parent and return `workspace` from `readWorkspaceAccess(event)` in `#lib/server/workspaces.ts`. Check the required grant before loading protected data. The API must enforce it independently. Check membership IDs on related reads and writes.
2. Add one item in [workspaceLinks](src/lib/components/layout/workspace-nav.ts). Follow the Roles entry for a local permission check. Use `workspace.permissions.includes(...)` for a grant and check `workspace.isOwner` only when the endpoint explicitly permits owners. Build the path from `base`, supply a Lucide icon and an English and Czech message, and match the path or view independently of filters and paging. The sidebar, collapsed rail, mobile drawer and palette consume this list.
3. Test an admitted member, a missing grant, a copied URL, switching and revocation. Use [the workspace tests](#workspace-browser-checks). Keep platform-only links in `adminRoutes`. The workspace directory, account role names and platform grants cannot establish local access.

## Workspace browser checks

Run `pnpm exec vitest run workspace.browser` to mount the app layout with Home, Profile, Settings and Users in Chromium. The tests use a fixed local clock, synthetic accounts and a stubbed API client. They need no AppHost or credentials. All accounts share one role name so that navigation and actions must follow permissions.

Set `VITE_WORKSPACE_SCREENSHOTS=1` for the same command to save fixture-only PNGs in `test-results/workspace/`. Use the [design checklist](../../docs/design/SPEC.md) to review the 1440px Home views for members, limited administrators and platform operators. Check the narrow, landscape, collapsed, empty, restricted and error views too. The tests check element geometry and serious or critical axe findings across representative combinations of both languages, both modes and all three palettes. The generated directory stays ignored.

Manual coverage still includes real screen readers, physical touch devices, browser zoom, other browser engines and server-side permission changes. The workspace suite simulates access loss during a response. For a live deployment, also confirm that the platform switch stops the stream, removes all assistant entry points and leaves workspace search usable.

## End-to-end smoke tests

`e2e/` holds a small Playwright suite for the flows that must never break: registration, password recovery, login, two-factor sign-in, admin role assignment and the invitation email. It drives Chromium against the real stack (frontend, API proxy, API, PostgreSQL, MailPit) and fails on serious or critical [axe](https://github.com/dequelabs/axe-core) violations on the pages it visits.

Start the AppHost (see [Development](../../docs/development.md#local-development-aspire)), then run:

```bash
pnpm run test:e2e
```

The suite reads the frontend port and the seeded superuser from the development settings of the AppHost and the API. If yours differ, for example because you changed the superuser's password in the app, set these variables:

| Variable                                           | Default                                         |
| -------------------------------------------------- | ----------------------------------------------- |
| `E2E_BASE_URL`                                     | `Ports:Frontend` of the AppHost on localhost    |
| `E2E_MAILPIT_URL`                                  | The base URL's port + 8                         |
| `E2E_SUPERUSER_EMAIL` and `E2E_SUPERUSER_PASSWORD` | The first entry of `Seed:Users` in the settings |

- To run the workspace checks locally, set `E2E_DISPOSABLE_WORKSPACE=1` for Playwright. Match its expected mode to the actual stack. Set `DatabasePreparation__InitializeMultipleWorkspaces=true` for multiple workspaces and leave it unset for single mode. These checks cover owner acceptance, two tabs, suspension, invitations, removal, copied-link denial, avatar access and the restricted worker. They leave owners in place and run maintenance. See [both installation modes](../../docs/tenant-isolation-tests.md#browser-verification). Discard the entire stack afterward.
- Only run it against a local, throwaway stack. The superuser must not have two-factor authentication.
- A failed test leaves a trace in `test-results/`. Traces contain passwords and tokens, so do not share one from a stack that holds real data. Open it with `pnpm exec playwright show-trace <trace.zip>`.
- Tests run in parallel and share only the superuser. Take accounts from the `accounts` fixture, which deletes them afterwards, and never sign out the superuser or change that account: signing out ends all of its sessions.
- Import `test` from `e2e/support/test.ts`, open pages with `openPage` (it waits for hydration), select by role and accessible name, and call `checkAccessibility` on every page or dialog a flow visits.
- Fix accessibility violations rather than excluding them. If one has to stay, exclude that rule on that page only, with a comment that links its issue.

## Quality Checks

Before committing, run all checks:

```bash
pnpm run test     # Run Node and browser tests
pnpm run format   # Fix formatting
pnpm run lint     # Check lint errors
pnpm run check    # TypeScript/Svelte check
pnpm run build    # Verify build
```

## AI Assistant Instructions

For detailed coding conventions, patterns, and best practices, see [`CLAUDE.md`](../../CLAUDE.md) and the frontend rules in [`.claude/rules/frontend.md`](../../.claude/rules/frontend.md). These files guide AI assistants (and developers) working on this codebase.

## Available Scripts

| Script         | Description                                        |
| -------------- | -------------------------------------------------- |
| `dev`          | Start development server                           |
| `build`        | Create production build                            |
| `preview`      | Preview production build                           |
| `test`         | Run tests with Vitest (Node and Chromium)          |
| `test:watch`   | Run tests in watch mode                            |
| `test:e2e`     | Run the Playwright smoke tests (needs the AppHost) |
| `check`        | Run Svelte/TypeScript checks (TypeScript 7)        |
| `check:watch`  | Run Svelte/TypeScript checks (TypeScript 7, watch) |
| `lint`         | Run ESLint and Prettier checks                     |
| `format`       | Format code with Prettier                          |
| `api:generate` | Generate API types from OpenAPI spec               |

`test` and `test:e2e` need Chromium. Install it once, and again after a Playwright update: `pnpm exec playwright install --only-shell chromium`.
