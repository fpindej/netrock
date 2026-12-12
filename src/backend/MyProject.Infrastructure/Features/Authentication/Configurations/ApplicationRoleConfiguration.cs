using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using MyProject.Application.Identity.Constants;
using MyProject.Infrastructure.Features.Authentication.Models;

namespace MyProject.Infrastructure.Features.Authentication.Configurations;

/// <summary>
/// EF Core configuration for the <see cref="ApplicationRole"/> metadata columns.
/// The <c>auth.Roles</c> table mapping itself is applied by <c>ModelBuilderExtensions.ApplyAuthSchema()</c>.
/// </summary>
internal class ApplicationRoleConfiguration : IEntityTypeConfiguration<ApplicationRole>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<ApplicationRole> builder)
    {
        builder.Property(x => x.IsSystem)
            .HasColumnName("System")
            .IsRequired()
            .HasDefaultValue(false);

        builder.Property(x => x.Rank)
            .IsRequired()
            .HasDefaultValue(0);

        // Stored as the enum name. EF reads a stored name back ignoring case, a number as that enum
        // value and an empty string as Tenant, and throws on any other text, while SQL predicates
        // compare the exact names; so the role seeder refuses to start while a row stores anything
        // but exactly 'Tenant' or 'Platform'. The database default matters for upgrades: a migration
        // that adds this column to an already-populated table gives every existing row 'Tenant', the
        // one value valid for every role, and the seeder converges the built-in roles on the next
        // boot. No check constraint ties GrantsAllPermissions to 'Platform': it would fail that
        // migration on the existing grants-all row, so the seeder enforces the rule at startup.
        // The default must stay the CLR default (Tenant = 0, EF's sentinel): EF then omits the value
        // on insert only when the database default produces the same value, and emits no
        // default-value warning. ApplicationRoleScopeColumnTests pins all of this.
        builder.Property(x => x.Scope)
            .IsRequired()
            .HasConversion<string>()
            .HasMaxLength(20)
            .HasDefaultValue(RoleScope.Tenant)
            .HasComment("Authority scope of the role: 'Tenant' (tenant administration, the default and the only scope of custom roles) or 'Platform' (platform operation, built-in system roles only). Only a 'Platform' role may grant all permissions.");

        builder.Property(x => x.GrantsAllPermissions)
            .IsRequired()
            .HasDefaultValue(false);
    }
}
