using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using MyProject.Infrastructure.Features.Assistant.Models;

namespace MyProject.Infrastructure.Features.Assistant.Configurations;

/// <summary>
/// EF Core configuration for <see cref="AssistantActionApproval"/>.
/// </summary>
internal sealed class AssistantActionApprovalConfiguration : IEntityTypeConfiguration<AssistantActionApproval>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<AssistantActionApproval> builder)
    {
        builder.ToTable("AssistantActionApprovals");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).ValueGeneratedNever();

        builder.Property(x => x.TokenHash).IsRequired().HasMaxLength(64);
        builder.HasIndex(x => x.TokenHash).IsUnique();

        builder.HasOne<Authentication.Models.ApplicationUser>().WithMany()
            .HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        builder.HasIndex(x => x.UserId).IsUnique();
        builder.HasIndex(x => x.ExpiresAt);

        builder.Property(x => x.ScopeKind).HasConversion<string>().HasMaxLength(32)
            .HasComment("Scope the approval was issued in: SingleTenant, Tenant (reserved)");
        builder.Property(x => x.Operation).HasConversion<string>().HasMaxLength(32)
            .HasComment("Proposed change: Pause, Resume");
        builder.Property(x => x.JobId).IsRequired().HasMaxLength(100);
        builder.Property(x => x.WasPaused).HasColumnName("Paused")
            .HasComment("Job state when the action was proposed");
    }
}
