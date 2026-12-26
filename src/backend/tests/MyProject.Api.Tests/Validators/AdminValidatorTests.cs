using FluentValidation.TestHelper;
using MyProject.Application.Features.Admin.Dtos;
using MyProject.WebApi.Features.Admin.Dtos.AssignRole;
using MyProject.WebApi.Features.Admin.Dtos.CreateRole;
using MyProject.WebApi.Features.Admin.Dtos.CreateUser;
using MyProject.WebApi.Features.Admin.Dtos.ListUsers;
using MyProject.WebApi.Features.Admin.Dtos.SetPermissions;
using MyProject.WebApi.Features.Admin.Dtos.SetRolePosition;
using MyProject.WebApi.Features.Admin.Dtos.UpdateRole;

namespace MyProject.Api.Tests.Validators;

public class AssignRoleRequestValidatorTests
{
    private readonly AssignRoleRequestValidator _validator = new();

    [Fact]
    public void ValidRole_ShouldPass() =>
        _validator.TestValidate(new AssignRoleRequest { Role = "Admin" }).ShouldNotHaveAnyValidationErrors();

    [Fact]
    public void EmptyRole_ShouldFail() =>
        _validator.TestValidate(new AssignRoleRequest { Role = "" }).ShouldHaveValidationErrorFor(x => x.Role);

    [Fact]
    public void RoleTooLong_ShouldFail() =>
        _validator.TestValidate(new AssignRoleRequest { Role = new string('a', 51) })
            .ShouldHaveValidationErrorFor(x => x.Role);
}

public class CreateRoleRequestValidatorTests
{
    private readonly CreateRoleRequestValidator _validator = new();

    [Fact]
    public void ValidRequest_ShouldPass() =>
        _validator.TestValidate(new CreateRoleRequest { Name = "CustomRole", Description = "Desc" })
            .ShouldNotHaveAnyValidationErrors();

    [Fact]
    public void EmptyName_ShouldFail() =>
        _validator.TestValidate(new CreateRoleRequest { Name = "" }).ShouldHaveValidationErrorFor(x => x.Name);

    [Fact]
    public void NameTooLong_ShouldFail() =>
        _validator.TestValidate(new CreateRoleRequest { Name = new string('a', 51) })
            .ShouldHaveValidationErrorFor(x => x.Name);

    [Theory]
    [InlineData("1Invalid")]
    [InlineData("has space")]
    [InlineData("has.dot")]
    [InlineData("Support\n")]
    public void NameInvalidPattern_ShouldFail(string name) =>
        _validator.TestValidate(new CreateRoleRequest { Name = name }).ShouldHaveValidationErrorFor(x => x.Name);

    [Theory]
    [InlineData("ValidName")]
    [InlineData("Role-Name")]
    [InlineData("Role_Name")]
    [InlineData("Role123")]
    public void NameValidPattern_ShouldPass(string name) =>
        _validator.TestValidate(new CreateRoleRequest { Name = name }).ShouldNotHaveValidationErrorFor(x => x.Name);

    [Fact]
    public void DescriptionTooLong_ShouldFail() =>
        _validator.TestValidate(new CreateRoleRequest { Name = "Valid", Description = new string('a', 201) })
            .ShouldHaveValidationErrorFor(x => x.Description);

    [Theory]
    [InlineData(0)]
    [InlineData(150)]
    public void NonNegativeRank_ShouldPass(int rank) =>
        _validator.TestValidate(new CreateRoleRequest { Name = "Valid", Rank = rank })
            .ShouldNotHaveValidationErrorFor(x => x.Rank);

    [Fact]
    public void NegativeRank_ShouldFail() =>
        _validator.TestValidate(new CreateRoleRequest { Name = "Valid", Rank = -1 })
            .ShouldHaveValidationErrorFor(x => x.Rank);
}

public class UpdateRoleRequestValidatorTests
{
    private readonly UpdateRoleRequestValidator _validator = new();

    [Fact]
    public void BothFieldsNull_ShouldFail() =>
        _validator.TestValidate(new UpdateRoleRequest()).ShouldHaveAnyValidationError();

