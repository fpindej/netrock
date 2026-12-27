using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MyProject.Application.Cryptography;
using MyProject.Application.Features.Assistant.Dtos;
using MyProject.Infrastructure.Features.Assistant.Services;
using Npgsql;
using NpgsqlTypes;

namespace MyProject.Infrastructure.Features.Assistant.Conversion;

/// <summary>
/// Offline move of single-tenant assistant history into the default workspace, after <c>workspace-cutover.sql</c>
/// committed and before any API serves the workspace. Not registered in DI and never run by the application: a
/// maintenance command opens a direct connection as the owner of the application tables and passes it here with the
/// history key.
/// <para>
/// Evidence before anything moves: one installation record with <c>Multiple = false</c>, exactly one platform receipt
/// written by the cutover for that workspace, the workspace still pending, no workspace receipt, no owner, suspended
/// or approved membership, the receipt's membership count, and no legacy conversation newer than the receipt. Every
/// history owner must still get the cutover's treatment: a verified non-operator has exactly its one membership, an
/// operator or unverified account has none. Anything else refuses the whole run.
/// </para>
/// <para>
/// Live conversations of members move to that membership. Each keeps its ID, slot, last change and turns, gets a new
/// row and content revision and is resealed with <see cref="AssistantHistoryCodec"/> for the workspace, membership,
/// account and conversation, then the legacy row and its turns are deleted in the same transaction. A conversation
/// that does not open, has a turn gap or an extra turn, or collides with a workspace row refuses the whole run.
/// Conversations of operators and unverified accounts stay in the legacy table and are reported. Expired ones are
/// neither opened nor moved.
/// </para>
/// <para>
/// Everything runs in one serializable transaction that takes every lock with NOWAIT and refuses other clients before
/// the changes and again just before COMMIT. Writes run under the production row security, bound with
/// transaction-local settings: <c>app.tenant_id</c> once, then <c>app.history_membership_id</c> per membership. A
/// review does every write and the post-check, then rolls back. Apply needs the fingerprint and mapping of a review
/// of the same state. Because moved rows leave the legacy table, a repeat finds nothing more to move and changes
/// nothing. The report and every refusal carry identifiers and counts only.
/// </para>
/// </summary>
internal sealed partial class LegacyAssistantHistoryConversion(ISecretEncryptionService historyEncryption)
{
    /// <summary>Version marker hashed into every fingerprint.</summary>
    internal const string Version = "legacy-assistant-history-conversion v1";

    /// <summary>The <c>source</c> the cutover writes into its receipt. Pinned against the artifact by the tests.</summary>
    internal const string CutoverSource = "workspace-cutover v2";

    private const string CutoverAction = "AdminCreateWorkspace";

    // Every directory scope the application binds. A value left on the connection would widen or narrow the policies.
    private static readonly string[] ScopeSettings =
    [
        "app.account_id", "app.tenant_id", "app.owner_offer", "app.platform_directory", "app.invitation_owner",
        "app.invitation", "app.history_membership_id", "app.support_grant", "app.directory_transaction"
    ];

    // The tables whose forced row security binds this run, and whose definitions must not change during it.
    private static readonly string[] SecuredTables =
    [
        """auth."Workspaces" """, """auth."WorkspaceMemberships" """, """auth."WorkspaceConversations" """,
        """auth."WorkspaceExchanges" """, """audit."WorkspaceAuditEvents" """
    ];

    // Every table the run locks apart from the legacy pair, which is resolved per connection.
    private static readonly string[] LockedTables =
    [
        """auth."WorkspaceConversations" """, """auth."WorkspaceExchanges" """, """auth."WorkspaceInstallation" """,
        """auth."Workspaces" """, """auth."WorkspaceMemberships" """, """auth."WorkspaceOwnerOffers" """,
        """auth."WorkspaceInvitations" """, """audit."WorkspaceAuditEvents" """, """auth."Users" """, """auth."Roles" """,
        """auth."UserRoles" """, """audit."AuditEvents" """
    ];

    private readonly AssistantHistoryCodec _codec = new(historyEncryption);

    private enum Disposition
    {
        Convert,
        Expired,
        Operator,
        Unverified
    }

    private sealed record Candidate(Guid Id, Guid AccountId, int Slot, DateTime UpdatedAt, int TurnCount, Guid Revision,
        string MetadataDigest, string TurnsDigest, bool Confirmed, bool Invited, bool IsOperator);

    private sealed record Planned(Candidate Row, Disposition Disposition, Guid MembershipId);

    private sealed record Membership(Guid Id, Guid AccountId, bool Owner, bool Suspended, bool Approved);

    private sealed record Moved(Planned Plan, Guid Revision, WorkspaceHistoryMetadata Metadata, byte[][] TurnDigests);

