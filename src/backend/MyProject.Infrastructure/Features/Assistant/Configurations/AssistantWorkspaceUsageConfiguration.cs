using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using MyProject.Infrastructure.Features.Assistant.Models;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Tenancy.Directory;

namespace MyProject.Infrastructure.Features.Assistant.Configurations;

/// <summary>
/// Maps the workspace and per-account assistant counters next to the workspace directory in the <c>auth</c> schema.
/// The tenant leads the key. There is deliberately no membership reference. Deleting the account removes its
/// counters and leaves the workspace total. Row security comes from
/// <c>src/backend/database/assistant-workspace-usage-row-security.sql</c> and owner preparation.
/// </summary>
internal sealed class AssistantWorkspaceUsageConfiguration : IEntityTypeConfiguration<AssistantWorkspaceUsage>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<AssistantWorkspaceUsage> builder)
    {
        builder.ToTable("AssistantWorkspaceUsage", "auth", table =>
        {
            table.HasCheckConstraint("CK_AssistantWorkspaceUsage_Tenant",
                """("TenantId" <> '00000000-0000-0000-0000-000000000000')""");
            table.HasCheckConstraint("CK_AssistantWorkspaceUsage_Owner",
                """(("AccountId" = '00000000-0000-0000-0000-000000000000' AND "UserId" IS NULL) OR ("UserId" IS NOT NULL AND "AccountId" <> '00000000-0000-0000-0000-000000000000' AND "UserId" = "AccountId"))""");
            table.HasCheckConstraint("CK_AssistantWorkspaceUsage_Requests", """("Requests" >= 0)""");
        });
        builder.HasKey(x => new { x.TenantId, x.AccountId });
        builder.HasOne<Workspace>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
    }
}
