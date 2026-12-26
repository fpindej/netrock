using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using MyProject.Infrastructure.Features.Authentication.Models;

namespace MyProject.Infrastructure.Features.Authentication.Configurations;

/// <summary>
/// EF Core configuration for the <see cref="RefreshToken"/> entity in the <c>auth</c> schema.
/// </summary>
internal class RefreshTokenConfiguration : IEntityTypeConfiguration<RefreshToken>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<RefreshToken> builder)
    {
        builder.ToTable("RefreshTokens", "auth");

        builder.HasKey(x => x.Id);

        builder.Property(x => x.Token)
            .IsRequired()
            .HasMaxLength(255);

        builder.Property(x => x.CreatedAt)
            .IsRequired();

        builder.Property(x => x.ExpiredAt)
            .IsRequired();

        // IsUsed, IsInvalidated and ReissueCount are concurrency tokens: every tracked UPDATE carries
        // "WHERE Used = @original AND Invalidated = @original AND ReissueCount = @original", so a refresh
        // that races another refresh (or a revocation) affects 0 rows and raises DbUpdateConcurrencyException
        // instead of silently rotating the same token twice or escaping a revocation.
        builder.Property(x => x.IsUsed)
            .HasColumnName("Used")
            .IsRequired()
            .IsConcurrencyToken();

        builder.Property(x => x.UsedAt);

        builder.Property(x => x.ReissueCount)
            .IsRequired()
            .IsConcurrencyToken();

        builder.Property(x => x.IsInvalidated)
            .HasColumnName("Invalidated")
            .IsRequired()
            .IsConcurrencyToken();

        builder.Property(x => x.IsPersistent)
            .HasColumnName("Persistent")
            .IsRequired()
            .HasDefaultValue(false);

        builder.Property(x => x.UserId)
            .IsRequired();

        builder.HasOne(x => x.User)
            .WithMany()
            .HasForeignKey(x => x.UserId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(x => x.Token);
        builder.HasIndex(x => x.UserId);
        builder.HasIndex(x => new { x.UserId, x.ExpiredAt })
            .HasFilter("\"Used\" = FALSE AND \"Invalidated\" = FALSE");
    }
}