    private sealed record Evidence(Guid TenantId, Guid ReceiptId, DateTime ReceiptAt, int Members);

    /// <summary>
    /// Review or apply the conversion on <paramref name="owner"/>: an open connection with no transaction, logged in
    /// directly (no pooler) as the owner of the application tables, or after <c>SET ROLE</c> to it. The legacy tables
    /// are resolved in the connection's current schema. The connection is left open with no transaction.
    /// </summary>
    /// <param name="owner">The explicit offline owner connection.</param>
    /// <param name="request">Retention cutoff and, for apply, the reviewed decisions.</param>
    /// <param name="ct">Cancels before the commit. The commit itself is not cancellable.</param>
    /// <returns>The report. Database failures other than lock and serialization conflicts propagate.</returns>
    internal async Task<LegacyHistoryConversionReport> RunAsync(NpgsqlConnection owner,
        LegacyHistoryConversionRequest request, CancellationToken ct)
    {
        if (!IsValid(request))
        {
            return Refuse(LegacyHistoryConversionRefusal.InvalidRequest);
        }
        if (owner.State != ConnectionState.Open)
        {
            return Refuse(LegacyHistoryConversionRefusal.UnsafeConnection);
        }

        // Session checks run before the transaction, so its snapshot is taken only after every lock is held.
        var session = new Run(owner, null, request, ct);
        if (await CheckSessionAsync(session) is { } unsafeSession)
        {
            return Refuse(unsafeSession);
        }

        NpgsqlTransaction transaction;
        try
        {
            transaction = await owner.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        }
        catch (InvalidOperationException)
        {
            // Already inside a transaction the caller owns.
            return Refuse(LegacyHistoryConversionRefusal.UnsafeConnection);
        }

        await using (transaction)
        {
            try
            {
                var run = new Run(owner, transaction, request, ct) { Legacy = session.Legacy };
                var report = await ConvertAsync(run);
                if (report.Outcome == LegacyHistoryConversionOutcome.Applied)
                {
                    await transaction.CommitAsync(CancellationToken.None);
                }
                else
                {
                    await transaction.RollbackAsync(CancellationToken.None);
                }
                return report;
            }
            catch (PostgresException ex) when (Conflict(ex) is { } refusal)
            {
                // The transaction is aborted; disposing it rolls back. The server message can name keys, never content.
                return Refuse(refusal);
            }
        }
    }

    private async Task<LegacyHistoryConversionReport> ConvertAsync(Run run)
    {
        if (await LockAsync(run) is { } unsafeState)
        {
            return Refuse(unsafeState);
        }
        var security = await run.ScalarAsync<string>(RowSecuritySql) ?? string.Empty;
        if (await OtherClientsAsync(run))
        {
            return Refuse(LegacyHistoryConversionRefusal.OtherClients);
        }

        if (await ReadEvidenceAsync(run) is not { } evidence)
        {
            return Refuse(LegacyHistoryConversionRefusal.NotCutOver);
        }
        var partial = new LegacyHistoryConversionReport
        {
            Outcome = LegacyHistoryConversionOutcome.Refused,
            TenantId = evidence.TenantId,
            CutoverReceiptId = evidence.ReceiptId
        };

        await run.ExecuteAsync("SELECT pg_catalog.set_config('app.tenant_id', @tenant, true)",
            ("tenant", evidence.TenantId.ToString("D")));
        var memberships = await ReadMembershipsAsync(run, evidence.TenantId);
        if (!await UnchangedAsync(run, evidence, memberships))
        {
            return partial with { Refusal = LegacyHistoryConversionRefusal.ChangedAfterCutover };
        }

        var candidates = await ReadCandidatesAsync(run);
        if (candidates.Any(c => c.UpdatedAt > evidence.ReceiptAt))
        {
            return partial with
            {
                Refusal = LegacyHistoryConversionRefusal.ChangedAfterCutover,
                LegacyConversations = candidates.Count
            };
        }
        if (Plan(candidates, memberships, run.Request.RetentionCutoff) is not { } plan)
        {
            return partial with
            {
                Refusal = LegacyHistoryConversionRefusal.AccountStateChanged,
                LegacyConversations = candidates.Count
            };
        }

        var mappings = plan.Where(p => p.Disposition == Disposition.Convert)
            .Select(p => new LegacyHistoryMapping(p.Row.AccountId, p.MembershipId)).Distinct()
            .OrderBy(m => m.AccountId).ToList();
        var report = partial with
        {
            Fingerprint = Fingerprint(evidence, run.Request.RetentionCutoff, plan),
            Mappings = mappings,
            LegacyConversations = candidates.Count,
            Converted = plan.Count(p => p.Disposition == Disposition.Convert),
            ConvertedTurns = plan.Where(p => p.Disposition == Disposition.Convert).Sum(p => p.Row.TurnCount),
            Expired = plan.Count(p => p.Disposition == Disposition.Expired),
            Quarantined = plan.Where(p => p.Disposition is Disposition.Operator or Disposition.Unverified)
                .Select(p => new LegacyHistoryQuarantine(p.Row.Id, p.Row.AccountId, p.Disposition == Disposition.Operator
                    ? LegacyHistoryQuarantineReason.Operator : LegacyHistoryQuarantineReason.Unverified))
                .ToList()
        };
        if (!MatchesReview(run.Request, report))
        {
            return report with { Refusal = LegacyHistoryConversionRefusal.ReviewMismatch };
        }

        var converting = plan.Where(p => p.Disposition == Disposition.Convert).ToList();
        var (collisions, existing) = await CollisionsAsync(run, evidence.TenantId, converting);
        if (collisions.Count > 0)
        {
            return report with { Refusal = LegacyHistoryConversionRefusal.Collision, Problems = collisions };
        }

        var moved = new List<Moved>(converting.Count);
        var unreadable = new List<Guid>();
        foreach (var group in converting.GroupBy(p => p.MembershipId).OrderBy(g => g.Key))
        {
            await BindMembershipAsync(run, group.Key);
            foreach (var planned in group.OrderBy(p => p.Row.Id))
            {
                if (await MoveAsync(run, evidence.TenantId, planned) is { } done)
                {
                    moved.Add(done);
                }
                else
                {
                    unreadable.Add(planned.Row.Id);
                }
            }
        }
        if (unreadable.Count > 0)
        {
            return report with { Refusal = LegacyHistoryConversionRefusal.UnreadableHistory, Problems = unreadable };
        }

        if (!await RemoveLegacyAsync(run, moved)
            || !await VerifyAsync(run, evidence.TenantId, moved, existing)
            || await run.ScalarAsync<string>(RowSecuritySql) != security)
        {
            return report with { Refusal = LegacyHistoryConversionRefusal.PostCheckFailed };
        }
        if (await OtherClientsAsync(run))
        {
            return report with { Refusal = LegacyHistoryConversionRefusal.OtherClients };
        }

        return report with
        {
            Outcome = run.Request.Apply ? LegacyHistoryConversionOutcome.Applied : LegacyHistoryConversionOutcome.Reviewed,
            Refusal = null
        };
    }

