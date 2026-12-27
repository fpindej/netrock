# Expired invitation cleanup

A workspace invitation stores the address an owner entered. Expiry stops redemption but keeps the row until the owner revokes it or invites the same address again. To erase expired addresses, the deployment owner runs [`expired-invitation-cleanup.sql`](../src/backend/database/expired-invitation-cleanup.sql). The application never runs it and gains no access from it. Nothing is scheduled by default.

## What it removes

Only invitations whose deadline passed more than 24 hours ago by the database clock (`"ExpiresAt" < statement_timestamp() - interval '24 hours'`). Invitations last 72 hours, so rows become eligible about 96 hours after issuance. With successful daily runs, expect removal around 96–120 hours after issuance. Without successful runs there is no cleanup deadline. This does not erase backups. The extra 24 hours cover clock differences between the application and the database. The rule is fixed. The script takes no parameters, never touches pending invitations and prints only a count, never an address or ID.

It writes no receipt and changes no account, membership, role or workspace receipt. Existing `workspace_invitation.issued` receipts stay. If an owner later invites a removed address again, the application records only the new `issued` receipt, without the `workspace_invitation.expired` receipt it writes when it replaces a stored expired row.

## How it stays inside row security

The invitation table forces row security, so its owner sees no rows under the managed policies. The script runs one transaction that:

1. Takes an exclusive lock on `auth."WorkspaceInvitations"`, waiting at most 5 seconds for it.
2. Refuses unless the current role owns the table, the table is an ordinary table that enables and forces row security for that role (a superuser or `BYPASSRLS` role is refused), `"ExpiresAt"` is `timestamptz`, and the table has exactly the five permissive policies named and marked by `workspace-invitation-row-security v1`. The runtime check verifies their definitions. The fixed predicate bounds the deletion either way.
3. Adds two temporary policies for the current role only, one to read and one to delete rows past the cutoff, deletes with the same predicate and checks the count.
4. Drops both policies and refuses to commit unless row security, grants and every policy match their state before the run.

Other sessions never see the temporary policies. A transaction abort rolls back the deletion and policy changes together. See PostgreSQL 18 on [row security](https://www.postgresql.org/docs/18/ddl-rowsecurity.html).

## Running it

Connect directly (no pooler) to the primary as the dedicated owner login that runs [database preparation](before-you-ship.md#database-preparation). PostgreSQL 18 is the verified target.

```bash
psql -X -q -v ON_ERROR_STOP=1 -f src/backend/database/expired-invitation-cleanup.sql
```

Never grant the owner role to a maintenance or scheduler login: preparation refuses an owner with members (see [owner transfer](owner-transfer.md)). Never run it as the application's runtime login, a superuser or a role that bypasses row security: each is refused.

Choose a quiet maintenance window. The application may stay up, but all access to this table, including the Home inbox and startup checks, can queue behind the [exclusive lock](https://www.postgresql.org/docs/18/explicit-locking.html). The 5-second [lock timeout](https://www.postgresql.org/docs/18/runtime-config-client.html) limits each lock acquisition only. The cleanup statement has a separate 60-second timeout. The lock lasts until the transaction ends. Neither timeout bounds the delay other sessions may see.

The count notice precedes commit. Check the process exit status. If the connection drops during commit, the outcome may be unknown. After resolving the connection issue, rerun safely with the current cutoff. Do not treat a zero count on retry as proof of what committed previously.

## Scheduling

Prefer the same restricted maintenance environment you use for database preparation. Automate only if the runner can protect schema-owner credentials and restrict who can change or trigger the job. Record successful completion and the count, alert on failures and missed runs, and retry during a quiet period. Avoid overlapping runs.

## When the policies change

The script accepts only `workspace-invitation-row-security v1`. After a new policy version, update its managed policy list and marker together with the installer. If the invitation lifetime changes, review the 24-hour grace in this file and the script.
