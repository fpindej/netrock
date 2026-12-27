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

    /// <summary>The check that ties each end reason to its closer and to the deadline.</summary>
    internal const string EndCheck = "CK_WorkspaceSupportGrant_End";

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
            // An expiry names no closer and happens at or after the deadline. An exit or revocation names the account
            // that ended the grant and happens before the deadline. Every comparand is non-null here, so no branch can
            // pass the check by evaluating to null.
            table.HasCheckConstraint(EndCheck, """
                ("EndedAt" IS NULL AND "EndReason" IS NULL AND "EndedByUserId" IS NULL)
                OR ("EndedAt" IS NOT NULL AND "EndReason" IS NOT NULL AND "EndedAt" >= "StartedAt"
                    AND (("EndReason" = 'Expired' AND "EndedByUserId" IS NULL AND "EndedAt" >= "ExpiresAt")
                        OR ("EndReason"::text IN ('Exited', 'Revoked') AND "EndedByUserId" IS NOT NULL
                            AND "EndedAt" < "ExpiresAt")))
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
