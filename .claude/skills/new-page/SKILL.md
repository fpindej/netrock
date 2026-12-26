---
description: Add a frontend route, screen or admin page under src/frontend/src/routes/ - the single home for page wiring, server loads, permission guards, navigation (adminRoutes, adminPageNav, sidebar, command palette, breadcrumbs), sitemap and page i18n keys.
user-invocable: true
---

Copy the closest page:

- Admin page with server data: `src/frontend/src/routes/(app)/admin/jobs/+page.server.ts` (guard, `createApiClient`, error handling) and `+page.svelte` (`svelte:head` meta keys, `PageHeader` in a `space-y-6` shell).
- Plain authenticated page: `src/frontend/src/routes/(app)/settings/+page.svelte`.

Route groups: `(app)` is authenticated (the default), `(public)` is unauthenticated.

## Page

- `svelte:head` uses `m.meta_titleTemplate({ title: m.meta_<page>_title() })` and `m.meta_<page>_description()`.
- Server data loads in `+page.server.ts` through `createApiClient(fetch, url.origin)`. When `response.ok` is false, use `throw error(response.status, m.serverError_*())`. Keep backend `detail` and `title` out of the error body because SvelteKit serializes it into page data. Then narrow the primary entity once with `if (!data) throw error(500, m.serverError_*())` (an ok response without a body) and return it as is, with no `?? []` or `?.` fallbacks on required fields. `user` comes from `await parent()`; do not return it again.
- New response schemas get a type alias in `src/frontend/src/lib/types/index.ts` after /gen-types (`.claude/skills/gen-types/SKILL.md`).
- i18n keys go in the page's feature file under `src/frontend/src/messages/{en,cs}/` (every locale). Nav labels are `nav_*` keys in that feature file (for example `nav_adminJobs` in `jobs.json`, `nav_settings` in `core.json`). A new feature file must also be listed in the `pathPattern` of `src/frontend/project.inlang/settings.json`.

## Admin page

- Add an entry to `adminRoutes` in `src/frontend/src/lib/config/routes.ts`: `path` (a Kit `Path` without a leading slash, e.g. `'admin/jobs'`), `permission`, and `scope` equal to the `[PermissionScope]` of the permission's class in `AppPermissions.cs`. `'Tenant'` lists the page under Administration, `'Platform'` under Platform. `routes.test.ts` parses `AppPermissions.cs` and fails on a mismatch. A new permission: /add-permission (`.claude/skills/add-permission/SKILL.md`).
- Add its label and icon to `adminPageNav` in `src/frontend/src/lib/components/layout/admin-nav.ts`. `pnpm run check` fails until the page has both entries.
- Guard the load: `` if (!hasPermission(user, adminRoutes.X.permission)) throw redirect(303, `/${routes.dashboard}`); ``
- Do not hand-add the page anywhere else. The sidebar, command palette and dashboard section cards list it through `getAdminSections` / `getAdminSectionLanding`, filtered per permission.

## Non-admin page

- Add the path (no leading slash) to `routes` in `src/frontend/src/lib/config/routes.ts`.
- Add navigation by hand: a `NavItem` in `items` of `src/frontend/src/lib/components/layout/AppSidebar.svelte` if it belongs in the sidebar, and an entry in `navItems` of `CommandPalette.svelte`. Nothing derives these from `routes`.
- Public page: add it to `publicRoutes` in `src/frontend/src/routes/sitemap.xml/+server.ts`.

## Every `(app)` page

Breadcrumbs render only on detail pages. If the new page is a section that will have detail pages below it, add its segment to `sections` in `src/frontend/src/lib/components/layout/ContentHeader.svelte` (nothing type-checks it); a detail page sets its own label with `setDynamicLabel`. A plain section page needs no entry.
