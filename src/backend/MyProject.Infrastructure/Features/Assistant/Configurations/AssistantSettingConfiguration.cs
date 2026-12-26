using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using MyProject.Infrastructure.Features.Assistant.Models;

namespace MyProject.Infrastructure.Features.Assistant.Configurations;

/// <summary>
/// EF Core configuration for the single-row <see cref="AssistantSetting"/> table.
/// </summary>
internal class AssistantSettingConfiguration : IEntityTypeConfiguration<AssistantSetting>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<AssistantSetting> builder)
    {
        builder.ToTable("AssistantSettings");

        builder.HasKey(e => e.Id);

        builder.Property(e => e.Id)
            .ValueGeneratedNever()
            .HasComment("Always 1: the table holds one row");

        builder.Property(e => e.IsEnabled)
            .IsRequired()
            .HasColumnName("Enabled");

        builder.Property(e => e.UpdatedAt)
            .IsRequired();

        builder.Property(e => e.UpdatedBy)
            .IsRequired();

        builder.Property(e => e.UserLimit).HasDefaultValue(20);
        builder.Property(e => e.DeploymentLimit).HasDefaultValue(500);
        builder.Property(e => e.PersonalKeysEnabled)
            .HasComment("Administrator choice for personal keys; null follows server configuration");

        builder.Property(e => e.Version)
            .IsRowVersion();
    }
}
