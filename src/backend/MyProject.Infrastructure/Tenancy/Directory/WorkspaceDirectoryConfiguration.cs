using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore;
using MyProject.Application.Tenancy;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Features.Audit.Models;
using MyProject.Infrastructure.Tenancy.Audit;

namespace MyProject.Infrastructure.Tenancy.Directory;

/// <summary>
/// Maps the workspace directory outside Identity's global role namespace. Composite keys keep
/// the tenant in both the foreign keys and the predicates EF generates for tracked mutations.
/// Membership removal deletes grants permanently. Row concurrency tokens protect individual
/// changes only. Preserving the last active owner also requires an exclusive workspace lock.
/// </summary>
internal sealed class WorkspaceDirectoryConfiguration :
    IEntityTypeConfiguration<WorkspaceInstallation>,
    IEntityTypeConfiguration<Workspace>,
    IEntityTypeConfiguration<WorkspaceMembership>,
    IEntityTypeConfiguration<WorkspaceOwnerOffer>,
    IEntityTypeConfiguration<WorkspaceRole>,
    IEntityTypeConfiguration<WorkspaceRoleAssignment>,
    IEntityTypeConfiguration<WorkspaceRolePermission>
{
    private const string NonEmptyId = """("Id" <> '00000000-0000-0000-0000-000000000000')""";
    private const string PlatformAuditId = "PlatformAuditId";
    private const string WorkspaceAuditId = "WorkspaceAuditId";

    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<WorkspaceInstallation> builder)
    {
        builder.ToTable("WorkspaceInstallation", "auth", table =>
            table.HasCheckConstraint("CK_WorkspaceInstallation_Singleton", "\"Singleton\""));
        builder.HasKey(x => x.Singleton);
        builder.Property(x => x.Singleton).ValueGeneratedNever();
        builder.HasOne<Workspace>().WithMany().HasForeignKey(x => x.DefaultWorkspaceId).OnDelete(DeleteBehavior.Restrict);
    }

    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<Workspace> builder)
    {
        builder.ToTable("Workspaces", "auth", table =>
        {
            table.HasCheckConstraint("CK_Workspace_Id", NonEmptyId);
            table.HasCheckConstraint("CK_Workspace_Name", """btrim("Name") <> ''""");
            table.HasCheckConstraint("CK_Workspace_Status", """("Status" IN ('Pending', 'Active', 'Suspended'))""");
        });
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).ValueGeneratedNever();
        builder.Property(x => x.Name).HasMaxLength(WorkspaceName.MaxLength);
        builder.Property(x => x.Status).HasConversion<string>().HasMaxLength(16)
            .HasComment("Workspace lifecycle: Pending, Active or Suspended.").IsConcurrencyToken();
    }

    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<WorkspaceOwnerOffer> builder)
    {
        builder.ToTable("WorkspaceOwnerOffers", "auth", table =>
        {
            table.HasCheckConstraint("CK_WorkspaceOwnerOffer_Id", NonEmptyId);
            table.HasCheckConstraint("CK_WorkspaceOwnerOffer_Kind", """("Kind" IN ('FirstOwner', 'Recovery', 'Transfer'))""");
            table.HasCheckConstraint("CK_WorkspaceOwnerOffer_Name", """btrim("WorkspaceName") <> ''""");
            // A transfer names two distinct memberships. A platform nomination names none.
            table.HasCheckConstraint("CK_WorkspaceOwnerOffer_Transfer", """
                ("Kind" = 'Transfer' AND "NominatingMembershipId" IS NOT NULL AND "RecipientMembershipId" IS NOT NULL
                    AND "NominatingMembershipId" <> "RecipientMembershipId")
                OR ("Kind" <> 'Transfer' AND "NominatingMembershipId" IS NULL AND "RecipientMembershipId" IS NULL
                    AND "NominatorRevocationId" IS NULL)
                """);
        });
        builder.HasKey(x => new { x.TenantId, x.Id });
        builder.HasIndex(x => x.TenantId).IsUnique();
        builder.HasIndex(x => x.Id).IsUnique();
        builder.HasIndex(x => new { x.UserId, x.ExpiresAt });
        builder.Property(x => x.WorkspaceName).HasMaxLength(WorkspaceName.MaxLength);
        builder.Property(x => x.Kind).HasConversion<string>().HasMaxLength(16);
        builder.HasOne<Workspace>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        // Each offer shares its identifier with its permanent decision record: a platform nomination with a global
        // audit event, an owner transfer with a workspace receipt, so no workspace decision enters the platform log.
        // Stored generated columns select the one key that applies, and a null key is never checked.
        builder.Property<Guid?>(PlatformAuditId)
            .HasComputedColumnSql("""CASE WHEN "Kind" <> 'Transfer' THEN "Id" END""", stored: true);
        builder.Property<Guid?>(WorkspaceAuditId)
            .HasComputedColumnSql("""CASE WHEN "Kind" = 'Transfer' THEN "Id" END""", stored: true);
        builder.HasOne<AuditEvent>().WithMany().HasForeignKey(PlatformAuditId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<WorkspaceAuditEvent>().WithMany()
            .HasForeignKey(nameof(WorkspaceOwnerOffer.TenantId), WorkspaceAuditId).OnDelete(DeleteBehavior.Restrict);
        // Removing either membership of a transfer removes the offer with it, including under row security.
        builder.HasOne<WorkspaceMembership>().WithMany()
            .HasForeignKey(x => new { x.TenantId, x.NominatingMembershipId }).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<WorkspaceMembership>().WithMany()
            .HasForeignKey(x => new { x.TenantId, x.RecipientMembershipId }).OnDelete(DeleteBehavior.Cascade);
    }

    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<WorkspaceMembership> builder)
    {
        builder.ToTable("WorkspaceMemberships", "auth", table =>
        {
            table.HasCheckConstraint("CK_WorkspaceMembership_Id", NonEmptyId);
            table.HasCheckConstraint("CK_WorkspaceMembership_Approval",
                """("OwnerApprovedAfterLockId" IS NULL OR "Owner")""");
        });
        builder.HasKey(x => new { x.TenantId, x.Id });
        builder.HasIndex(x => new { x.UserId, x.TenantId }).IsUnique();
        builder.HasIndex(x => x.TenantId).HasFilter(""" "Owner" AND NOT "Suspended" """);
        builder.Property(x => x.OwnerApprovedAfterLockId).IsConcurrencyToken();
        builder.Property(x => x.IsOwner).HasColumnName("Owner").IsConcurrencyToken();
        builder.Property(x => x.IsSuspended).HasColumnName("Suspended").IsConcurrencyToken();
        builder.Property(x => x.SuspendedByDelegate).HasDefaultValue(false);
        builder.HasOne<Workspace>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        // An account deletion must first pass the ownership guard and explicitly remove its memberships.
        builder.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Restrict);
    }

    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<WorkspaceRole> builder)
    {
        builder.ToTable("WorkspaceRoles", "auth", table =>
        {
            table.HasCheckConstraint("CK_WorkspaceRole_Id", NonEmptyId);
            table.HasCheckConstraint("CK_WorkspaceRole_Name", """btrim("Name") <> '' AND btrim("NormalizedName") <> ''""");
            table.HasCheckConstraint("CK_WorkspaceRole_Rank", """("Rank" >= 0)""");
        });
        builder.HasKey(x => new { x.TenantId, x.Id });
        builder.Property(x => x.Name).HasMaxLength(256);
        builder.Property(x => x.NormalizedName).HasMaxLength(256);
        builder.HasIndex(x => new { x.TenantId, x.NormalizedName }).IsUnique();
        builder.HasOne<Workspace>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
    }

    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<WorkspaceRoleAssignment> builder)
    {
        builder.ToTable("WorkspaceRoleAssignments", "auth");
        builder.HasKey(x => new { x.TenantId, x.MembershipId, x.RoleId });
        builder.HasOne<WorkspaceMembership>().WithMany().HasForeignKey(x => new { x.TenantId, x.MembershipId })
            .OnDelete(DeleteBehavior.Cascade);
        // Even an assignment hidden by row security must block deletion of its role.
        builder.HasOne<WorkspaceRole>().WithMany().HasForeignKey(x => new { x.TenantId, x.RoleId })
            .HasConstraintName(WorkspaceRoleAssignment.RoleConstraint).OnDelete(DeleteBehavior.Restrict);
    }

    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<WorkspaceRolePermission> builder)
    {
        builder.ToTable("WorkspaceRolePermissions", "auth", table =>
            table.HasCheckConstraint("CK_WorkspaceRolePermission_Value", """("Permission" COLLATE "C" ~ '^[a-z][a-z0-9_.]*$')"""));
        builder.HasKey(x => new { x.TenantId, x.RoleId, x.Permission });
        builder.Property(x => x.Permission).HasMaxLength(100);
        builder.HasOne<WorkspaceRole>().WithMany().HasForeignKey(x => new { x.TenantId, x.RoleId });
    }
}
