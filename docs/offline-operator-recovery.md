# Offline operator recovery

Use this procedure when a platform operator is administratively locked and no other operator can sign in. It lifts exactly one lock, offline, with a permanent platform audit event. Stop application traffic first. The database must stay running for the deployment owner to perform this procedure.

It restores sign-in for an existing operator and nothing else. A local sign-in still requires the password and any configured second factor. An external sign-in relies on the provider’s authentication policy and does not prompt for the local second factor. Peer recovery, opening or revoking diagnostics, workspace provisioning, first-owner nominations and withdrawals, suspension, resumption and offering ownership to a member require a local sign-in less than 15 minutes old. A password alone qualifies if two-factor authentication is off. Recovery grants no new role, permission or membership. After sign-in, existing non-owner memberships work again. Revoked ownership stays blocked.

## When to use it

Only for an account that holds a platform-scope role granting all permissions, has a confirmed email and no pending invitation, and is under an active administrative lock. Ordinary unlock refuses a platform operator (`admin_operator_unlock_requires_recovery`). If another operator can sign in, use [peer recovery](tenant-boundaries.md#recovering-a-locked-account).

The database cannot tell whether a person can sign in. An online administrative lock must leave at least one other operator the application counts as eligible, so the dry run usually lists one or more peers. Before you apply, confirm out of band that none of the listed peers can sign in and record how you checked in the incident ticket. If a listed peer is compromised, handle that first. Recovering an operator does not contain another account.

## Before you start

- Open an incident ticket. You need its reference and a short staff handle for the person running the script. Use letters, digits and `. _ : # / -` only, at most 64 characters. Never use an email, a name or a secret.
- Find the target's user ID and the lock ID. Verify the target against the incident ticket. Match the lock ID to the account’s `AdminLockUser` audit event.

    ```sql
    SELECT "UserId", "LockId" FROM auth."AdministrativeLocks" WHERE "UserId" = '<user id>';
    ```

- Stop the application and all jobs, and disconnect every other database client. The script refuses both connected clients and unidentified sessions. Without statistics access, PostgreSQL can also hide the type of a background worker. Ask the database administrator to check unidentified sessions. Retry after transient workers finish. For persistent workers, use an owner with approved `pg_read_all_stats` access during maintenance. Never grant this to the application. Remove temporary grants, including any membership in the owner role, before database preparation. A conflicting table lock stops the procedure immediately. Check for remaining writers before retrying.
- Take and verify a [full backup](before-you-ship.md#backups).
- Connect directly (no pooler) as the owner of the `auth` and `audit` tables. PostgreSQL 18 is the verified target. Use the same login and owner role for the dry run and apply. The effective role must own all affected tables.

## Steps

Set `USER_ID`, `LOCK_ID`, `TICKET` and `STAFF_HANDLE` in your shell using the verified incident details. Put the reviewed list in `PEER_IDS` before applying.

1. Dry run. It prints the plan, the eligible peers it found and counts of credentials it would revoke, then rolls back.

    ```bash
    psql -X -q -v ON_ERROR_STOP=1 -v target="$USER_ID" -v lock_id="$LOCK_ID" \
        -v incident="$TICKET" -v actor="$STAFF_HANDLE" -f src/backend/database/offline-operator-recovery.sql
    ```

2. Review `eligible_peers`. If it is not empty, confirm that none of those accounts can sign in, as described above.
3. Apply. Set `peers_unavailable` to the exact comma-separated list of IDs from the dry run in the same order. Copy it exactly, in lowercase with no spaces. Leave it out when the list is empty. If the list changes, apply fails. Review the new list before retrying.

    ```bash
    psql -X -q -v ON_ERROR_STOP=1 -v target="$USER_ID" -v lock_id="$LOCK_ID" \
        -v incident="$TICKET" -v actor="$STAFF_HANDLE" -v peers_unavailable="$PEER_IDS" -v apply=on \
        -f src/backend/database/offline-operator-recovery.sql
    ```

4. If you added a shared cache backend for the application's HybridCache (the template keeps it in process), clear it. Then start the application. The recovered operator signs in normally. Old sessions stay revoked.
5. Record the recovery receipt in the incident ticket. Confirm that the operator can sign in and that affected workspaces remain contained.

Running the same command again before anything else changes reports `already_recovered` and writes nothing. If the account is locked again, the old lock ID no longer matches and the script refuses.

## What it writes

The following changes commit in a single serializable transaction.

- Deletes the `auth."AdministrativeLocks"` row.
- Clears `LockoutEnd` and `AccessFailedCount`, and rotates the security and concurrency stamps of the account.
- Revokes the account's refresh tokens, sessions and two-factor challenges that are still live. Normally the lock already did this.
- Inserts one `AdminUnlockUser` event targeting the account with no actor account. Its metadata holds the `lockId`, `source` (`offline-operator-recovery v1`), `incident`, `actor`, `databaseLogin` (the connected login), `databaseRole` (the effective owner), `eligiblePeers`, `peersAttested` (true when the operator confirmed a nonempty list), `revokedCredentials` and `authorityScope` (`platform`).

The audit APIs show the unlock event and omit the offline metadata. Only the stored receipt includes staff references, database login and peer IDs.

Recovery does not change the password, two-factor settings, external logins, roles, `auth."OwnershipRevocations"` or any workspace or membership. A compromised owner's ownership stays revoked and any workspace suspension stays in place. Recover workspace ownership separately.

## What it refuses

Any failure rolls back the transaction and exits with a nonzero status.

| Refused | Why |
|---|---|
| Missing or malformed target, lock ID, incident or actor, or an `apply` other than `on` or `off` | Invalid input |
| Unknown account, no platform operator role, or only a tenant role that grants all permissions | Existing platform operators only |
| Unconfirmed email, pending invitation, or no password and no external login | The account could not sign in after recovery |
| No active lock with that ID, a receipt that is not this account's `AdminLockUser`, or a latest ownership revocation with another ID | Not the exact current incident |
| Eligible peers without a matching `peers_unavailable` | Unconfirmed claim that no peer can sign in |
| Other connected clients, an effective role that does not own the tables, or row security that would filter results | Preconditions |

The [legacy import](legacy-lock-reconciliation.md) creates matching ownership revocations. A missing revocation indicates drift. An administrative incident remains authoritative even if the Identity throttle timestamp has expired.

## Verification

While `.claude/skills/init-verify/` exists (template repository only), `.claude/skills/init-verify/scripts/operator-recovery-verify.sh` runs the script against a disposable PostgreSQL 18 container loaded with the upgraded schema, the upgrade fixture, a locked operator and a workspace. It covers the dry run, peer attestation, apply, clean repeat, a replay after a later lock, atomic credential revocation and every refusal above, and checks that each refused run leaves the database unchanged.
