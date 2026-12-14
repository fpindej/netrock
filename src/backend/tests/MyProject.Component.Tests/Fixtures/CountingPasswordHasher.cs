using Microsoft.AspNetCore.Identity;
using MyProject.Infrastructure.Features.Authentication.Models;

namespace MyProject.Component.Tests.Fixtures;

/// <summary>
/// A real <see cref="PasswordHasher{TUser}"/> that records every hash it verifies against, so tests can
/// assert that a login path paid the hashing cost and which hash it compared with.
/// </summary>
internal sealed class CountingPasswordHasher : IPasswordHasher<ApplicationUser>
{
    private readonly PasswordHasher<ApplicationUser> _inner = new();
    private readonly List<string> _verifiedHashes = [];
    private readonly Lock _gate = new();

    /// <summary>
    /// The stored hashes passed to <see cref="VerifyHashedPassword"/>, in call order.
    /// </summary>
    public IReadOnlyList<string> VerifiedHashes
    {
        get
        {
            lock (_gate)
            {
                return [.. _verifiedHashes];
            }
        }
    }

    /// <inheritdoc />
    public string HashPassword(ApplicationUser user, string password) => _inner.HashPassword(user, password);

    /// <inheritdoc />
    public PasswordVerificationResult VerifyHashedPassword(ApplicationUser user, string hashedPassword,
        string providedPassword)
    {
        lock (_gate)
        {
            _verifiedHashes.Add(hashedPassword);
        }

        return _inner.VerifyHashedPassword(user, hashedPassword, providedPassword);
    }
}