    // Checks the session outside any transaction: role, leftover scopes, the legacy schema and table ownership.
    // Null when the session is safe.
    private static async Task<LegacyHistoryConversionRefusal?> CheckSessionAsync(Run run)
    {
        // The policies must bind this session, so neither a superuser nor a bypassing role may run it, and no
        // directory scope may be left on the connection.
        var bypass = await run.ScalarAsync<bool>("""
            SELECT r.rolsuper OR r.rolbypassrls FROM pg_catalog.pg_roles r WHERE r.rolname = current_user
            """);
        var scoped = await run.ScalarAsync<long>("""
            SELECT count(*) FROM pg_catalog.unnest(@names) n WHERE NULLIF(pg_catalog.current_setting(n, true), '') IS NOT NULL
            """, ("names", ScopeSettings));
        // The legacy tables live in the application's default schema, which is the connection's current schema.
        var schema = await run.ScalarAsync<string>("""
            SELECT pg_catalog.quote_ident(s) FROM pg_catalog.current_schema() s
            WHERE pg_catalog.to_regclass(pg_catalog.quote_ident(s) || '."AssistantConversations"') IS NOT NULL
              AND pg_catalog.to_regclass(pg_catalog.quote_ident(s) || '."AssistantExchanges"') IS NOT NULL
            """);
        if (bypass || scoped != 0 || schema is null)
        {
            return LegacyHistoryConversionRefusal.UnsafeConnection;
        }
        run.Legacy = schema;

        // Checked before locking, so a role without lock privileges is refused instead of failing, and again after.
        return await OwnsEveryTableAsync(run) ? null : LegacyHistoryConversionRefusal.UnsafeConnection;
    }

