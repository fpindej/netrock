using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using MyProject.Infrastructure.Features.Audit.Models;
using MyProject.Infrastructure.Features.Authentication.Models;

namespace MyProject.Infrastructure.Features.Authentication.Configurations;

/// <summary>One durable ownership revocation per affected account, independent of active locks.</summary>
internal sealed class OwnershipRevocationConfiguration : IEntityTypeConfiguration<OwnershipRevocation>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<OwnershipRevocation> builder)
    {
        builder.ToTable("OwnershipRevocations", "auth");
        builder.HasKey(x => x.UserId);
        builder.Property(x => x.UserId).ValueGeneratedNever();
        builder.HasIndex(x => x.LockId).IsUnique();
        builder.HasOne<ApplicationUser>().WithOne().HasForeignKey<OwnershipRevocation>(x => x.UserId)
            .OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<AuditEvent>().WithOne().HasForeignKey<OwnershipRevocation>(x => x.LockId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}
