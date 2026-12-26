using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using MyProject.Infrastructure.Features.Authentication.Models;

namespace MyProject.Infrastructure.Features.Authentication.Configurations;

/// <summary>
/// EF Core configuration for the <see cref="ApplicationUser"/> account lifecycle columns.
/// The <c>auth.Users</c> table mapping itself is applied by <c>ModelBuilderExtensions.ApplyAuthSchema()</c>.
/// </summary>
internal class ApplicationUserConfiguration : IEntityTypeConfiguration<ApplicationUser>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<ApplicationUser> builder)
    {
        // Both columns are nullable without a default, so a migration leaves accounts that already exist
        // with an unknown creation time and no pending invitation instead of an invented value.
        builder.Property(x => x.CreatedAt)
            .HasComment("When the account was created. NULL when unknown: the account is older than this column.");

        builder.Property(x => x.InvitedAt)
            .HasComment("When an administrator invited the user. NULL when no invitation is waiting.");

        // Read backwards for the newest accounts first
        builder.HasIndex(x => new { x.CreatedAt, x.Id });

        // Holds only the invitations still waiting, however many accounts exist
        builder.HasIndex(x => x.InvitedAt)
            .HasFilter("\"InvitedAt\" IS NOT NULL");
    }
}