    // The first statements of the transaction: settings and every lock, before any query takes the serializable
    // snapshot, so no write committed before the locks can be missing from what the run reads. Then ownership and
    // forced row security again, under the locks. Null when the run may continue.
    private static async Task<LegacyHistoryConversionRefusal?> LockAsync(Run run)
    {
        // Everything below is qualified, so a temporary object can never shadow a table or function.
        await run.ExecuteAsync("""
            SET LOCAL search_path = pg_catalog, pg_temp;
            SET LOCAL lock_timeout = '5s';
            SET LOCAL TimeZone = 'UTC';
            SET LOCAL row_security = on
            """);
        // An offline run never queues behind a writer: a held lock means a client is still there.
        await run.ExecuteAsync($"""
            LOCK TABLE {run.Conversations}, {run.Exchanges}, auth."WorkspaceConversations", auth."WorkspaceExchanges"
                IN ACCESS EXCLUSIVE MODE NOWAIT;
            LOCK TABLE auth."WorkspaceInstallation", auth."Workspaces", auth."WorkspaceMemberships",
                auth."WorkspaceOwnerOffers", auth."WorkspaceInvitations", audit."WorkspaceAuditEvents"
                IN EXCLUSIVE MODE NOWAIT;
            LOCK TABLE auth."Users", auth."Roles", auth."UserRoles", audit."AuditEvents" IN SHARE MODE NOWAIT
            """);
        if (!await OwnsEveryTableAsync(run))
        {
            return LegacyHistoryConversionRefusal.UnsafeConnection;
        }

        var forced = await run.ScalarAsync<bool>("""
            SELECT bool_and(c.relrowsecurity AND c.relforcerowsecurity
                AND EXISTS (SELECT 1 FROM pg_catalog.pg_policy p WHERE p.polrelid = c.oid))
            FROM pg_catalog.pg_class c WHERE c.oid = ANY (@tables::pg_catalog.regclass[])
            """, ("tables", SecuredTables.Select(t => t.Trim()).ToArray()));
        return forced ? null : LegacyHistoryConversionRefusal.RowSecurityMissing;
    }

    // The effective role must own every table the run locks and writes, so no grant or policy of another role is in play.
    private static async Task<bool> OwnsEveryTableAsync(Run run) =>
        await run.ScalarAsync<long>("""
            SELECT count(*) FROM pg_catalog.unnest(@tables::pg_catalog.regclass[]) t
            JOIN pg_catalog.pg_class c ON c.oid = t
            WHERE c.relowner <> current_user::pg_catalog.regrole
            """, ("tables", LockedTables.Select(t => t.Trim()).Append(run.Conversations.Trim()).Append(run.Exchanges.Trim()).ToArray())) == 0;

    // Other clients of this database. Unidentified sessions fail closed, as in the cutover.
    private static async Task<bool> OtherClientsAsync(Run run)
    {
        await run.ExecuteAsync("SELECT pg_catalog.pg_stat_clear_snapshot()");
        return await run.ScalarAsync<long>("""
            SELECT count(*) FROM pg_catalog.pg_stat_activity
            WHERE datname = pg_catalog.current_database() AND pid <> pg_catalog.pg_backend_pid()
              AND leader_pid IS DISTINCT FROM pg_catalog.pg_backend_pid()
              AND (backend_type = 'client backend' OR backend_type IS NULL)
            """) != 0;
    }

    // The installation record and the one receipt the cutover wrote for it, with the cutover's own predicate.
    private static async Task<Evidence?> ReadEvidenceAsync(Run run)
    {
        var installations = await run.ReadAsync("""
            SELECT "DefaultWorkspaceId", "Multiple" FROM auth."WorkspaceInstallation"
            """, r => (Tenant: r.GetGuid(0), Multiple: r.GetBoolean(1)));
        if (installations is not [{ Multiple: false } installation])
        {
            return null;
        }

        var receipts = await run.ReadAsync("""
            SELECT "Id", "CreatedAt", "Metadata" ->> 'members' FROM audit."AuditEvents"
            WHERE "Action" = @action AND "UserId" IS NULL
              AND "Metadata" ->> 'source' = @source AND "Metadata" ->> 'tenantId' = @tenant
            """, r => (Id: r.GetGuid(0), At: r.GetFieldValue<DateTime>(1), Members: r.IsDBNull(2) ? null : r.GetString(2)),
            ("action", CutoverAction), ("source", CutoverSource), ("tenant", installation.Tenant.ToString("D")));
        return receipts is [var receipt] && int.TryParse(receipt.Members, out var members) && members >= 0
            ? new Evidence(installation.Tenant, receipt.Id, receipt.At, members)
            : null;
    }

    private static Task<List<Membership>> ReadMembershipsAsync(Run run, Guid tenantId) =>
        run.ReadAsync("""
            SELECT "Id", "UserId", "Owner", "Suspended", "OwnerApprovedAfterLockId" IS NOT NULL
            FROM auth."WorkspaceMemberships" WHERE "TenantId" = @tenant
            """, r => new Membership(r.GetGuid(0), r.GetGuid(1), r.GetBoolean(2), r.GetBoolean(3), r.GetBoolean(4)),
            ("tenant", tenantId));

