using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using MyProject.Application.Features.Assistant;
using MyProject.Infrastructure.Features.Assistant.Models;
using MyProject.Infrastructure.Tenancy.Directory;

namespace MyProject.Infrastructure.Features.Assistant.Configurations;

/// <summary>
/// Maps the per-workspace assistant policy next to the workspace directory in the <c>auth</c> schema. Deleting the
/// workspace removes its policy. Row security comes from
/// <c>src/backend/database/assistant-workspace-policy-row-security.sql</c> and owner preparation.
/// </summary>
internal sealed class AssistantWorkspacePolicyConfiguration : IEntityTypeConfiguration<AssistantWorkspacePolicy>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<AssistantWorkspacePolicy> builder)
    {
        builder.ToTable("AssistantWorkspacePolicies", "auth", table =>
        {
            table.HasCheckConstraint("CK_AssistantWorkspacePolicies_Tenant",
                """("TenantId" <> '00000000-0000-0000-0000-000000000000')""");
            table.HasCheckConstraint("CK_AssistantWorkspacePolicies_Revision",
                """("Revision" <> '00000000-0000-0000-0000-000000000000')""");
            table.HasCheckConstraint("CK_AssistantWorkspacePolicies_WorkspaceLimit",
                LimitCheck("WorkspaceLimit"));
            table.HasCheckConstraint("CK_AssistantWorkspacePolicies_MemberLimit",
                LimitCheck("MemberLimit"));
        });
        builder.HasKey(x => x.TenantId);
        builder.Property(x => x.Revision).IsConcurrencyToken();
        builder.Property(x => x.IsEnabled).HasColumnName("Enabled");
        builder.HasOne<Workspace>().WithOne().HasForeignKey<AssistantWorkspacePolicy>(x => x.TenantId)
            .OnDelete(DeleteBehavior.Cascade);
    }

    /// <summary>A stored limit is a budget within the accepted range or the inherit marker.</summary>
    private static string LimitCheck(string column) =>
        $"""("{column}" BETWEEN 0 AND {AssistantWorkspacePolicyValues.MaxLimit} OR "{column}" = {AssistantWorkspacePolicyValues.Inherit})""";
}
