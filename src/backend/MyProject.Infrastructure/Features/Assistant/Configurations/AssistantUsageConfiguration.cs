using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using MyProject.Infrastructure.Features.Assistant.Models;

namespace MyProject.Infrastructure.Features.Assistant.Configurations;

/// <summary>Maps the deployment and user counters.</summary>
internal sealed class AssistantUsageConfiguration : IEntityTypeConfiguration<AssistantUsage>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<AssistantUsage> builder)
    {
        builder.HasOne<Authentication.Models.ApplicationUser>().WithMany()
            .HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        builder.ToTable("AssistantUsage");
        builder.Property(x => x.Id).ValueGeneratedNever();
        builder.Property(x => x.Revision).IsConcurrencyToken();
    }
}
