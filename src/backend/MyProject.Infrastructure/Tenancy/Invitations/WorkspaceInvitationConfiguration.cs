using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using MyProject.Application.Tenancy;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Tenancy.Directory;

namespace MyProject.Infrastructure.Tenancy.Invitations;

/// <summary>
/// Maps workspace invitations next to the directory in the <c>auth</c> schema. The tenant leads the key and every
/// workspace-local reference, so an invitation cannot point at another workspace's membership or role. Deleting the
/// issuing membership or the role discards pending invitations. Deleting the recipient account only unbinds them, so an
/// owner cannot learn of the deletion from a shorter list or a duplicate check. Row security comes from
/// <c>src/backend/database/workspace-invitation-row-security.sql</c> and owner preparation.
/// </summary>
internal sealed class WorkspaceInvitationConfiguration : IEntityTypeConfiguration<WorkspaceInvitation>
{
    /// <summary>The longest normalized email an invitation accepts, matching Identity's email column.</summary>
    internal const int MaxEmailLength = 256;

    /// <summary>Unique per workspace and email: at most one invitation row, pending or expired, per address.</summary>
    internal const string EmailIndex = "IX_WorkspaceInvitations_TenantId_NormalizedEmail";

    private const string EmptyId = "'00000000-0000-0000-0000-000000000000'";

    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<WorkspaceInvitation> builder)
    {
        builder.ToTable("WorkspaceInvitations", "auth", table =>
        {
            table.HasCheckConstraint("CK_WorkspaceInvitation_Id",
                $"""("Id" <> {EmptyId} AND "InviterMembershipId" <> {EmptyId} AND "RecipientUserId" <> {EmptyId} AND "RoleId" <> {EmptyId})""");
            table.HasCheckConstraint("CK_WorkspaceInvitation_Email",
                """(btrim("NormalizedEmail") = "NormalizedEmail" AND "NormalizedEmail" <> '')""");
            table.HasCheckConstraint("CK_WorkspaceInvitation_Name", """btrim("WorkspaceName") <> ''""");
            table.HasCheckConstraint("CK_WorkspaceInvitation_Role",
                """(("RoleId" IS NULL) = ("RoleName" IS NULL) AND ("RoleId" IS NULL) = ("RoleRank" IS NULL) AND ("RoleId" IS NULL) = ("RolePermissions" IS NULL))""");
            table.HasCheckConstraint("CK_WorkspaceInvitation_Expiry", """("ExpiresAt" > "CreatedAt")""");
        });
        builder.HasKey(x => new { x.TenantId, x.Id });
        builder.HasIndex(x => x.Id).IsUnique();
        builder.HasIndex(x => new { x.TenantId, x.NormalizedEmail }).IsUnique().HasDatabaseName(EmailIndex);
        builder.HasIndex(x => new { x.RecipientUserId, x.ExpiresAt });
        builder.Property(x => x.NormalizedEmail).HasMaxLength(MaxEmailLength);
        builder.Property(x => x.WorkspaceName).HasMaxLength(WorkspaceName.MaxLength);
        builder.Property(x => x.RoleName).HasMaxLength(256);
        builder.HasOne<Workspace>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.RecipientUserId)
            .HasConstraintName("FK_WorkspaceInvitations_Recipient").OnDelete(DeleteBehavior.SetNull);
        builder.HasOne<WorkspaceMembership>().WithMany().HasForeignKey(x => new { x.TenantId, x.InviterMembershipId })
            .HasConstraintName("FK_WorkspaceInvitations_Inviter").OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<WorkspaceRole>().WithMany().HasForeignKey(x => new { x.TenantId, x.RoleId })
            .HasConstraintName("FK_WorkspaceInvitations_Role").OnDelete(DeleteBehavior.Cascade);
    }
}
