using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using MyProject.Infrastructure.Features.Assistant.Models;
using MyProject.Infrastructure.Tenancy.Directory;

namespace MyProject.Infrastructure.Features.Assistant.Configurations;

/// <summary>Workspace credentials are independent of policy changes and owner transfers.</summary>
internal sealed class AssistantWorkspaceKeyConfiguration : IEntityTypeConfiguration<AssistantWorkspaceKey>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<AssistantWorkspaceKey> builder)
    {
        builder.ToTable("AssistantWorkspaceKeys", "auth", table =>
        {
            table.HasCheckConstraint("CK_AssistantWorkspaceKeys_Connection",
                """("Provider" <> '' AND ("EncryptedKey" IS NULL OR "EncryptedKey" <> ''))""");
            table.HasCheckConstraint("CK_AssistantWorkspaceKeys_Revision",
                """("Revision" <> '00000000-0000-0000-0000-000000000000')""");
            table.HasCheckConstraint("CK_AssistantWorkspaceKeys_Tenant",
                """("TenantId" <> '00000000-0000-0000-0000-000000000000')""");
        });
        builder.HasKey(x => new { x.TenantId, x.Provider });
        builder.Property(x => x.Provider).HasMaxLength(128).UseCollation("C");
        builder.Property(x => x.Revision).IsConcurrencyToken();
        builder.HasOne<Workspace>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Cascade);
    }
}
