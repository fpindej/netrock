using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using MyProject.Infrastructure.Features.Authentication.Models;

namespace MyProject.Infrastructure.Features.Authentication.Configurations;

/// <summary>
/// EF Core configuration for <see cref="UserSession"/> in the <c>auth</c> schema. There is deliberately no foreign key
/// from <c>RefreshTokens.SessionId</c>: families issued before this table existed have no session record.
/// </summary>
internal sealed class UserSessionConfiguration : IEntityTypeConfiguration<UserSession>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<UserSession> builder)
    {
        builder.ToTable("Sessions", "auth", table =>
        {
            table.HasCheckConstraint("CK_Session_Id", """("Id" <> '00000000-0000-0000-0000-000000000000')""");
            table.HasCheckConstraint("CK_Session_Expiry", """("ExpiresAt" > "CreatedAt")""");
            table.HasCheckConstraint("CK_Session_VerifiedSignIn",
                """("VerifiedSignInAt" IS NULL OR "VerifiedSignInAt" <= "CreatedAt")""");
        });

        builder.HasKey(x => x.Id);
        builder.HasIndex(x => x.ExpiresAt);
        builder.Property(x => x.Id).ValueGeneratedNever();
        builder.Property(x => x.IsPersistent).HasColumnName("Persistent");

        builder.HasOne<ApplicationUser>()
            .WithMany()
            .HasForeignKey(x => x.UserId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
