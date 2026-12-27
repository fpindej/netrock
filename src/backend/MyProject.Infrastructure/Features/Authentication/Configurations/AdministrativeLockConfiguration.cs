using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using MyProject.Infrastructure.Features.Audit.Models;
using MyProject.Infrastructure.Features.Authentication.Models;

namespace MyProject.Infrastructure.Features.Authentication.Configurations;

/// <summary>One active administrative lock per account. Unlocking leaves the audit event intact.</summary>
internal sealed class AdministrativeLockConfiguration : IEntityTypeConfiguration<AdministrativeLock>
{
    /// <summary>The table locked before changing platform operator eligibility.</summary>
    internal const string QualifiedTableName = "auth.\"AdministrativeLocks\"";

    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<AdministrativeLock> builder)
    {
        builder.ToTable("AdministrativeLocks", "auth");
        builder.HasKey(x => x.UserId);
        builder.Property(x => x.UserId).ValueGeneratedNever();
        builder.HasIndex(x => x.LockId).IsUnique();
        builder.HasOne<ApplicationUser>().WithOne().HasForeignKey<AdministrativeLock>(x => x.UserId)
            .OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<AuditEvent>().WithOne().HasForeignKey<AdministrativeLock>(x => x.LockId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}
