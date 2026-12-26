using Microsoft.AspNetCore.Identity;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Persistence;

namespace MyProject.Component.Tests.Fixtures;

/// <summary>Account rows for tests that resolve operator eligibility from the database.</summary>
internal static class TestUsers
{
    /// <summary>Persists an account for InMemory tests.</summary>
    public static void Seed(MyProjectDbContext db, Guid id, bool emailConfirmed = true, DateTime? invitedAt = null)
    {
        db.Users.Add(Create(id, emailConfirmed, invitedAt));
        db.SaveChanges();
    }

    /// <summary>Adds a new account and its operator assignment to the caller's pending changes.</summary>
    public static Guid AddOperator(MyProjectDbContext db, Guid roleId, bool emailConfirmed = true, DateTime? invitedAt = null)
    {
        var id = Guid.NewGuid();
        db.Users.Add(Create(id, emailConfirmed, invitedAt));
        db.UserRoles.Add(new IdentityUserRole<Guid> { UserId = id, RoleId = roleId });
        return id;
    }

    private static ApplicationUser Create(Guid id, bool emailConfirmed, DateTime? invitedAt)
    {
        var email = $"{id:N}@example.test";
        return new ApplicationUser
        {
            Id = id,
            UserName = email,
            NormalizedUserName = email.ToUpperInvariant(),
            Email = email,
            NormalizedEmail = email.ToUpperInvariant(),
            EmailConfirmed = emailConfirmed,
            InvitedAt = invitedAt
        };
    }
}
