using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using MyProject.Infrastructure.Features.Audit.Models;
using MyProject.Infrastructure.Tenancy.Directory;

namespace MyProject.Infrastructure.Tenancy.Support;

/// <summary>
/// Maps support grants as a platform table with a one-way close policy. The grant shares its identifier with its start
/// audit event under a restrictive foreign key. The operator and session have no foreign keys on purpose: a cascade
/// would delete live grants without an audit event, and a restriction would block account deletion. A deleted
/// account or session can never pass the per-request session check, so its grant is unusable until it expires.
/// </summary>
internal sealed class WorkspaceSupportGrantConfiguration : IEntityTypeConfiguration<WorkspaceSupportGrant>
{
    /// <summary>The partial unique index that keeps one open grant per operator.</summary>
    internal const string OpenPerOperatorIndex = "IX_WorkspaceSupportGrants_OpenOperator";

    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<WorkspaceSupportGrant> builder)
    {
        builder.ToTable("WorkspaceSupportGrants", "auth", table =>
        {
            table.HasCheckConstraint("CK_WorkspaceSupportGrant_Id", """("Id" <> '00000000-0000-0000-0000-000000000000')""");
            table.HasCheckConstraint("CK_WorkspaceSupportGrant_Reason",
                """("Reason" IN ('SupportRequest', 'OwnerRecovery', 'SecurityIncident', 'LifecycleReview'))""");
            // A hard lifetime the application cannot extend or shorten.
            table.HasCheckConstraint("CK_WorkspaceSupportGrant_Lifetime",
                """("ExpiresAt" = "StartedAt" + interval '15 minutes')""");
            table.HasCheckConstraint("CK_WorkspaceSupportGrant_End", """
                ("EndedAt" IS NULL AND "EndReason" IS NULL AND "EndedByUserId" IS NULL)
                OR ("EndedAt" IS NOT NULL AND "EndedAt" >= "StartedAt"
                    AND "EndReason" IN ('Exited', 'Revoked', 'Expired')
                    AND ("EndReason" = 'Expired' OR "EndedByUserId" IS NOT NULL))
                """);
        });
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).ValueGeneratedNever();
        builder.Property(x => x.Reason).HasConversion<string>().HasMaxLength(32)
            .HasComment("Fixed reason: SupportRequest, OwnerRecovery, SecurityIncident or LifecycleReview.");
        builder.Property(x => x.EndReason).HasConversion<string>().HasMaxLength(16)
            .HasComment("How the grant ended: Exited, Revoked or Expired. Null while open.");
        builder.HasIndex(x => x.OperatorUserId).IsUnique().HasFilter("""("EndedAt" IS NULL)""")
            .HasDatabaseName(OpenPerOperatorIndex);
        builder.HasIndex(x => x.ExpiresAt).HasFilter("""("EndedAt" IS NULL)""");
        builder.HasIndex(x => x.TenantId);
        builder.HasOne<AuditEvent>().WithOne().HasForeignKey<WorkspaceSupportGrant>(x => x.Id)
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Workspace>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
    }
}
