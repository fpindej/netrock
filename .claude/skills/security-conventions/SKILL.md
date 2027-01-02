---
description: "Project-specific security checks. Preloaded by security-reviewer - not user-invocable."
user-invocable: false
---

# Security conventions

Project-specific checks only. Backend authority, error and logging rules are in `.claude/rules/backend.md`; this file adds what a reviewer would otherwise get wrong.

## Deliberate choices (do not flag)

- Auth cookies `__Secure-ACCESS-TOKEN` / `__Secure-REFRESH-TOKEN` are HttpOnly + Secure with `SameSite=None` on purpose (`CookieService`): the API and the app may live on different subdomains. CSRF is covered by Origin validation in three layers: SvelteKit's built-in CSRF check (production builds only; form, multipart, `text/plain` and bodiless mutations; same origin only, missing `Origin` rejected, `ALLOWED_ORIGINS` does not apply), the SvelteKit `/api` proxy (mutations; same origin + `ALLOWED_ORIGINS`) and the backend `OriginValidationMiddleware`. Non-auth cookies set through `SetCookie` are not HttpOnly.
- CSP (`csp` in the `sveltekit({...})` plugin in `src/frontend/vite.config.ts`): nonce-based `script-src` (Kit appends the per-request `'nonce-...'`; never list a bare `nonce` token, it serializes as a host source); `style-src 'unsafe-inline'` is required for Svelte transitions; Turnstile is allowed in `script-src`/`frame-src`.

## Authority

- Authority only through `PermissionEvaluator`, `IRoleAuthorityResolver` and the guards; `RoleAuthorityRules.IsPlatformOperatorRole` is the only operator test; stored role claims reach authority or API output only through `RolePermissionPolicy.Effective` (raw writers listed in `RoleClaimReaderTests`).
- Ranks: Superuser 300 > Admin 200 > User 100; custom roles default 0 and may be ranked up to just below the lowest platform rank and only below the caller's own, so a custom role can outrank User. No one manages, assigns or removes at or above their own rank, or edits their own roles, locks or deletes themselves.
- A role permission change rotates holders' security stamps and clears their caches.
- When auth or permissions change, check frontend and backend; frontend guards are UX only.

## PII

- Emails, phone numbers and usernames are masked server-side (`PiiMasker`, `WithMaskedPii`) unless the caller has `users.view_pii`; users always see their own data unmasked.
- Masked callers must not be able to probe PII through search, filters or sort order (result counts and row order are oracles too).
- No PII in logs, URLs, tokens or error responses. Identity errors log `IdentityError.Code`, never `.Description` (it can embed emails), and return a static `ErrorMessages` entry.
- Never enable OpenTelemetry DB instrumentation options that capture SQL text or parameters.

## Tokens

- Refresh tokens are one-time-use, claimed atomically (concurrency token, never read-check-write). Reuse outside `ReuseGracePeriod` or past the per-token sibling cap revokes all sessions; reuse inside it issues a sibling bounded by the original absolute expiry.
- Revocation is non-cancellable (no `CancellationToken`, no `UserManager` calls: they do not retry conflicts, and `AspNetUserManager`, if registered, cancels on `RequestAborted`) and always rotates the security stamp or fails loudly.
- Failed-login lockout must never block refresh (anyone could log a victim out).
- Anonymous auth endpoints never reveal whether an account exists: a locked account gets `auth_login_invalid_credentials` with a dummy hash (the real password is never checked and the failed count never grows), a taken email on register gets the same 201 as a new one (the owner is emailed), phone numbers are never checked for uniqueness, register and forgot-password take a fixed minimum time, and an unverified provider email is rejected before the email lookup. The owner learns of a lock by email (once per lockout, and on an admin lock).
- JWT signing key at least 64 characters (options validation enforces).

## Audit and config

- Security-significant actions (login, logout, password, role and permission changes) are audited; the event and any attempt counter are written with `CancellationToken.None`, so a client disconnect cannot skip them; metadata via `JsonSerializer.Serialize`, never interpolation.
- `appsettings.Development.json` and `appsettings.Testing.json` stay out of published images (`StripDevConfig`); secrets only in env vars or `.env`.
