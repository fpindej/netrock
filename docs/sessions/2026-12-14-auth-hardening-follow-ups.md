# Auth Hardening Follow-Ups

**Date**: 2026-12-14
**Scope**: A 4-PR stack for the auth follow-ups found while documenting the API for #623: Microsoft sign-in email trust (#663), register rollback (#665), consistent auth statuses (#666) and account-existence signals (#664).

## Summary

External sign-in trusts a provider email only when the provider proves it is verified. Registration is atomic, so a failed role step leaves no account behind. `auth_user_not_found` is always 401, and every success without a body is 204. Login, register and the OAuth callback no longer tell an anonymous caller whether an account exists.

## Changes Made

| PR | Change | Reason |
|----|--------|--------|
| #671 `fix/microsoft-unverified-email` | Microsoft reports a verified email only when the ID token from its own code exchange has `email` and `xms_edov` true. It fails closed on a missing or malformed token. Facebook always reports unverified | Microsoft auto-linked by an email it does not verify (the nOAuth pattern), so anyone could take over an account through a tenant with a matching unverified email |
| #673 `fix/register-rollback` | Create and default-role assignment run in one transaction inside the execution strategy. A retry after an ambiguous commit picks up the committed user. Email and audit run once after the commit | A failed role step left an unconfirmed, role-less account that blocked registering again |
| #676 `fix/auth-status-normalize` | `auth_user_not_found` is 401 everywhere. Four bodiless 200s become 204. A spec test rejects any bodiless 2xx other than 201 or 204 | The statuses were accidental (400, 401 or 404 for the same condition; 200 or 204 for the same shape) |
| #679 `fix/auth-enumeration` | A locked account answers like a wrong password, with lockout and admin-lock emails. A taken phone on register answers like a taken email. An unverified OAuth email is rejected before lookup and never creates an account | Each was an account-existence oracle; the login one also let anyone lock out an owner while confirming the account |

## Decisions & Reasoning

### Trust `xms_edov`, not the Graph `mail` property

- **Choice**: Read the ID token payload from the provider's own token exchange and require `email` plus `xms_edov == true`. Keep the Graph `id` as the provider key.
- **Alternatives considered**: Trust Graph `mail` (the old behaviour); key on `oid` + `tid`; validate the token signature again.
- **Reasoning**: Microsoft documents that the `email` claim is not guaranteed verified and must not be used for authorization. The token comes straight from the token endpoint over TLS, so the payload needs no second signature check. Changing the key would orphan existing links, so it is left as a follow-up.

### Handle the ambiguous register commit

- **Choice**: Before committing, record the new user id. A retried attempt first looks it up and returns it if the row exists.
- **Alternatives considered**: Document the gap, as the existing execution-strategy sites do.
- **Reasoning**: Without the check, a commit that succeeded but reported a transient error retries into the duplicate email and returns `auth_registration_invalid`. The account would then exist with no verification email or audit entry. A Postgres test covers the case.

### `auth_user_not_found` is 401, not an enumeration safeguard

- **Choice**: 401 on every endpoint.
- **Alternatives considered**: Keep the mixed statuses, as a possible anti-enumeration measure.
- **Reasoning**: Every site looks up the caller's own account (session user, held 2FA challenge or OAuth link state), never a user-supplied identifier. The frontend refresh middleware acts only on `auth_not_authenticated`, so the new 401 passes through without a refresh loop, including on the anonymous 2FA login.

### Locked accounts look like wrong passwords

- **Choice**: While locked, never check the real password. Burn a dummy hash, keep the failed count unchanged and answer `auth_login_invalid_credentials`. Email the owner once when failed attempts trip the lock, and whenever an admin locks the account.
- **Alternatives considered**: Keep `auth_login_account_locked` and add a CAPTCHA to login; drop lockout.
- **Reasoning**: Any distinct locked answer confirms that a password account exists. Lockout itself stays, because it limits online guessing. The emails give the owner the signal the response no longer carries, and sending one per lockout transition keeps them from becoming a spam vector.

### Unverified provider emails never create accounts

- **Choice**: Reject before the email lookup, whatever the account state. Lookup by provider key still runs first.
- **Alternatives considered**: Create the account unconfirmed and require email verification.
- **Reasoning**: Creating an account would let anyone squat an email through a provider that does not verify it, and answering differently for existing accounts is an oracle. A linked login is a proven identity, so it keeps working, including Facebook, which now always reports unverified.

## Diagrams

```mermaid
flowchart TD
    A[POST /api/auth/login] --> B{User exists with password?}
    B -- no --> D[Dummy hash] --> X[401 invalid credentials]
    B -- yes --> C{Locked out?}
    C -- yes --> D2[Dummy hash, count unchanged] --> X
    C -- no --> E{Password correct?}
    E -- yes --> OK[Tokens or 2FA challenge]
    E -- no --> F{This failure tripped the lock?}
    F -- yes --> M[Email owner once] --> X
    F -- no --> X
```

## Follow-Up Items

- [ ] #674 Admin create and external sign-up have the same no-role gap as register; fixing it needs error-code decisions.
- [ ] #675 CI never runs the `[PostgresFact]` tests, including the register rollback tests.
- [ ] #678 Completing a 2FA login does not re-check lockout.
- [ ] Microsoft: confirm whether personal (consumer) accounts get `xms_edov`, consider keying links on `oid` + `tid`, and test against a real Entra tenant.
- [ ] Re-locking an already locked account sends the admin-lock email again.
