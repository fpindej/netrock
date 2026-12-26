using MyProject.Application.Features.Audit;

namespace MyProject.Unit.Tests.Application;

public class AuditTargetTypesTests
{
    [Fact]
    public void TargetTypes_MatchFrozenStoredValues()
    {
        // Frozen stored values: every audit event persists one of these strings in its
        // TargetEntityType column, and API clients read them back as targetEntityType. Changing
        // either value splits the events already stored from new ones; for User it also hides
        // every stored event from the user audit trail, which matches target events only where
        // the type equals User.
        Assert.Equal("User", AuditTargetTypes.User);
        Assert.Equal("Role", AuditTargetTypes.Role);
    }

    [Fact]
    public void All_ContainsEveryTargetType() =>
        Assert.Equal([AuditTargetTypes.Role, AuditTargetTypes.User], AuditTargetTypes.All.Order(StringComparer.Ordinal));
}
