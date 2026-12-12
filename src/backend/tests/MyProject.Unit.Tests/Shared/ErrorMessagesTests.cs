using System.Reflection;
using System.Text.RegularExpressions;
using MyProject.Shared;

namespace MyProject.Unit.Tests.Shared;

public partial class ErrorMessagesTests
{
    private static readonly string[] ExpectedNestedClasses =
        ["Auth", "User", "Admin", "Roles", "Pagination", "Server", "Jobs", "Security", "Entity"];

    /// <summary>
    /// Constants renamed after their code shipped. The C# name moved on; the wire code stays
    /// frozen for API compatibility, so these are exempt from the name-derivation rule and
    /// pinned literally by <see cref="PlatformOperatorCodes_MatchFrozenWireStrings"/>.
    /// </summary>
    private static readonly Dictionary<string, string> FrozenRenamedCodes = new()
    {
        ["User.LastPlatformOperatorCannotDelete"] = "user_last_superuser_cannot_delete",
        ["Admin.LastPlatformOperatorCannotDelete"] = "admin_last_superuser_cannot_delete",
        ["Roles.PlatformOperatorPermissionsFixed"] = "roles_superuser_permissions_fixed",
    };

    [GeneratedRegex("^[a-z][a-z0-9]*(_[a-z0-9]+)*$")]
    private static partial Regex SnakeCaseRegex();

    [GeneratedRegex("(?<!^)(?=[A-Z])")]
    private static partial Regex PascalBoundaryRegex();

    private static IEnumerable<(Type Type, FieldInfo Field, Error Error)> AllErrors()
    {
        var nestedTypes = typeof(ErrorMessages)
            .GetNestedTypes(BindingFlags.Public | BindingFlags.Static);

        foreach (var type in nestedTypes)
        {
            var fields = type.GetFields(BindingFlags.Public | BindingFlags.Static)
                .Where(f => f.IsInitOnly && f.FieldType == typeof(Error));

            foreach (var field in fields)
            {
                var error = (Error?)field.GetValue(null);
                Assert.NotNull(error);
                yield return (type, field, error);
            }
        }
    }

    private static string ToSnakeCase(string pascalCase) =>
        PascalBoundaryRegex().Replace(pascalCase, "_").ToLowerInvariant();

    [Fact]
    public void AllNestedClasses_ShouldExist()
    {
        var nestedTypes = typeof(ErrorMessages)
            .GetNestedTypes(BindingFlags.Public | BindingFlags.Static)
            .Select(t => t.Name)
            .ToHashSet();

        foreach (var expected in ExpectedNestedClasses)
        {
            Assert.Contains(expected, nestedTypes);
        }
    }

    [Fact]
    public void AllErrors_ShouldHaveNonEmptyMessage()
    {
        foreach (var (type, field, error) in AllErrors())
        {
            Assert.False(
                string.IsNullOrWhiteSpace(error.Message),
                $"ErrorMessages.{type.Name}.{field.Name} must have a non-empty message.");
        }
    }

    [Fact]
    public void EachNestedClass_ShouldHaveAtLeastOneError()
    {
        var nestedTypes = typeof(ErrorMessages)
            .GetNestedTypes(BindingFlags.Public | BindingFlags.Static);

        foreach (var type in nestedTypes)
        {
            var fields = type.GetFields(BindingFlags.Public | BindingFlags.Static)
                .Where(f => f.IsInitOnly && f.FieldType == typeof(Error))
                .ToList();

            Assert.True(
                fields.Count > 0,
                $"ErrorMessages.{type.Name} should have at least one Error field.");
        }
    }

    [Fact]
    public void ErrorMessages_WithinEachClass_ShouldBeUnique()
    {
        var seen = new Dictionary<(Type Type, string Message), string>();

        foreach (var (type, field, error) in AllErrors())
        {
            var qualifiedName = $"ErrorMessages.{type.Name}.{field.Name}";
            Assert.False(
                seen.ContainsKey((type, error.Message)),
                $"Duplicate error message \"{error.Message}\" found in {qualifiedName} and {seen.GetValueOrDefault((type, error.Message))}.");
            seen[(type, error.Message)] = qualifiedName;
        }
    }

    [Fact]
    public void ErrorCodes_ShouldBeSnakeCase()
    {
        foreach (var (type, field, error) in AllErrors())
        {
            Assert.True(
                SnakeCaseRegex().IsMatch(error.Code),
                $"ErrorMessages.{type.Name}.{field.Name} code \"{error.Code}\" must be snake_case.");
        }
    }

    [Fact]
    public void ErrorCodes_ShouldBeDerivedFromDeclaringClassAndFieldName()
    {
        foreach (var (type, field, error) in AllErrors())
        {
            var expectedCode = FrozenRenamedCodes.GetValueOrDefault($"{type.Name}.{field.Name}")
                ?? $"{ToSnakeCase(type.Name)}_{ToSnakeCase(field.Name)}";
            Assert.True(
                expectedCode == error.Code,
                $"ErrorMessages.{type.Name}.{field.Name} code must be \"{expectedCode}\" but was \"{error.Code}\".");
        }
    }

    [Fact]
    public void ErrorCodes_ShouldBeGloballyUnique()
    {
        var seen = new Dictionary<string, string>();

        foreach (var (type, field, error) in AllErrors())
        {
            var qualifiedName = $"ErrorMessages.{type.Name}.{field.Name}";
            Assert.False(
                seen.ContainsKey(error.Code),
                $"Duplicate error code \"{error.Code}\" found in {qualifiedName} and {seen.GetValueOrDefault(error.Code)}.");
            seen[error.Code] = qualifiedName;
        }
    }

    [Fact]
    public void AuthChallengeCodes_MatchFrozenWireStrings()
    {
        // Frozen wire contract: the frontend auth middleware (src/frontend/src/lib/auth/middleware.ts,
        // AUTH_CHALLENGE_CODES) keys its refresh-and-retry behavior on these literal codes.
        // Renaming either is a breaking change for every API consumer.
        Assert.Equal("auth_not_authenticated", ErrorMessages.Auth.NotAuthenticated.Code);
        Assert.Equal("user_not_authenticated", ErrorMessages.User.NotAuthenticated.Code);
    }

    [Fact]
    public void PlatformOperatorCodes_MatchFrozenWireStrings()
    {
        // Frozen wire contract: these codes already shipped and API clients may rely on them
        // (the frontend does not key on them today). The first three constants were renamed to
        // platform-operator naming and keep their old codes through FrozenRenamedCodes;
        // LastRoleHolder kept its name and is pinned alongside them because role removal
        // returns it when the operator guard blocks the last operator assignment.
        // Changing any of these codes is a breaking change for API consumers.
        Assert.Equal("user_last_superuser_cannot_delete", ErrorMessages.User.LastPlatformOperatorCannotDelete.Code);
        Assert.Equal("admin_last_superuser_cannot_delete", ErrorMessages.Admin.LastPlatformOperatorCannotDelete.Code);
        Assert.Equal("roles_superuser_permissions_fixed", ErrorMessages.Roles.PlatformOperatorPermissionsFixed.Code);
        Assert.Equal("admin_last_role_holder", ErrorMessages.Admin.LastRoleHolder.Code);
    }
}
