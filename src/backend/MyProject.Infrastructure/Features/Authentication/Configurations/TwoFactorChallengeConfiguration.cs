using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using MyProject.Infrastructure.Features.Authentication.Models;

namespace MyProject.Infrastructure.Features.Authentication.Configurations;

/// <summary>
/// EF Core configuration for the <see cref="TwoFactorChallenge"/> entity in the <c>auth</c> schema.
/// </summary>
internal class TwoFactorChallengeConfiguration : IEntityTypeConfiguration<TwoFactorChallenge>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<TwoFactorChallenge> builder)
    {
        builder.ToTable("TwoFactorChallenges", "auth");

        builder.HasKey(t => t.Id);

        builder.Property(t => t.Token)
            .IsRequired()
            .HasMaxLength(64);

        builder.Property(t => t.UserId)
            .IsRequired();

        builder.Property(t => t.CreatedAt)
            .IsRequired();

        builder.Property(t => t.ExpiresAt)
            .IsRequired();

        // IsUsed and FailedAttempts are concurrency tokens: of parallel sign-ins with one challenge, only one can take
        // each attempt and only one can use it. The others get a DbUpdateConcurrencyException.
        builder.Property(t => t.IsUsed)
            .IsRequired()
            .HasColumnName("Used")
            .IsConcurrencyToken();

        builder.Property(t => t.IsRememberMe)
            .IsRequired()
            .HasColumnName("RememberMe");

        builder.Property(t => t.FailedAttempts)
            .IsRequired()
            .HasDefaultValue(0)
            .IsConcurrencyToken();

        builder.HasOne(t => t.User)
            .WithMany()
            .HasForeignKey(t => t.UserId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(t => t.Token)
            .IsUnique();

        builder.HasIndex(t => t.ExpiresAt);

        builder.HasIndex(t => t.UserId);
    }
}