    // The directory must still be exactly what the cutover wrote: no application has served the workspace. Enrolment,
    // invitations, removals and ownership all leave a workspace receipt or change these flags.
    private static async Task<bool> UnchangedAsync(Run run, Evidence evidence, List<Membership> memberships)
    {
        var status = await run.ScalarAsync<string>("""SELECT "Status" FROM auth."Workspaces" WHERE "Id" = @tenant""",
            ("tenant", evidence.TenantId));
        var receipts = await run.ScalarAsync<long>("""
            SELECT count(*) FROM audit."WorkspaceAuditEvents" WHERE "TenantId" = @tenant
            """, ("tenant", evidence.TenantId));
        return status == "Pending" && receipts == 0 && memberships.Count == evidence.Members
            && memberships.All(m => !m.Owner && !m.Suspended && !m.Approved);
    }

    // Lifecycle, owner state and content digests of every legacy conversation. No plaintext and no ciphertext leave
    // the database here.
    private static Task<List<Candidate>> ReadCandidatesAsync(Run run) =>
        run.ReadAsync($"""
            SELECT c."Id", c."UserId", c."Slot", c."UpdatedAt", c."TurnCount", c."Revision",
                pg_catalog.encode(pg_catalog.sha256(pg_catalog.convert_to(c."EncryptedMetadata", 'UTF8')), 'hex'),
                (SELECT pg_catalog.encode(pg_catalog.sha256(pg_catalog.convert_to(coalesce(
                     pg_catalog.string_agg(e."Sequence"::text || ':' || e."EncryptedTurn", E'\n' ORDER BY e."Sequence"), ''),
                     'UTF8')), 'hex')
                 FROM {run.Exchanges} e WHERE e."ConversationId" = c."Id"),
                u."EmailConfirmed", u."InvitedAt" IS NOT NULL,
                EXISTS (SELECT 1 FROM auth."UserRoles" ur JOIN auth."Roles" r ON r."Id" = ur."RoleId"
                        WHERE ur."UserId" = u."Id" AND r."Scope" = 'Platform' AND r."GrantsAllPermissions")
            FROM {run.Conversations} c JOIN auth."Users" u ON u."Id" = c."UserId"
            ORDER BY c."Id"
            """, r => new Candidate(r.GetGuid(0), r.GetGuid(1), r.GetInt32(2), r.GetFieldValue<DateTime>(3), r.GetInt32(4),
                r.GetGuid(5), r.GetString(6), r.GetString(7), r.GetBoolean(8), r.GetBoolean(9), r.GetBoolean(10)));

    // The cutover's account treatment, decided again from stored state, must agree with the memberships. Null when an
    // owner's treatment and membership disagree: never attach history to a membership the cutover did not create for
    // that account, and never drop a verified member's history silently.
    private static List<Planned>? Plan(List<Candidate> candidates, List<Membership> memberships, DateTime cutoff)
    {
        var byAccount = memberships.ToLookup(m => m.AccountId);
        var plan = new List<Planned>(candidates.Count);
        foreach (var row in candidates)
        {
            var held = byAccount[row.AccountId].ToList();
            var treatment = row.IsOperator ? Disposition.Operator
                : !row.Confirmed || row.Invited ? Disposition.Unverified
                : Disposition.Convert;
            var consistent = treatment == Disposition.Convert ? held.Count == 1 : held.Count == 0;
            if (!consistent)
            {
                return null;
            }

            plan.Add(row.UpdatedAt <= cutoff
                ? new Planned(row, Disposition.Expired, Guid.Empty)
                : new Planned(row, treatment, treatment == Disposition.Convert ? held[0].Id : Guid.Empty));
        }
        return plan;
    }

    // Binds the decisions to the evidence, the cutoff and every conversation's lifecycle, content digests and planned
    // destination. Random revisions and nonces written later are not part of it, so a review and an apply of the same
    // state agree.
    private static string Fingerprint(Evidence evidence, DateTime cutoff, List<Planned> plan)
    {
        var lines = new List<string>
        {
            Version,
            $"tenant {evidence.TenantId:D} receipt {evidence.ReceiptId:D} members {evidence.Members}",
            $"cutoff {cutoff:O}"
        };
        lines.AddRange(plan.Select(p =>
            $"conversation {p.Row.Id:D} account {p.Row.AccountId:D} slot {p.Row.Slot} updated {p.Row.UpdatedAt:O} " +
            $"turns {p.Row.TurnCount} revision {p.Row.Revision:D} metadata {p.Row.MetadataDigest} " +
            $"exchanges {p.Row.TurnsDigest} disposition {p.Disposition} membership {p.MembershipId:D}"));
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', lines))));
    }

    private static bool IsValid(LegacyHistoryConversionRequest request)
    {
        if (request.RetentionCutoff.Kind != DateTimeKind.Utc
            || (request.ReviewedFingerprint is { } fingerprint && !FingerprintPattern().IsMatch(fingerprint))
            || (request.ReviewedMappings is { } mappings
                && (mappings.Any(m => m.AccountId == Guid.Empty || m.MembershipId == Guid.Empty)
                    || mappings.Select(m => m.AccountId).Distinct().Count() != mappings.Count
                    || mappings.Select(m => m.MembershipId).Distinct().Count() != mappings.Count)))
        {
            return false;
        }
        return !request.Apply || (request.ReviewedFingerprint is not null && request.ReviewedMappings is not null);
    }

