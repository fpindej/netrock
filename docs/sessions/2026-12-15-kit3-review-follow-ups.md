# SvelteKit 3 Review Follow-Ups

**Date**: 2026-12-15
**Scope**: Fix what the review of the SvelteKit 3 migration (#683) found: three bugs that also exist on master (sidebar active state in server HTML, a client-controlled `X-Forwarded-Proto` through the `/api` proxy, the email in the register to login URL), plus a check of the shadcn-svelte CLI against the new `#lib/*` aliases.

## Summary

The sidebar marks the current page in the server-rendered HTML, the `/api` proxy sets `X-Forwarded-Proto` from its own URL instead of passing the client's header through, and the register form hands the email to the login page in history state instead of `?email=`. The shadcn-svelte CLI works with the `#lib` aliases once `components.json` declares the `hooks` and `lib` aliases; its generated imports need a documented fix-up.

## Changes Made

| File | Change | Reason |
|------|--------|--------|
| `src/frontend/src/lib/components/layout/nav-active.ts` (new), `AppSidebar.svelte`, `nav-active.test.ts`, `test-fixtures/SidebarShell.svelte` | `isNavPathActive(pathname, path, exact)` compares `page.url.pathname` with `/${path}` on a segment boundary; links still use `resolve(item.path)`, so the file-wide `svelte/no-navigation-without-resolve` disable is gone | During a request Kit's `resolve()` returns `./dashboard` or `../admin/users`, which never equals the pathname, so server HTML had no active item and no `aria-current` until hydration |
| `src/frontend/src/routes/api/[...path]/+server.ts`, `proxy.test.ts`, `docs/before-you-ship.md`, `docs/features.md` | `X-Forwarded-Proto` is always `url.protocol`; tests cover spoofed `http` and `https`, and dropped `X-Forwarded-Host`, `Forwarded`, `X-Real-IP` and client `X-Forwarded-For` | The API trusts the frontend's forwarding headers, so a passed-through value let a client choose the scheme the API sees |
| `src/frontend/src/app.d.ts`, `#lib/components/auth/login-handoff.ts` (new, with test), `RegisterForm.svelte`, `routes/(public)/login/+page.svelte`, `+page.server.ts`, `page.server.test.ts`, `FILEMAP.md` | `goToLoginWithEmail(email)` navigates with `state: { loginEmail }`; the login page reads `page.state.loginEmail` once and clears it with its existing shallow cleanup; the server load no longer reads `?email=` | No PII in URLs: the email landed in browser history, server and proxy access logs and `Referer` |
| `src/frontend/components.json`, `.claude/rules/frontend.md`, `src/frontend/README.md`, `FILEMAP.md` | Adds the `hooks` and `lib` aliases; documents the post-add fix-up, including aligning `nova` output with the existing `ui/` look; the README points to it | shadcn-svelte 1.8.2 refuses the config without them |

## Decisions & Reasoning

### Active state from the route path, not from `resolve()`

- **Choice**: Compare the pathname with `/${routes.x}` (and `/${adminRoutes[key].path}`), the same form server redirects already use.
- **Alternatives considered**: `page.route.id` (needs the `(app)` group stripped and dynamic segments matched); turning off `paths.relative`.
- **Reasoning**: The route constants are the single source, no base path is configured, and relative paths in server HTML are Kit's default for portable output. `AppSidebar` was the only component comparing `resolve()` output with the URL; `ContentHeader`, `CommandPalette` and the dashboard only use it for hrefs and `goto`.

### `X-Forwarded-Proto` from `url.protocol`

- **Choice**: Always set it, from the URL adapter-node computed (`ORIGIN`, else `PROTOCOL_HEADER` when configured, else `https`).
- **Alternatives considered**: Validate the client value; drop the header.
- **Reasoning**: adapter-node already decides the scheme from trusted configuration, so the proxy repeats that decision. No backend change: the API only honours `X-Forwarded-For` and `X-Forwarded-Proto` from trusted networks, and `Hosting:ForceHttps` (default `true`) still overrides the scheme. `X-Forwarded-Host` was never forwarded.

### Email handoff in history state

- **Choice**: `goto(resolve(routes.login), { state: { loginEmail } })`, typed in `App.PageState`, not persisted (`persistState` stays false).
- **Alternatives considered**: `sessionStorage`; a cookie.
- **Reasoning**: History state never leaves the browser and needs no cleanup timer. The login page clears it right after reading, so going back to that entry does not keep the email. Refreshing the login page loses the prefill, which is acceptable. The backend builds no `?email=` links (reset and set-password URL tests already assert that).

### shadcn-svelte CLI with `#lib` aliases

- **Choice**: Add `"hooks": "#lib/hooks"` and `"lib": "#lib"` to `components.json`; document a manual fix-up instead of trying to make the CLI emit `.ts` specifiers.
- **Reasoning**: Probed in a scratch copy: without either alias the CLI stops with "Invalid import alias found". With both, `add hover-card toggle-group --yes` succeeded but wrote `#lib/utils.js` (fails `svelte-check`: cannot find module) and `#lib/components/ui/toggle/index.js`, used double quotes and physical padding classes, fell back from the `default` style to `nova`, and downgraded `tailwind-variants` to `^3.3.1`. After the documented rewrite, format and revert, `pnpm run check` reported 0 errors and lint and build passed.

## Follow-Up Items

- [ ] `components.json` still carries the shadcn (React) `$schema` and the `default` style the CLI no longer supports; decide whether to move to a supported style before regenerating any existing `ui/` component.
- [ ] External links or bookmarks using `/login?email=` no longer prefill the field.
