using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using MyProject.Infrastructure.Tenancy.Directory;

namespace MyProject.Infrastructure.Tenancy.Audit;

/// <summary>
/// Maps workspace receipts in the <c>audit</c> schema, apart from the global audit log and the auth directory. The
/// tenant leads the key, and a workspace with receipts cannot be deleted. Row security and the append-only grants
/// come from <c>src/backend/database/workspace-audit-row-security.sql</c> and owner preparation.
/// </summary>
internal sealed class WorkspaceAuditEventConfiguration : IEntityTypeConfiguration<WorkspaceAuditEvent>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<WorkspaceAuditEvent> builder)
    {
        builder.ToTable("WorkspaceAuditEvents", "audit", table =>
        {
            table.HasCheckConstraint("CK_WorkspaceAuditEvent_Id",
                """("Id" <> '00000000-0000-0000-0000-000000000000')""");
            table.HasCheckConstraint("CK_WorkspaceAuditEvent_Actor",
                """("ActorMembershipId" <> '00000000-0000-0000-0000-000000000000')""");
            table.HasCheckConstraint("CK_WorkspaceAuditEvent_Action",
                """("Action" COLLATE "C" ~ '^[a-z][a-z0-9_]*(\.[a-z][a-z0-9_]*)+$')""");
        });
        builder.HasKey(x => new { x.TenantId, x.Id });
        builder.Property(x => x.Id).ValueGeneratedNever();
        builder.Property(x => x.Action).HasMaxLength(WorkspaceAuditExtensions.MaxActionLength);
        builder.HasOne<Workspace>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
    }
}
