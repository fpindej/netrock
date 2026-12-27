# Expired invitation cleanup

A workspace invitation stores the address an owner entered. Expiry stops redemption but keeps the row until the owner revokes it or invites the same address again. To erase expired addresses, the deployment owner runs [`expired-invitation-cleanup.sql`](../src/backend/database/expired-invitation-cleanup.sql). The application never runs it and gains no access from it. Nothing is scheduled by default.

## What it removes

Only invitations whose deadline passed more than 24 hours ago by the database clock (`"ExpiresAt" < statement_timestamp() - interval '24 hours'`). Invitations last 72 hours, so a row goes about 96 hours after issuance. The extra 24 hours cover clock differences between the application and the database. The rule is fixed. The script takes no parameters, never touches pending invitations and prints only a count, never an address or ID.

It writes no receipt and changes no account, membership, role or workspace receipt. Existing `workspace_invitation.issued` receipts stay. If an owner later invites a removed address again, the application records only the new `issued` receipt, without the `workspace_invitation.expired` receipt it writes when it replaces a stored expired row.

## How it stays inside row security

The invitation table forces row security, so its owner sees no rows under the managed policies. The script runs one transaction that:

1. Takes an exclusive lock on `auth."WorkspaceInvitations"`, waiting at most 5 seconds for it.
2. Refuses unless the current role owns the table, the table is an ordinary table that enables and forces row security for that role (a superuser or `BYPASSRLS` role is refused), `"ExpiresAt"` is `timestamptz`, and the table has exactly the five permissive policies named and marked by `workspace-invitation-row-security v1`. The runtime check verifies their definitions. The fixed predicate bounds the deletion either way.
3. Adds two temporary policies for the current role only, one to read and one to delete rows past the cutoff, deletes with the same predicate and checks the count.
4. Drops both policies and refuses to commit unless row security, grants and every policy match their state before the run.

Other sessions never see the temporary policies. Any failure, including a lost connection, rolls back the deletion and the policies together.

## Running it

Connect directly (no pooler) to the primary as the dedicated owner login that runs [database preparation](before-you-ship.md#database-preparation). PostgreSQL 18 is the verified target.

```bash
psql -X -q -v ON_ERROR_STOP=1 -f src/backend/database/expired-invitation-cleanup.sql
```

Never grant the owner role to a maintenance or scheduler login: preparation refuses an owner with members (see [owner transfer](owner-transfer.md)). Never run it as the application's runtime login, a superuser or a role that bypasses row security: each is refused.

The application can keep running. The lock lasts one short transaction. Invitation requests and the startup check queue behind it, including during the up to 5 seconds it waits for a busy table. If the table stays busy, the run fails without changes. Run it again later.

Output: `NOTICE:  Expired invitation cleanup v1 removed <n> invitation(s).` A nonzero exit means nothing changed.

## Scheduling

Schedule it yourself if you want it to repeat, for example daily from cron, a Kubernetes CronJob or your database platform's job runner, connecting as the owner login with its credentials kept in that scheduler's secret store. The scheduler then holds credentials that can change the schema, so restrict who can edit or trigger the job. Running more often than hourly gains nothing. Alert on a nonzero exit. A run that finds nothing removes nothing and is safe to repeat.

## When the policies change

The script accepts only `workspace-invitation-row-security v1`. After a new policy version, update its managed policy list and marker together with the installer. If the invitation lifetime changes, review the 24-hour grace in this file and the script.
