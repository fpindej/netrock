using MyProject.Application.Features.Audit;

namespace MyProject.Unit.Tests.Application;

public class AuditAuthorityScopesTests
{
    [Fact]
    public void Scopes_MatchFrozenStoredValues()
    {
        // Frozen stored value: platform audit events persist it under the authorityScope metadata
        // key, API clients read it back, and the frontend hides that key from event descriptions.
        // Changing it splits the events already stored from new ones.
        Assert.Equal("platform", AuditAuthorityScopes.Platform);
    }
}