    [Fact]
    public void NameOnly_ShouldPass() =>
        _validator.TestValidate(new UpdateRoleRequest { Name = "Valid" }).ShouldNotHaveAnyValidationErrors();

    [Fact]
    public void DescriptionOnly_ShouldPass() =>
        _validator.TestValidate(new UpdateRoleRequest { Description = "Updated" }).ShouldNotHaveAnyValidationErrors();

    [Theory]
    [InlineData("1bad")]
    [InlineData("Support\n")]
    public void NameInvalidPattern_ShouldFail(string name) =>
        _validator.TestValidate(new UpdateRoleRequest { Name = name }).ShouldHaveValidationErrorFor(x => x.Name);

    [Fact]
    public void NameTooLong_ShouldFail() =>
        _validator.TestValidate(new UpdateRoleRequest { Name = new string('a', 51) })
            .ShouldHaveValidationErrorFor(x => x.Name);

    [Theory]
    [InlineData(0)]
    [InlineData(150)]
    public void RankOnly_ShouldPass(int rank) =>
        _validator.TestValidate(new UpdateRoleRequest { Rank = rank }).ShouldNotHaveAnyValidationErrors();

    [Fact]
    public void NegativeRank_ShouldFail() =>
        _validator.TestValidate(new UpdateRoleRequest { Rank = -1 }).ShouldHaveValidationErrorFor(x => x.Rank);
}

public class SetPermissionsRequestValidatorTests
{
    private readonly SetPermissionsRequestValidator _validator = new();

    [Fact]
    public void ValidPermissions_ShouldPass() =>
        _validator.TestValidate(new SetPermissionsRequest { Permissions = ["users.view", "roles.manage"] })
            .ShouldNotHaveAnyValidationErrors();

    [Fact]
    public void TooManyPermissions_ShouldFail() =>
        _validator.TestValidate(new SetPermissionsRequest
        {
            Permissions = Enumerable.Range(0, 51).Select(i => $"perm.{i}").ToList()
        })
            .ShouldHaveValidationErrorFor(x => x.Permissions);

    [Theory]
    [InlineData("Invalid")]
    [InlineData("UPPERCASE")]
    [InlineData("roles.manage\n")]
    [InlineData("has space")]
    public void InvalidPermissionPattern_ShouldFail(string permission) =>
        _validator.TestValidate(new SetPermissionsRequest { Permissions = [permission] })
            .ShouldHaveValidationErrorFor("Permissions[0]");

    [Theory]
    [InlineData("users.view")]
    [InlineData("roles.manage")]
    [InlineData("jobs_view")]
    public void ValidPermissionPattern_ShouldPass(string permission) =>
        _validator.TestValidate(new SetPermissionsRequest { Permissions = [permission] })
            .ShouldNotHaveAnyValidationErrors();
}

public class CreateUserRequestValidatorTests
{
    private readonly CreateUserRequestValidator _validator = new();

    [Fact]
    public void ValidRequest_ShouldPass() =>
        _validator.TestValidate(new CreateUserRequest { Email = "user@example.com", FirstName = "John", LastName = "Doe" })
            .ShouldNotHaveAnyValidationErrors();

    [Fact]
    public void EmptyEmail_ShouldFail() =>
        _validator.TestValidate(new CreateUserRequest { Email = "" }).ShouldHaveValidationErrorFor(x => x.Email);

    [Fact]
    public void InvalidEmailFormat_ShouldFail() =>
        _validator.TestValidate(new CreateUserRequest { Email = "not-an-email" })
            .ShouldHaveValidationErrorFor(x => x.Email);

    [Fact]
    public void EmailTooLong_ShouldFail() =>
        _validator.TestValidate(new CreateUserRequest { Email = new string('a', 245) + "@example.com" })
            .ShouldHaveValidationErrorFor(x => x.Email);

    [Fact]
    public void FirstNameTooLong_ShouldFail() =>
        _validator.TestValidate(new CreateUserRequest { Email = "user@example.com", FirstName = new string('a', 101) })
            .ShouldHaveValidationErrorFor(x => x.FirstName);

