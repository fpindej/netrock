using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using MyProject.Infrastructure.Features.Assistant.Models;
using MyProject.Infrastructure.Tenancy.Directory;

namespace MyProject.Infrastructure.Features.Assistant.Configurations;

/// <summary>Reservation attribution is separate from the four authoritative quota counters.</summary>
internal sealed class AssistantFundingUsageConfiguration : IEntityTypeConfiguration<AssistantFundingUsage>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<AssistantFundingUsage> builder)
    {
        builder.ToTable("AssistantFundingUsage", "auth", table =>
        {
            table.HasCheckConstraint("CK_AssistantFundingUsage_Tenant",
                """("TenantId" <> '00000000-0000-0000-0000-000000000000')""");
            table.HasCheckConstraint("CK_AssistantFundingUsage_Connection", """("Provider" <> '' AND "Model" <> '')""");
            table.HasCheckConstraint("CK_AssistantFundingUsage_Source",
                """("Source" IN ('Platform', 'Workspace', 'Personal'))""");
            table.HasCheckConstraint("CK_AssistantFundingUsage_Requests", """("Requests" > 0)""");
        });
        builder.HasKey(x => new { x.TenantId, x.Source, x.Provider, x.Model });
        builder.Property(x => x.Source).HasMaxLength(16).UseCollation("C");
        builder.Property(x => x.Provider).HasMaxLength(128).UseCollation("C");
        builder.Property(x => x.Model).HasMaxLength(128).UseCollation("C");
        builder.HasOne<Workspace>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Cascade);
    }
}