    // Any reviewed value given must equal the current one, also in a review, so a stale decision never passes silently.
    private static bool MatchesReview(LegacyHistoryConversionRequest request, LegacyHistoryConversionReport report) =>
        (request.ReviewedFingerprint is null || request.ReviewedFingerprint == report.Fingerprint)
        && (request.ReviewedMappings is null
            || request.ReviewedMappings.OrderBy(m => m.AccountId).SequenceEqual(report.Mappings));

    // A target membership's existing rows, such as those an earlier run moved, must leave every moved ID and slot
    // free. Rows of other memberships are hidden by row security; the primary key still refuses a cross-membership ID
    // collision on insert. Also returns how many rows each target membership already holds.
    private static async Task<(List<Guid> Collisions, Dictionary<Guid, int> Existing)> CollisionsAsync(Run run,
        Guid tenantId, List<Planned> converting)
    {
        var collisions = new List<Guid>();
        var counts = new Dictionary<Guid, int>();
        foreach (var group in converting.GroupBy(p => p.MembershipId).OrderBy(g => g.Key))
        {
            await BindMembershipAsync(run, group.Key);
            var existing = await run.ReadAsync("""
                SELECT "Id", "Slot" FROM auth."WorkspaceConversations" WHERE "TenantId" = @tenant AND "MembershipId" = @membership
                """, r => (Id: r.GetGuid(0), Slot: r.GetInt32(1)), ("tenant", tenantId), ("membership", group.Key));
            counts[group.Key] = existing.Count;
            collisions.AddRange(group.Where(p => existing.Any(e => e.Id == p.Row.Id || e.Slot == p.Row.Slot))
                .Select(p => p.Row.Id));
        }
        collisions.Sort();
        return (collisions, counts);
    }

    // Rebinds the history scope to one membership. Transaction-local, like every application binding.
    private static async Task BindMembershipAsync(Run run, Guid membershipId)
    {
        var value = membershipId.ToString("D");
        var bound = await run.ScalarAsync<string>(
            "SELECT pg_catalog.set_config('app.history_membership_id', @membership, true)", ("membership", value));
        if (bound != value)
        {
            throw new InvalidOperationException("The history scope could not be bound.");
        }
    }

    // Opens one legacy conversation with the legacy rules, reseals it for its membership, checks the new ciphertexts
    // open to the same values and inserts them. Null when anything does not open or the turns are not exactly 1 to n.
    private async Task<Moved?> MoveAsync(Run run, Guid tenantId, Planned planned)
    {
        var row = planned.Row;
        var metadataText = await run.ScalarAsync<string>($"""
            SELECT "EncryptedMetadata" FROM {run.Conversations} WHERE "Id" = @id
            """, ("id", row.Id));
        var legacy = metadataText is null ? null
            : _codec.OpenLegacy<AssistantHistoryLegacyMetadata>(row.AccountId, row.Id, 0, metadataText);
        if (legacy is null || (legacy.Content is { } content && content.TurnCount != row.TurnCount)
            || (legacy.Target is null) != (row.TurnCount == 0))
        {
            return null;
        }

        var exchanges = await run.ReadAsync($"""
            SELECT "Sequence", "EncryptedTurn" FROM {run.Exchanges} WHERE "ConversationId" = @id ORDER BY "Sequence"
            """, r => (Sequence: r.GetInt32(0), Turn: r.GetString(1)), ("id", row.Id));
        if (exchanges.Count != row.TurnCount || exchanges.Where((e, i) => e.Sequence != i + 1).Any())
        {
            return null;
        }
        var turns = new List<AssistantHistoryTurn>(exchanges.Count);
        foreach (var exchange in exchanges)
        {
            if (_codec.OpenLegacy<AssistantHistoryTurn>(row.AccountId, row.Id, exchange.Sequence, exchange.Turn) is not { } turn)
            {
                return null;
            }
            turns.Add(turn);
        }

        var binding = new WorkspaceHistoryBinding(tenantId, planned.MembershipId, row.AccountId, row.Id);
        var revision = Guid.NewGuid();
        var metadata = new WorkspaceHistoryMetadata(legacy.Title, legacy.Target, Guid.NewGuid(), row.TurnCount);
        var sealedMetadata = _codec.SealWorkspaceMetadata(binding, revision, metadata);
        if (_codec.OpenWorkspaceMetadata(binding, revision, sealedMetadata) != metadata)
        {
            return null;
        }
        await run.ExecuteAsync("""
            INSERT INTO auth."WorkspaceConversations"
                ("TenantId", "Id", "MembershipId", "Slot", "EncryptedMetadata", "UpdatedAt", "TurnCount", "Revision")
            VALUES (@tenant, @id, @membership, @slot, @metadata, @updated, @turns, @revision)
            """, ("tenant", tenantId), ("id", row.Id), ("membership", planned.MembershipId), ("slot", row.Slot),
            ("metadata", sealedMetadata), ("updated", row.UpdatedAt), ("turns", row.TurnCount), ("revision", revision));

        var digests = new byte[turns.Count][];
        for (var i = 0; i < turns.Count; i++)
        {
            var sequence = i + 1;
            var sealedTurn = _codec.SealWorkspaceTurn(binding, sequence, turns[i]);
            if (_codec.OpenWorkspaceTurn<AssistantHistoryTurn>(binding, sequence, sealedTurn) != turns[i])
            {
                return null;
            }
            digests[i] = Digest(turns[i]);
            await run.ExecuteAsync("""
                INSERT INTO auth."WorkspaceExchanges" ("TenantId", "MembershipId", "ConversationId", "Sequence", "EncryptedTurn")
                VALUES (@tenant, @membership, @id, @sequence, @turn)
                """, ("tenant", tenantId), ("membership", planned.MembershipId), ("id", row.Id), ("sequence", sequence),
                ("turn", sealedTurn));
        }
        return new Moved(planned, revision, metadata, digests);
    }