    [Fact]
    public void LastNameTooLong_ShouldFail() =>
        _validator.TestValidate(new CreateUserRequest { Email = "user@example.com", LastName = new string('a', 101) })
            .ShouldHaveValidationErrorFor(x => x.LastName);

    [Fact]
    public void NullNames_ShouldPass() =>
        _validator.TestValidate(new CreateUserRequest { Email = "user@example.com" })
            .ShouldNotHaveAnyValidationErrors();
}

public class ListUsersRequestValidatorTests
{
    private readonly ListUsersRequestValidator _validator = new();

    [Fact]
    public void UnknownSort_ShouldFail() =>
        _validator.TestValidate(new ListUsersRequest { Sort = (AdminUserSort)99 })
            .ShouldHaveValidationErrorFor(x => x.Sort);

    [Fact]
    public void DefaultValues_ShouldPass() =>
        _validator.TestValidate(new ListUsersRequest()).ShouldNotHaveAnyValidationErrors();

    [Fact]
    public void PageNumberZero_ShouldFail() =>
        _validator.TestValidate(new ListUsersRequest { PageNumber = 0 })
            .ShouldHaveValidationErrorFor(x => x.PageNumber);

    [Fact]
    public void PageSizeZero_ShouldFail() =>
        _validator.TestValidate(new ListUsersRequest { PageSize = 0 })
            .ShouldHaveValidationErrorFor(x => x.PageSize);

    [Fact]
    public void PageSizeTooLarge_ShouldFail() =>
        _validator.TestValidate(new ListUsersRequest { PageSize = 101 })
            .ShouldHaveValidationErrorFor(x => x.PageSize);

    [Fact]
    public void SearchTooLong_ShouldFail() =>
        _validator.TestValidate(new ListUsersRequest { Search = new string('a', 201) })
            .ShouldHaveValidationErrorFor(x => x.Search);
}

public class SetRolePositionRequestValidatorTests
{
    private readonly SetRolePositionRequestValidator _validator = new();

    [Theory]
    [InlineData(RolePlacement.Above)]
    [InlineData(RolePlacement.SameAs)]
    [InlineData(RolePlacement.Below)]
    public void AnchoredPlacementWithAnchor_ShouldPass(RolePlacement placement) =>
        _validator.TestValidate(new SetRolePositionRequest { AnchorRoleId = Guid.NewGuid(), Placement = placement })
            .ShouldNotHaveAnyValidationErrors();

    [Fact]
    public void NoAuthorityWithoutAnchor_ShouldPass() =>
        _validator.TestValidate(new SetRolePositionRequest { Placement = RolePlacement.NoAuthority })
            .ShouldNotHaveAnyValidationErrors();

    [Theory]
    [InlineData(RolePlacement.Above)]
    [InlineData(RolePlacement.SameAs)]
    [InlineData(RolePlacement.Below)]
    public void AnchoredPlacementWithoutAnchor_ShouldFail(RolePlacement placement) =>
        _validator.TestValidate(new SetRolePositionRequest { Placement = placement })
            .ShouldHaveValidationErrorFor(x => x.AnchorRoleId);

    [Fact]
    public void EmptyAnchor_ShouldFail() =>
        _validator.TestValidate(new SetRolePositionRequest { AnchorRoleId = Guid.Empty, Placement = RolePlacement.Above })
            .ShouldHaveValidationErrorFor(x => x.AnchorRoleId);

    [Fact]
    public void NoAuthorityWithAnchor_ShouldFail() =>
        _validator.TestValidate(new SetRolePositionRequest
        {
            AnchorRoleId = Guid.NewGuid(),
            Placement = RolePlacement.NoAuthority
        })
            .ShouldHaveValidationErrorFor(x => x.AnchorRoleId);

    [Fact]
    public void UndefinedPlacement_ShouldFail() =>
        _validator.TestValidate(new SetRolePositionRequest { AnchorRoleId = Guid.NewGuid(), Placement = (RolePlacement)7 })
            .ShouldHaveValidationErrorFor(x => x.Placement);
}
