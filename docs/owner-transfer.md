# Owner transfer from postgres

Use this procedure for a v2.6.3 deployment where `postgres` owns the application database, schemas, tables and Hangfire storage. [Database preparation](before-you-ship.md#database-preparation) requires a dedicated owner and a restricted runtime login. The [transfer script](../src/backend/database/owner-transfer.sql) moves ownership before the first preparation run. Ownership gives the new role control of the transferred objects. Preparation handles migrations and runtime grants separately.

## Before you start

- Stop every API and worker instance, scheduled job and other client of the application database. That includes every replica of the API, autoscaled instances, cron tasks and admin tools. The script refuses while another client is connected to the database. Without `pg_read_all_stats` hidden sessions count as clients.
- Connect directly to the primary as a superuser, to the application database itself. Do not go through a connection pooler such as PgBouncer, and do not connect to a standby. The script refuses on a standby. Physical standbys receive the change through replication. If the database publishes or subscribes through logical replication, pause it and review the subscription owners first. That case has not been rehearsed.
- Take a backup with `pg_dump -Fc` and verify that it restores to an isolated instance. Keep it until the upgraded application has run successfully.
- Rehearse the whole upgrade on a restored copy first. The rehearsal uses PostgreSQL 18.

## Provision the roles

Create both logins explicitly in a separate superuser session. Set each password with `\password` so it is never in a command line, shell history or server log. Store the passwords in your deployment secret store. Add `pg_hba.conf` entries for both logins if your server needs them.

```sql
CREATE ROLE app_owner LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS;
CREATE ROLE app_runtime LOGIN NOINHERIT NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS;
\password app_owner
\password app_runtime
```

Choose your own names. Never grant either role membership in `postgres` or in each other. The runtime role must own nothing. Preparation checks its effective privileges. The transfer script checks login attributes and role separation. The database must already contain `auth."Users"` and `public."__EFMigrationsHistory"`.

## Steps

Set `PGDATABASE` to the application database name and use your maintenance connection settings. Check the host and database before each run. These instructions assume a dedicated application database.

1. Review the dry run. It runs every change in one transaction, verifies the result, prints the plan and the statements that undo it, and rolls back.

    ```bash
    psql -X -q -v ON_ERROR_STOP=1 -d "$PGDATABASE" -v database="$PGDATABASE" -v owner=app_owner -v runtime=app_runtime \
        -f src/backend/database/owner-transfer.sql
    ```

    `database` must name the database you are connected to. Check that the plan lists the database, the `auth`, `audit` and `hangfire` schemas with their tables, views and standalone sequences, the template's `public` tables (`"__EFMigrationsHistory"` and the six `"Assistant*"` tables), and nothing else.

2. Apply with the same arguments plus `-v apply=on`. Save the printed undo statements (the lines starting with `ALTER`) to a private file. They only cover this transfer.

    ```bash
    psql -X -q -v ON_ERROR_STOP=1 -d "$PGDATABASE" -v database="$PGDATABASE" -v owner=app_owner -v runtime=app_runtime -v apply=on \
        -f src/backend/database/owner-transfer.sql
    ```

3. Run the dry run again. It must list no changes.
4. Run [database preparation](before-you-ship.md#database-preparation) as `app_owner` with `DatabasePreparation__RuntimeRole=app_runtime` and your `JobScheduling__Enabled` setting. It migrates, installs job storage and row security and grants the runtime login. A failure keeps the application offline. Inspect its output before retrying.
5. Remove the `postgres` connection string from every API and worker environment. Configure the `app_runtime` connection in `ConnectionStrings__Database`. Keep the app offline until [lock reconciliation](legacy-lock-reconciliation.md) and the remaining upgrade checks pass. Keep the owner connection only in the preparation task.

## Derived projects

The default scope is the schemas `auth`, `audit` and `hangfire`, plus the template's `public` tables where they exist. If your project added a schema, list all of them with `-v schemas=auth,audit,hangfire,billing`. `public` is never accepted there. The `public` schema can hold objects that are not yours. List your tables in `public` or elsewhere with `-v 'tables=public."Orders",public."Invoices"'`. A table you miss stays with `postgres`. Preparation then refuses and names it. Run the transfer again with the table added.

## What it changes

Only objects owned by `postgres` (or `-v previous_owner=<role>`) in scope change owner:

- the current database, so the owner can create schemas and owns `public` through `pg_database_owner`;
- the listed schemas that exist;
- every table, partition, view, materialized view and standalone sequence in them, the template's `public` tables and the listed tables. Indexes, identity and serial sequences, constraints, triggers and policies move with their table. Existing grants stay in place, with the new owner as grantor.

On a fresh PostgreSQL 18 cluster the new database owner controls the `public` schema through `pg_database_owner`. Unlisted tables there keep their original owners. Preparation requires this because the template keeps tables in `public`. On a cluster upgraded from PostgreSQL 14 or earlier, `public` can belong to `postgres` directly. Preparation then refuses. Review what `public` holds and who can create objects in it before you change its owner by hand. That case has not been rehearsed.

It never uses `REASSIGN OWNED`, never creates, alters or grants roles, never changes another database, the `public` schema itself or objects outside the scope, and never grants data access.

## What it rejects

Everything runs in one transaction. Any failure rolls back everything and exits non-zero with a message.

| Rejected | Why |
|---|---|
| `database` missing or naming a different database | Guards against running in the wrong database |
| `apply` other than `on` or `off` | Invalid input |
| A standby, a session that is not a superuser, or one using `SET ROLE` | Preconditions |
| A missing owner or runtime role, a superuser or non-login role, two roles the same, or an owner that is a member of the previous owner | Provision the roles first |
| Another connected client | Stop every instance first |
| `public` or a system schema in `schemas`, an unknown or unqualified table | Invalid scope |
| The database or an object in scope owned by a third role | Unexpected state. Review it before changing anything |
| A function, type, operator, extension, foreign table or other object in a scoped schema that the script does not move | Unexpected state. Review it before changing anything |

A post-check after the changes also fails the run if anything in scope still belongs to the previous owner.

## Rollback

- **Before preparation runs:** apply the saved undo statements as a superuser in one transaction (`psql -X -1 -v ON_ERROR_STOP=1 -f undo.sql`) and restart the old version with its old connection string.
- **After preparation has run:** migrations, job storage, policies and grants may already be committed. Restore the pre-transfer backup instead. Restore it to a new database first, verify it, then switch the old version to it. A restore as a superuser brings back the original `postgres` ownership. Do not use the undo statements after preparation. New objects would remain owned by the new owner.

Do not drop the new roles while they own objects or hold grants. Review with the restored database in place first.

## Verification

While `.claude/skills/init-verify/` exists (template repository only), `.claude/skills/init-verify/scripts/owner-transfer-verify.sh` rehearses this in a disposable PostgreSQL 18 container with no network. It initializes v2.6.3 and the candidate, loads the populated upgrade fixture and the release's Hangfire schema as `postgres`, and adds unrelated `postgres` objects in the same database and in a second database. It checks that preparation refuses the untransferred database and every rejection above except the standby and `SET ROLE` checks, foreign tables and the object kinds other than functions, enums and composite types. It also covers an explicitly listed `public` table, the dry run, apply with the exact expected ownership and unchanged data, a clean repeat, the undo statements, preparation twice as the new owner followed by the runtime directory and audit checks, and a restore of the pre-transfer backup. It does not start the API as the runtime login, and the Hangfire tables come from the candidate's installer with the same pinned package version, not from a v2.6.3 startup.
