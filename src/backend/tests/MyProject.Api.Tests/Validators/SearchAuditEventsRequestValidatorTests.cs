using FluentValidation.TestHelper;
using MyProject.Application.Features.Audit;
using MyProject.WebApi.Features.Audit.Dtos.SearchAuditEvents;

namespace MyProject.Api.Tests.Validators;

public class SearchAuditEventsRequestValidatorTests
{
    private static readonly DateTimeOffset January = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly SearchAuditEventsRequestValidator _validator = new();

    [Fact]
    public void NoFilters_ShouldPass() =>
        _validator.TestValidate(new SearchAuditEventsRequest()).ShouldNotHaveAnyValidationErrors();

    [Fact]
    public void AllFilters_ShouldPass() =>
        _validator.TestValidate(new SearchAuditEventsRequest
        {
            ActorUserId = Guid.NewGuid(),
            Action = AuditActions.AdminSetRolePermissions,
            TargetEntityType = AuditTargetTypes.Role,
            TargetEntityId = Guid.NewGuid(),
            From = January,
            To = January.AddDays(30),
            PageNumber = 2,
            PageSize = 100
        }).ShouldNotHaveAnyValidationErrors();

    [Fact]
    public void SameFromAndTo_ShouldPass() =>
        _validator.TestValidate(new SearchAuditEventsRequest { From = January, To = January })
            .ShouldNotHaveAnyValidationErrors();

    [Fact]
    public void ToBeforeFrom_ShouldFail() =>
        _validator.TestValidate(new SearchAuditEventsRequest { From = January, To = January.AddTicks(-1) })
            .ShouldHaveValidationErrorFor(x => x.To);

    [Fact]
    public void ToBeforeFromInAnotherOffset_ComparesInstants() =>
        // 01:00+02:00 is 23:00 UTC the day before, so it is before From
        _validator.TestValidate(new SearchAuditEventsRequest
        {
            From = January,
            To = new DateTimeOffset(2026, 1, 1, 1, 0, 0, TimeSpan.FromHours(2))
        }).ShouldHaveValidationErrorFor(x => x.To);

    [Fact]
    public void OnlyFrom_ShouldPass() =>
        _validator.TestValidate(new SearchAuditEventsRequest { From = January }).ShouldNotHaveAnyValidationErrors();

    [Fact]
    public void OnlyTo_ShouldPass() =>
        _validator.TestValidate(new SearchAuditEventsRequest { To = January }).ShouldNotHaveAnyValidationErrors();

    [Theory]
    [InlineData("NotAnAction")]
    [InlineData("loginsuccess")]
    [InlineData("")]
    public void UnknownAction_ShouldFail(string action) =>
        _validator.TestValidate(new SearchAuditEventsRequest { Action = action })
            .ShouldHaveValidationErrorFor(x => x.Action);

    [Fact]
    public void EveryKnownAction_ShouldPass() =>
        Assert.All(AuditActions.All, action =>
            _validator.TestValidate(new SearchAuditEventsRequest { Action = action })
                .ShouldNotHaveValidationErrorFor(x => x.Action));

    [Theory]
    [InlineData("Job")]
    [InlineData("user")]
    public void UnknownTargetType_ShouldFail(string type) =>
        _validator.TestValidate(new SearchAuditEventsRequest { TargetEntityType = type })
            .ShouldHaveValidationErrorFor(x => x.TargetEntityType);

    [Theory]
    [InlineData(0, 10)]
    [InlineData(107374184, 20)]
    [InlineData(1, 0)]
    [InlineData(1, 101)]
    public void InvalidPaging_ShouldFail(int pageNumber, int pageSize)
    {
        var result = _validator.TestValidate(new SearchAuditEventsRequest
        {
            PageNumber = pageNumber,
            PageSize = pageSize
        });

        Assert.False(result.IsValid);
    }
}
