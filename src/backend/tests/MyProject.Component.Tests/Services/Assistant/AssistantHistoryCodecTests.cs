using System.Text.Json;
using MyProject.Application.Features.Assistant.Dtos;
using MyProject.Infrastructure.Cryptography;
using MyProject.Infrastructure.Features.Assistant.Services;
using MyProject.Infrastructure.Features.Authentication.Options;
using Options = Microsoft.Extensions.Options.Options;

namespace MyProject.Component.Tests.Services.Assistant;

public class AssistantHistoryCodecTests
{
    private static readonly AssistantHistoryTurn Turn = new("question", "answer", "model", "Default",
        new DateTime(2026, 12, 27, 0, 0, 0, DateTimeKind.Utc));

    private readonly AesGcmEncryptionService _encryption = new(
        Options.Create(new ExternalAuthOptions { EncryptionKey = new string('k', 32) }), "assistant-history-encryption"u8);
    private readonly AssistantHistoryCodec _codec;
    private readonly WorkspaceHistoryBinding _binding =
        new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());

    public AssistantHistoryCodecTests() => _codec = new AssistantHistoryCodec(_encryption);

    [Fact]
    public void OpenLegacy_StoredFormat_OpensExistingCiphertexts()
    {
        var user = Guid.NewGuid();
        var conversation = Guid.NewGuid();
        // The single-tenant format as stored before the codec existed.
        var stored = _encryption.Encrypt(JsonSerializer.Serialize(new
        {
            UserId = user,
            ConversationId = conversation,
            Sequence = 3,
            Value = Turn
        }));

        Assert.Equal(Turn, _codec.OpenLegacy<AssistantHistoryTurn>(user, conversation, 3, stored));
        Assert.Null(_codec.OpenLegacy<AssistantHistoryTurn>(user, conversation, 2, stored));
        Assert.Null(_codec.OpenLegacy<AssistantHistoryTurn>(Guid.NewGuid(), conversation, 3, stored));
        Assert.Null(_codec.OpenLegacy<AssistantHistoryTurn>(user, Guid.NewGuid(), 3, stored));
        Assert.Equal(Turn, _codec.OpenLegacy<AssistantHistoryTurn>(user, conversation, 3,
            _codec.SealLegacy(user, conversation, 3, Turn)));
    }

    [Fact]
    public void OpenWorkspace_ExactBinding_RoundTrips()
    {
        var revision = Guid.NewGuid();
        var metadata = new WorkspaceHistoryMetadata("Title",
            new AssistantHistoryDestination("Default", "model", "https://example.invalid", "Anthropic", true), Guid.NewGuid(), 2);

        Assert.Equal(metadata, _codec.OpenWorkspaceMetadata(_binding, revision,
            _codec.SealWorkspaceMetadata(_binding, revision, metadata)));
        Assert.Equal(Turn, _codec.OpenWorkspaceTurn<AssistantHistoryTurn>(_binding, 2,
            _codec.SealWorkspaceTurn(_binding, 2, Turn)));
    }

    [Fact]
    public void FundedMetadata_RequiresVersionTwoAndPinsPayerAndRevision()
    {
        var row = Guid.NewGuid();
        var legacy = new AssistantHistoryDestination("Default", "model", "https://example.invalid", "Anthropic", false);
        var target = legacy with { Funding = new AssistantFunding(AssistantFundingSource.Workspace, Guid.NewGuid()) };
        var metadata = new WorkspaceHistoryMetadata("Title", target, Guid.NewGuid(), 1);
        var ciphertext = _codec.SealWorkspaceMetadata(_binding, row, metadata);
        var plaintext = _encryption.Decrypt(ciphertext);
        const string funded = "assistant-history/workspace/v2";

        Assert.Contains(funded, plaintext);
        Assert.Equal(metadata, _codec.OpenWorkspaceMetadata(_binding, row, ciphertext));
        Assert.Null(_codec.OpenWorkspaceMetadata(_binding, row,
            _encryption.Encrypt(plaintext.Replace(funded, AssistantHistoryCodec.WorkspaceFormat))));
        Assert.False(target.Matches(legacy));
        Assert.False(target.Matches(target with { Funding = new AssistantFunding(AssistantFundingSource.Workspace, Guid.NewGuid()) }));
        Assert.False(legacy.Matches(target));
        Assert.True(legacy.Matches(target with { Funding = new AssistantFunding(AssistantFundingSource.Platform, Guid.NewGuid()) }));
    }

    [Fact]
    public void OpenWorkspace_AnyOtherTenantMembershipAccountOrConversation_IsNull()
    {
        var turn = _codec.SealWorkspaceTurn(_binding, 1, Turn);

        foreach (var other in new[]
                 {
                     _binding with { TenantId = Guid.NewGuid() },
                     _binding with { MembershipId = Guid.NewGuid() },
                     _binding with { AccountId = Guid.NewGuid() },
                     _binding with { ConversationId = Guid.NewGuid() }
                 })
        {
            Assert.Null(_codec.OpenWorkspaceTurn<AssistantHistoryTurn>(other, 1, turn));
        }
    }

    [Fact]
    public void OpenWorkspace_OtherPositionRevisionOrKind_IsNull()
    {
        var revision = Guid.NewGuid();
        var metadata = _codec.SealWorkspaceMetadata(_binding, revision,
            new WorkspaceHistoryMetadata("Title", null, Guid.NewGuid(), 0));
        var turn = _codec.SealWorkspaceTurn(_binding, 1, Turn);

        Assert.Null(_codec.OpenWorkspaceMetadata(_binding, Guid.NewGuid(), metadata));
        Assert.Null(_codec.OpenWorkspaceMetadata(_binding, Guid.Empty, metadata));
        Assert.Null(_codec.OpenWorkspaceTurn<AssistantHistoryTurn>(_binding, 2, turn));
        Assert.Null(_codec.OpenWorkspaceTurn<WorkspaceHistoryMetadata>(_binding, 1, metadata));
        Assert.Null(_codec.OpenWorkspaceMetadata(_binding, Guid.Empty, turn));
        Assert.Throws<ArgumentOutOfRangeException>(() => _codec.SealWorkspaceTurn(_binding, 0, Turn));
        Assert.Throws<ArgumentException>(() => _codec.SealWorkspaceTurn(_binding with { AccountId = Guid.Empty }, 1, Turn));
    }

    [Fact]
    public void Open_AcrossFormats_IsNull()
    {
        var legacy = _codec.SealLegacy(_binding.AccountId, _binding.ConversationId, 1, Turn);
        var workspace = _codec.SealWorkspaceTurn(_binding, 1, Turn);

        Assert.Null(_codec.OpenWorkspaceTurn<AssistantHistoryTurn>(_binding, 1, legacy));
        Assert.Null(_codec.OpenLegacy<AssistantHistoryTurn>(_binding.AccountId, _binding.ConversationId, 1, workspace));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not base64")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    public void Open_Malformed_IsNull(string ciphertext)
    {
        Assert.Null(_codec.OpenWorkspaceTurn<AssistantHistoryTurn>(_binding, 1, ciphertext));
        Assert.Null(_codec.OpenLegacy<AssistantHistoryTurn>(_binding.AccountId, _binding.ConversationId, 1, ciphertext));
    }

    [Fact]
    public void Open_TamperedCiphertext_IsNull()
    {
        var sealedTurn = _codec.SealWorkspaceTurn(_binding, 1, Turn);
        var bytes = Convert.FromBase64String(sealedTurn);
        bytes[^1] ^= 1;

        Assert.Null(_codec.OpenWorkspaceTurn<AssistantHistoryTurn>(_binding, 1, Convert.ToBase64String(bytes)));
    }
}
