using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Persistence;

namespace MyProject.Component.Tests.Fixtures;

/// <summary>Seeds a usable pair for tests that exercise refresh without going through sign-in.</summary>
internal static class SessionFixture
{
    /// <param name="db">Test database receiving the token and its session.</param>
    extension(MyProjectDbContext db)
    {
        /// <summary>Adds both rows for the caller to save together.</summary>
        /// <param name="token">The first token of a test session.</param>
        public void AddSessionWithToken(RefreshToken token)
        {
            token.SessionId ??= Guid.NewGuid();
            db.RefreshTokens.Add(token);
            db.Add(new UserSession
            {
                Id = token.SessionId.Value,
                UserId = token.UserId,
                CreatedAt = token.CreatedAt,
                ExpiresAt = token.ExpiredAt,
                IsPersistent = token.IsPersistent
            });
        }
    }
}
