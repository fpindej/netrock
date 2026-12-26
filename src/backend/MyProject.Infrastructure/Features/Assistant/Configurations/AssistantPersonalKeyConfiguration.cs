using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using MyProject.Infrastructure.Features.Assistant.Models;
using MyProject.Infrastructure.Features.Authentication.Models;

namespace MyProject.Infrastructure.Features.Assistant.Configurations;

/// <summary>Delete personal keys with their owner. A rotation invalidates pending changes and selections.</summary>
internal sealed class AssistantPersonalKeyConfiguration : IEntityTypeConfiguration<AssistantPersonalKey>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<AssistantPersonalKey> builder)
    {
        builder.ToTable("AssistantPersonalKeys");
        builder.HasKey(x => new { x.UserId, x.Provider });
        builder.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        builder.Property(x => x.Provider).HasMaxLength(128);
        builder.Property(x => x.Revision).IsConcurrencyToken();
        builder.HasIndex(x => x.Revision).IsUnique();
    }
}
