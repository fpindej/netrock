using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using MyProject.Infrastructure.Features.Assistant.Models;
using MyProject.Infrastructure.Features.Authentication.Models;

namespace MyProject.Infrastructure.Features.Assistant.Configurations;

internal sealed class AssistantConversationConfiguration : IEntityTypeConfiguration<AssistantConversation>
{
    public void Configure(EntityTypeBuilder<AssistantConversation> builder)
    {
        builder.ToTable("AssistantConversations");
        builder.Property(x => x.Id).ValueGeneratedNever();
        builder.Property(x => x.Revision).IsConcurrencyToken();
        builder.Property(x => x.UserId).IsConcurrencyToken();
        builder.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        // Two concurrent creates can race for the same free slot but cannot exceed the limit.
        builder.HasIndex(x => new { x.UserId, x.Slot }).IsUnique();
        builder.HasIndex(x => x.UpdatedAt);
    }
}

internal sealed class AssistantExchangeConfiguration : IEntityTypeConfiguration<AssistantExchange>
{
    public void Configure(EntityTypeBuilder<AssistantExchange> builder)
    {
        builder.ToTable("AssistantExchanges");
        builder.HasKey(x => new { x.ConversationId, x.Sequence });
        builder.HasOne<AssistantConversation>().WithMany().HasForeignKey(x => x.ConversationId).OnDelete(DeleteBehavior.Cascade);
    }
}