    // Moved conversations leave the legacy table, with their turns through the cascading foreign key.
    private static async Task<bool> RemoveLegacyAsync(Run run, List<Moved> moved)
    {
        var ids = moved.Select(m => m.Plan.Row.Id).ToArray();
        var removed = await run.ExecuteAsync($"""DELETE FROM {run.Conversations} WHERE "Id" = ANY (@ids)""", ("ids", ids));
        var left = await run.ScalarAsync<long>($"""
            SELECT count(*) FROM {run.Exchanges} WHERE "ConversationId" = ANY (@ids)
            """, ("ids", ids));
        return removed == ids.Length && left == 0;
    }

    // Reads every moved conversation back under its own membership scope and opens it as the workspace history would.
    // The membership must hold exactly its earlier rows plus the moved ones.
    private async Task<bool> VerifyAsync(Run run, Guid tenantId, List<Moved> moved, Dictionary<Guid, int> existing)
    {
        foreach (var group in moved.GroupBy(m => m.Plan.MembershipId).OrderBy(g => g.Key))
        {
            await BindMembershipAsync(run, group.Key);
            var expected = group.ToDictionary(m => m.Plan.Row.Id);
            var rows = await run.ReadAsync("""
                SELECT "Id", "Slot", "UpdatedAt", "TurnCount", "Revision", "EncryptedMetadata"
                FROM auth."WorkspaceConversations" WHERE "TenantId" = @tenant AND "MembershipId" = @membership
                """, r => (Id: r.GetGuid(0), Slot: r.GetInt32(1), Updated: r.GetFieldValue<DateTime>(2), Turns: r.GetInt32(3),
                    Revision: r.GetGuid(4), Metadata: r.GetString(5)),
                ("tenant", tenantId), ("membership", group.Key));
            if (rows.Count != existing[group.Key] + expected.Count
                || expected.Keys.Any(id => rows.All(r => r.Id != id)))
            {
                return false;
            }

            foreach (var row in rows)
            {
                if (!expected.TryGetValue(row.Id, out var item))
                {
                    continue;
                }
                var source = item.Plan.Row;
                var binding = new WorkspaceHistoryBinding(tenantId, group.Key, source.AccountId, row.Id);
                if (row.Slot != source.Slot || row.Updated != source.UpdatedAt || row.Turns != source.TurnCount
                    || row.Revision != item.Revision
                    || _codec.OpenWorkspaceMetadata(binding, row.Revision, row.Metadata) != item.Metadata)
                {
                    return false;
                }

                var turns = await run.ReadAsync("""
                    SELECT "Sequence", "EncryptedTurn" FROM auth."WorkspaceExchanges"
                    WHERE "TenantId" = @tenant AND "MembershipId" = @membership AND "ConversationId" = @id
                    ORDER BY "Sequence"
                    """, r => (Sequence: r.GetInt32(0), Turn: r.GetString(1)),
                    ("tenant", tenantId), ("membership", group.Key), ("id", row.Id));
                if (turns.Count != item.TurnDigests.Length)
                {
                    return false;
                }
                for (var i = 0; i < turns.Count; i++)
                {
                    if (turns[i].Sequence != i + 1
                        || _codec.OpenWorkspaceTurn<AssistantHistoryTurn>(binding, i + 1, turns[i].Turn) is not { } turn
                        || !Digest(turn).AsSpan().SequenceEqual(item.TurnDigests[i]))
                    {
                        return false;
                    }
                }
            }
        }
        return true;
    }

