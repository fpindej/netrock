using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using MyProject.Infrastructure.Features.Assistant.Models;
using MyProject.Infrastructure.Tenancy.Directory;

namespace MyProject.Infrastructure.Features.Assistant.Configurations;

/// <summary>
/// Maps workspace assistant history next to the workspace directory in the <c>auth</c> schema. Every key leads with
/// the tenant, and the composite foreign keys keep an exchange in its conversation's workspace and membership.
/// Removing the membership removes its history through the database cascade, which runs outside row security.
/// Row security comes from <c>src/backend/database/workspace-assistant-history-row-security.sql</c>.
/// </summary>
internal sealed class WorkspaceConversationConfiguration :
    IEntityTypeConfiguration<WorkspaceConversation>,
    IEntityTypeConfiguration<WorkspaceExchange>
{
    private const string EmptyId = "'00000000-0000-0000-0000-000000000000'";

    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<WorkspaceConversation> builder)
    {
        builder.ToTable("WorkspaceConversations", "auth", table =>
        {
            table.HasCheckConstraint("CK_WorkspaceConversation_Ids",
                $"""("TenantId" <> {EmptyId} AND "Id" <> {EmptyId} AND "MembershipId" <> {EmptyId} AND "Revision" <> {EmptyId})""");
            table.HasCheckConstraint("CK_WorkspaceConversation_Counts", """("Slot" >= 0 AND "TurnCount" >= 0)""");
        });
        builder.HasKey(x => new { x.TenantId, x.Id });
        builder.Property(x => x.Id).ValueGeneratedNever();
        builder.Property(x => x.Revision).IsConcurrencyToken();
        // The exchange foreign key target: a conversation ID resolves to one membership.
        builder.HasAlternateKey(x => new { x.TenantId, x.MembershipId, x.Id });
        builder.HasIndex(x => new { x.TenantId, x.MembershipId, x.Slot }).IsUnique();
        builder.HasIndex(x => new { x.TenantId, x.MembershipId, x.UpdatedAt });
        // The retention purge runs across every workspace.
        builder.HasIndex(x => x.UpdatedAt);
        builder.HasOne<WorkspaceMembership>().WithMany().HasForeignKey(x => new { x.TenantId, x.MembershipId })
            .OnDelete(DeleteBehavior.Cascade);
    }

    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<WorkspaceExchange> builder)
    {
        builder.ToTable("WorkspaceExchanges", "auth", table =>
        {
            table.HasCheckConstraint("CK_WorkspaceExchange_Ids",
                $"""("TenantId" <> {EmptyId} AND "MembershipId" <> {EmptyId} AND "ConversationId" <> {EmptyId})""");
            table.HasCheckConstraint("CK_WorkspaceExchange_Sequence", """("Sequence" >= 1)""");
        });
        builder.HasKey(x => new { x.TenantId, x.ConversationId, x.Sequence });
        builder.HasOne<WorkspaceConversation>().WithMany()
            .HasForeignKey(x => new { x.TenantId, x.MembershipId, x.ConversationId })
            .HasPrincipalKey(x => new { x.TenantId, x.MembershipId, x.Id })
            .OnDelete(DeleteBehavior.Cascade);
    }
}
