using FluentValidation.TestHelper;
using MyProject.Application.Features.Assistant;
using MyProject.WebApi.Features.Workspaces.Dtos.AssistantPolicy;

namespace MyProject.Api.Tests.Validators;

public class UpdateAssistantWorkspacePolicyRequestValidatorTests
{
    private readonly UpdateAssistantWorkspacePolicyRequestValidator _validator = new();

    [Theory]
    [InlineData(null, null)]
    [InlineData(0, 0)]
    [InlineData(AssistantWorkspacePolicyValues.MaxLimit, 1)]
    public void Validate_LimitsAbsentOrInRange_Passes(int? workspaceLimit, int? memberLimit)
    {
        var result = _validator.TestValidate(Request(Guid.NewGuid(), workspaceLimit, memberLimit));

        result.ShouldNotHaveAnyValidationErrors();
    }

    [Theory]
    [InlineData(-1, null)]
    [InlineData(AssistantWorkspacePolicyValues.MaxLimit + 1, null)]
    [InlineData(null, -1)]
    [InlineData(null, AssistantWorkspacePolicyValues.Inherit)]
    public void Validate_LimitOutOfRange_Fails(int? workspaceLimit, int? memberLimit)
    {
        var result = _validator.TestValidate(Request(Guid.NewGuid(), workspaceLimit, memberLimit));

        Assert.False(result.IsValid);
    }

    [Fact]
    public void Validate_EmptyMembership_Fails()
    {
        var result = _validator.TestValidate(Request(Guid.Empty, null, null));

        result.ShouldHaveValidationErrorFor(x => x.ExpectedMembershipId);
    }

    private static UpdateAssistantWorkspacePolicyRequest Request(Guid membershipId, int? workspaceLimit, int? memberLimit) =>
        new(membershipId, Guid.Empty, true, true, true, workspaceLimit, memberLimit);
}