    private static byte[] Digest(AssistantHistoryTurn turn) => SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(turn));

    // Flags and every policy of the secured tables, compared at the start and just before COMMIT.
    private const string RowSecuritySql = """
        SELECT pg_catalog.string_agg(x, E'\n' ORDER BY x) FROM (
            SELECT pg_catalog.format('table %s rls=%s force=%s', c.oid::pg_catalog.regclass, c.relrowsecurity,
                c.relforcerowsecurity) AS x
            FROM pg_catalog.pg_class c
            WHERE c.oid IN ('auth."Workspaces"'::pg_catalog.regclass, 'auth."WorkspaceMemberships"'::pg_catalog.regclass,
                'auth."WorkspaceConversations"'::pg_catalog.regclass, 'auth."WorkspaceExchanges"'::pg_catalog.regclass,
                'audit."WorkspaceAuditEvents"'::pg_catalog.regclass)
            UNION ALL
            SELECT pg_catalog.format('policy %s %s cmd=%s permissive=%s roles=%s using=%s check=%s marker=%s',
                p.polrelid::pg_catalog.regclass, p.polname, p.polcmd, p.polpermissive, p.polroles::text,
                pg_catalog.pg_get_expr(p.polqual, p.polrelid), pg_catalog.pg_get_expr(p.polwithcheck, p.polrelid),
                pg_catalog.obj_description(p.oid, 'pg_policy'))
            FROM pg_catalog.pg_policy p
            WHERE p.polrelid IN ('auth."Workspaces"'::pg_catalog.regclass, 'auth."WorkspaceMemberships"'::pg_catalog.regclass,
                'auth."WorkspaceConversations"'::pg_catalog.regclass, 'auth."WorkspaceExchanges"'::pg_catalog.regclass,
                'audit."WorkspaceAuditEvents"'::pg_catalog.regclass)) s
        """;

    private static LegacyHistoryConversionRefusal? Conflict(PostgresException ex) => ex.SqlState switch
    {
        PostgresErrorCodes.LockNotAvailable or PostgresErrorCodes.SerializationFailure
            or PostgresErrorCodes.DeadlockDetected => LegacyHistoryConversionRefusal.Busy,
        PostgresErrorCodes.UniqueViolation => LegacyHistoryConversionRefusal.Collision,
        _ => null
    };

    private static LegacyHistoryConversionReport Refuse(LegacyHistoryConversionRefusal refusal) =>
        new() { Outcome = LegacyHistoryConversionOutcome.Refused, Refusal = refusal };

    [GeneratedRegex("^[0-9a-f]{64}$")]
    private static partial Regex FingerprintPattern();

    /// <summary>One run's connection, transaction (none for the session checks) and resolved legacy table names.</summary>
    private sealed class Run(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        LegacyHistoryConversionRequest request, CancellationToken ct)
    {
        internal LegacyHistoryConversionRequest Request { get; } = request;

        /// <summary>Quoted default schema of the legacy tables, read from the catalog.</summary>
        internal string Legacy { get; set; } = string.Empty;

        internal string Conversations => $"""{Legacy}."AssistantConversations" """;

        internal string Exchanges => $"""{Legacy}."AssistantExchanges" """;

        internal async Task<int> ExecuteAsync(string sql, params (string Name, object Value)[] parameters)
        {
            await using var command = Command(sql, parameters);
            return await command.ExecuteNonQueryAsync(ct);
        }

        internal async Task<T?> ScalarAsync<T>(string sql, params (string Name, object Value)[] parameters)
        {
            await using var command = Command(sql, parameters);
            return await command.ExecuteScalarAsync(ct) is T value ? value : default;
        }

        internal async Task<List<T>> ReadAsync<T>(string sql, Func<NpgsqlDataReader, T> map,
            params (string Name, object Value)[] parameters)
        {
            await using var command = Command(sql, parameters);
            await using var reader = await command.ExecuteReaderAsync(ct);
            var rows = new List<T>();
            while (await reader.ReadAsync(ct))
            {
                rows.Add(map(reader));
            }
            return rows;
        }

        private NpgsqlCommand Command(string sql, (string Name, object Value)[] parameters)
        {
            var command = new NpgsqlCommand(sql, connection, transaction);
            foreach (var (name, value) in parameters)
            {
                command.Parameters.Add(value switch
                {
                    string[] texts => new NpgsqlParameter(name, NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = texts },
                    Guid[] ids => new NpgsqlParameter(name, NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = ids },
                    _ => new NpgsqlParameter(name, value)
                });
            }
            return command;
        }
    }
}
