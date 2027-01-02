using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MyProject.Application.Cookies;
using MyProject.Application.Cookies.Constants;
using MyProject.Application.Features.Authentication.Dtos;
using MyProject.Infrastructure.Cryptography;
using MyProject.Infrastructure.Features.Authentication.Extensions;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Features.Authentication.Options;
using MyProject.Infrastructure.Persistence;
using MyProject.Infrastructure.Telemetry;
using MyProject.Shared;

namespace MyProject.Infrastructure.Features.Authentication.Services;

/// <summary>
/// Manages the full token-session lifecycle: creation, refresh/rotation,
/// revocation, and authentication cookie management.
/// </summary>
internal interface ITokenSessionService
{
    /// <summary>
    /// Generates access and refresh tokens for the specified user, stores the refresh token together with its
    /// <see cref="UserSession"/>, and optionally sets authentication cookies.
    /// </summary>
    /// <param name="user">The user to generate tokens for.</param>
    /// <param name="useCookies">Whether to set authentication cookies on the response.</param>
    /// <param name="rememberMe">Whether to use persistent (remember-me) token lifetimes.</param>
    /// <param name="verifiedSignInAt">
    /// Server time at which this request verified the user's own credentials interactively, saved as
    /// <see cref="UserSession.VerifiedSignInAt"/>, or <c>null</c> when the sign-in proves nothing (external sign-in).
    /// Only a successful local password check or a completed local two-factor check may supply it.
    /// </param>
    /// <returns>
    /// The generated access and refresh tokens, or <c>null</c> when the user was locked or deleted, or their
    /// security stamp changed, since <paramref name="user"/> was read. No session then exists, and the caller must reject the sign-in.
    /// </returns>
    /// <remarks>Deliberately not cancellable: the sign-in was already accepted.</remarks>
    Task<AuthenticationOutput?> GenerateTokensAsync(ApplicationUser user, bool useCookies, bool rememberMe,
        DateTimeOffset? verifiedSignInAt);

    /// <summary>
    /// Rotates a refresh token: validates the existing token, atomically marks it as used together with
    /// inserting its successor, and optionally sets cookies.
    /// Re-presenting a token within the configured reuse grace period (a concurrent refresh) issues
    /// a sibling token in the same lineage; reuse outside that window revokes all user sessions.
    /// </summary>
    /// <param name="refreshToken">The plaintext refresh token to rotate.</param>
    /// <param name="useCookies">Whether to set authentication cookies on the response.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The new access and refresh tokens, or an error result.</returns>
    Task<Result<AuthenticationOutput>> RefreshTokenAsync(
        string refreshToken, bool useCookies, CancellationToken cancellationToken);

    /// <summary>
    /// Finds the user whose session a refresh token belongs to, without using the token up.
    /// </summary>
    /// <param name="refreshToken">The plaintext refresh token.</param>
    /// <returns>The user's id, or <c>null</c> when the token is missing, unknown, revoked or expired.</returns>
    /// <remarks>
    /// A token that was already rotated still counts: its session is alive, and a caller that ends the session must
    /// not be refused because another tab refreshed first. Not cancellable, like the revocation that follows.
    /// </remarks>
    Task<Guid?> FindSessionUserIdAsync(string? refreshToken);

    /// <summary>
    /// Revokes all active refresh tokens and open two-factor challenges for a user, marks their session records
    /// revoked, updates the security stamp to invalidate existing JWTs, and clears the security stamp cache.
    /// Deliberately not cancellable: a client disconnect must not abort a revocation.
    /// </summary>
    /// <param name="userId">The user whose sessions should be revoked.</param>
    Task RevokeUserTokensAsync(Guid userId);

    /// <summary>
    /// Deletes access and refresh token cookies from the response.
    /// </summary>
    void DeleteAuthCookies();
}

/// <inheritdoc />
internal class TokenSessionService(
    ITokenProvider tokenProvider,
    TimeProvider timeProvider,
    ICookieService cookieService,
    HybridCache hybridCache,
    IOptions<AuthenticationOptions> authenticationOptions,
    MyProjectDbContext dbContext,
    ILogger<TokenSessionService> logger,
    AuthenticationMetrics metrics) : ITokenSessionService
{
    /// <summary>
    /// Maximum number of sibling tokens that may be issued from one used refresh token within its reuse grace
    /// period. Bounds how many parallel token chains a single leaked, just-rotated token can spawn; presenting the
    /// token again once the cap is reached is treated as reuse (all sessions revoked).
    /// </summary>
    internal const int MaxReissuesPerToken = 5;

    /// <summary>
    /// Upper bound on how many times <see cref="HandleUsedTokenAsync"/> re-decides after losing a sibling race
    /// before failing closed.
    /// </summary>
    private const int MaxDecisionAttempts = MaxReissuesPerToken + 2;

    private readonly AuthenticationOptions.JwtOptions _jwtOptions = authenticationOptions.Value.Jwt;

    /// <inheritdoc />
    public async Task<AuthenticationOutput?> GenerateTokensAsync(
        ApplicationUser user, bool useCookies, bool rememberMe, DateTimeOffset? verifiedSignInAt)
    {
        var sessionId = Guid.NewGuid();
        var utcNow = timeProvider.GetUtcNow();

        var refreshLifetime = rememberMe
            ? _jwtOptions.RefreshToken.PersistentLifetime
            : _jwtOptions.RefreshToken.SessionLifetime;
        var familyExpiresAt = utcNow.UtcDateTime.Add(refreshLifetime);

        // Unreachable while the shortest refresh lifetime exceeds a second; never issue a dead token.
        var window = ResolveAccessTokenWindow(familyExpiresAt, utcNow)
            ?? throw new InvalidOperationException("A new refresh family must outlive the second it is issued in.");
        var accessToken = await tokenProvider.GenerateAccessToken(user, sessionId, window);
        var refreshTokenString = tokenProvider.GenerateRefreshToken();

        var refreshTokenEntity = new RefreshToken
        {
            Id = Guid.NewGuid(),
            Token = HashHelper.Sha256(refreshTokenString),
            UserId = user.Id,
            CreatedAt = utcNow.UtcDateTime,
            ExpiredAt = familyExpiresAt,
            SessionId = sessionId,
            IsUsed = false,
            IsInvalidated = false,
            IsPersistent = rememberMe
        };

        if (!await dbContext.TrySaveIssuedAsync(user, refreshTokenEntity, utcNow, verifiedSignInAt))
        {
            logger.LogWarning("Sign-in of user {TargetUserId} rejected: the account changed while it was in progress",
                user.Id);
            return null;
        }

        if (useCookies)
        {
            SetAuthCookies(accessToken, window.ExpiresAt, refreshTokenString, rememberMe,
                new DateTimeOffset(familyExpiresAt, TimeSpan.Zero));
        }

        return new AuthenticationOutput(AccessToken: accessToken, RefreshToken: refreshTokenString);
    }

    /// <inheritdoc />
    /// <remarks>
    /// <para>
    /// Claiming a token and inserting its successor happen in one <c>SaveChanges</c> (one transaction).
    /// <see cref="RefreshToken.IsUsed"/>, <see cref="RefreshToken.IsInvalidated"/> and
    /// <see cref="RefreshToken.ReissueCount"/> are optimistic concurrency tokens, so the claim is persisted as
    /// <c>UPDATE ... WHERE Id = @id AND Used = false AND Invalidated = false AND ReissueCount = @original</c>.
    /// When two requests present the same token at once, exactly one update affects a row; the other gets a
    /// <see cref="DbUpdateConcurrencyException"/>, its successor insert is rolled back, and it reloads the token
    /// and is handled like any other request presenting an already-used token. A revocation that commits first
    /// makes the claim fail closed; a claim that commits first makes the revocation's tracked update of the
    /// parent conflict, so the revocation retries and also invalidates the new successor.
    /// </para>
    /// <para>
    /// Presenting an already-used token is handled by <see cref="HandleUsedTokenAsync"/>: within
    /// <see cref="AuthenticationOptions.JwtOptions.RefreshTokenOptions.ReuseGracePeriod"/> of the first use (and at
    /// most <see cref="MaxReissuesPerToken"/> times) it is treated as a benign concurrent refresh, otherwise as
    /// token theft (all sessions revoked).
    /// </para>
    /// </remarks>
    public async Task<Result<AuthenticationOutput>> RefreshTokenAsync(
        string refreshToken, bool useCookies, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(refreshToken))
        {
            return Result<AuthenticationOutput>.Failure(ErrorMessages.Auth.TokenMissing, ErrorType.Unauthorized);
        }

        // Measure presentation once on the server. A slow query or a lost claim must
        // not turn a timely concurrent request into a second, late presentation.
        var presentedAt = timeProvider.GetUtcNow();
        var hashedToken = HashHelper.Sha256(refreshToken);
        var storedToken = await dbContext.RefreshTokens
            .Include(rt => rt.User)
            .FirstOrDefaultAsync(rt => rt.Token == hashedToken, cancellationToken);

        if (storedToken is null)
        {
            return Fail(ErrorMessages.Auth.TokenNotFound, useCookies);
        }

        // Old families (including those which have an ID but no session row) require a new sign-in.
        // Establish ownership before replay detection so an unbound token cannot revoke other sessions.
        if (storedToken.IsInvalidated || !await HasSessionBindingAsync(storedToken, cancellationToken))
        {
            return Fail(ErrorMessages.Auth.TokenInvalidated, useCookies);
        }

        if (storedToken.IsUsed)
        {
            return await HandleUsedTokenAsync(storedToken, useCookies, presentedAt);
        }

        var utcNow = timeProvider.GetUtcNow();

        // At or effectively past the family deadline no access token can be issued: the family is expired.
        if (ResolveAccessTokenWindow(storedToken.ExpiredAt, utcNow) is not { } window)
        {
            storedToken.IsInvalidated = true;
            try
            {
                await dbContext.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateConcurrencyException)
            {
                // Concurrently claimed, revoked, or deleted - the token is expired either way.
                await dbContext.Entry(storedToken).ReloadAsync(cancellationToken);
            }

            return Fail(ErrorMessages.Auth.TokenExpired, useCookies);
        }

        var user = storedToken.User;
        if (user is null)
        {
            return Result<AuthenticationOutput>.Failure(ErrorMessages.Auth.TokenUserNotFound, ErrorType.Unauthorized);
        }

        // Atomic claim and successor insert in a single SaveChanges: exactly one concurrent request wins the
        // IsUsed transition, and a revocation can never commit between the claim and the successor.
        storedToken.IsUsed = true;
        storedToken.UsedAt = utcNow.UtcDateTime;
        var issued = await PrepareLineageTokenAsync(storedToken, user, window);

        try
        {
            // Not cancellable: once the batch is sent, abandoning it on client abort could leave a committed
            // claim whose response never arrives, which is only recoverable within the grace window.
            if (!await SaveLineageAsync(issued.Entity))
            {
                return Fail(ErrorMessages.Auth.TokenInvalidated, useCookies);
            }
        }
        catch (DbUpdateConcurrencyException)
        {
            if (await ReloadAfterConflictAsync(storedToken, issued.Entity) is { } error)
            {
                return Fail(error, useCookies);
            }

            logger.LogInformation(
                "Refresh token {TokenId} for user {TargetUserId} was claimed by a concurrent request",
                storedToken.Id, storedToken.UserId);

            return await HandleUsedTokenAsync(storedToken, useCookies, presentedAt);
        }

        return Result<AuthenticationOutput>.Success(CompleteIssuance(issued, useCookies));
    }

    /// <inheritdoc />
    public async Task<Guid?> FindSessionUserIdAsync(string? refreshToken)
    {
        if (string.IsNullOrEmpty(refreshToken))
        {
            return null;
        }

        var hashedToken = HashHelper.Sha256(refreshToken);
        var utcNow = timeProvider.GetUtcNow().UtcDateTime;

        return await dbContext.RefreshTokens
            .Where(rt => rt.Token == hashedToken && !rt.IsInvalidated && rt.ExpiredAt >= utcNow
                && dbContext.Set<UserSession>().Any(s =>
                    s.Id == rt.SessionId && s.UserId == rt.UserId && s.RevokedAt == null))
            .Select(rt => (Guid?)rt.UserId)
            .FirstOrDefaultAsync(CancellationToken.None);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Delegates to the shared, non-cancellable revocation in <see cref="RefreshTokenRevocationExtensions"/>:
    /// the security stamp is always rotated (with retries), even if refresh token invalidation throws.
    /// </remarks>
    public Task RevokeUserTokensAsync(Guid userId)
        => dbContext.RevokeUserSessionsAsync(userId, hybridCache, timeProvider, logger);

    /// <summary>Persistent cookies follow the expiry of the corresponding credentials.</summary>
    private void SetAuthCookies(string accessToken, DateTimeOffset accessTokenExpiry, string refreshToken,
        bool persistent, DateTimeOffset refreshTokenExpiry)
    {
        cookieService.SetSecureCookie(
            key: CookieNames.AccessToken,
            value: accessToken,
            expires: persistent ? accessTokenExpiry : null);

        cookieService.SetSecureCookie(
            key: CookieNames.RefreshToken,
            value: refreshToken,
            expires: persistent ? refreshTokenExpiry : null);
    }

    /// <inheritdoc />
    public void DeleteAuthCookies()
    {
        cookieService.DeleteCookie(CookieNames.AccessToken);
        cookieService.DeleteCookie(CookieNames.RefreshToken);
    }

    /// <summary>
    /// Verify the immutable session fields on every claim decision, including after a lost race.
    /// The matching deadline is checked separately, after the replay rules for used tokens.
    /// </summary>
    private Task<bool> HasSessionBindingAsync(RefreshToken token, CancellationToken cancellationToken,
        bool lockForCommit = false)
    {
        if (token.SessionId is not { } id || id == Guid.Empty)
        {
            return Task.FromResult(false);
        }

        var sessions = dbContext.Set<UserSession>();
        var source = lockForCommit
            ? sessions.FromSql($"""SELECT * FROM auth."Sessions" WHERE "Id" = {id} FOR SHARE""")
            : sessions;
        return source.AnyAsync(s => s.Id == id && s.UserId == token.UserId && s.RevokedAt == null
            && s.ExpiresAt == token.ExpiredAt && s.IsPersistent == token.IsPersistent
            && !dbContext.Set<AdministrativeLock>().Any(l => l.UserId == s.UserId), cancellationToken);
    }

    /// <summary>
    /// Handles presentation of a token that has already been used (either already used when loaded,
    /// or claimed by a concurrent request that won the race).
    /// <para>
    /// Within the reuse grace period (measured from <see cref="RefreshToken.UsedAt"/>, which is written once
    /// and never moved) and while fewer than <see cref="MaxReissuesPerToken"/> siblings have been issued, the
    /// request is treated as a benign concurrent refresh: no revocation, no cookie deletion, and a new sibling
    /// refresh token is issued in the same lineage. The sibling inherits the original
    /// <see cref="RefreshToken.ExpiredAt"/> and <see cref="RefreshToken.IsPersistent"/>, so the absolute session
    /// lifetime never extends. The parent's <see cref="RefreshToken.ReissueCount"/> is incremented in the same
    /// <c>SaveChanges</c> as the sibling insert, guarded by its concurrency tokens, so a concurrent revocation
    /// either wins (the sibling is never created) or sees the sibling on its retry.
    /// </para>
    /// <para>
    /// Security tradeoff (the same one as the Okta/Auth0 "reuse interval"): whoever holds a just-rotated token
    /// can mint up to <see cref="MaxReissuesPerToken"/> siblings within the grace period after its first use.
    /// Outside the window, past the cap, or for tokens used before <see cref="RefreshToken.UsedAt"/> existed
    /// (null), presentation is treated as theft: every refresh token of the user is invalidated, the security
    /// stamp is rotated (killing all access tokens), and cookies are deleted. A grace period of zero disables
    /// the window entirely.
    /// </para>
    /// </summary>
    /// <param name="storedToken">The used token being presented.</param>
    /// <param name="useCookies">Whether cookie mode is in use.</param>
    /// <param name="presentedAt">Server time at the start of this refresh, used only for the reuse grace window.</param>
    /// <param name="attempt">Re-decision depth after lost sibling races; bounded by <see cref="MaxDecisionAttempts"/>.</param>
    private async Task<Result<AuthenticationOutput>> HandleUsedTokenAsync(
        RefreshToken storedToken, bool useCookies, DateTimeOffset presentedAt, int attempt = 1)
    {
        if (attempt > MaxDecisionAttempts)
        {
            // Defensive bound on re-decisions; unreachable while ReissueCount only grows, but never loop.
            logger.LogWarning(
                "Refresh token {TokenId} for user {TargetUserId} kept losing sibling races, failing closed",
                storedToken.Id, storedToken.UserId);
            return Fail(ErrorMessages.Auth.TokenInvalidated, useCookies);
        }

        if (!IsWithinReuseGracePeriod(storedToken, presentedAt))
        {
            logger.LogWarning(
                "Refresh token reuse detected for user {TargetUserId} (token {TokenId}), revoking all sessions",
                storedToken.UserId, storedToken.Id);
            metrics.RefreshTokenReuseDetected(RefreshTokenReuseReason.OutsideGracePeriod);
            return await RevokeForReuseAsync(storedToken, useCookies);
        }

        if (storedToken.ReissueCount >= MaxReissuesPerToken)
        {
            logger.LogWarning(
                "Refresh token {TokenId} for user {TargetUserId} exceeded the reuse grace reissue cap, revoking all sessions",
                storedToken.Id, storedToken.UserId);
            metrics.RefreshTokenReuseDetected(RefreshTokenReuseReason.ReissueCapExceeded);
            return await RevokeForReuseAsync(storedToken, useCookies);
        }

        // A sibling never outlives the family either; at or effectively past its deadline it is expired, not stolen.
        if (ResolveAccessTokenWindow(storedToken.ExpiredAt, timeProvider.GetUtcNow()) is not { } window)
        {
            return Fail(ErrorMessages.Auth.TokenExpired, useCookies);
        }

        var user = storedToken.User;
        if (user is null)
        {
            return Result<AuthenticationOutput>.Failure(ErrorMessages.Auth.TokenUserNotFound, ErrorType.Unauthorized);
        }

        storedToken.ReissueCount++;
        var issued = await PrepareLineageTokenAsync(storedToken, user, window);

        try
        {
            // Not cancellable, for the same reason as the claim in RefreshTokenAsync.
            if (!await SaveLineageAsync(issued.Entity))
            {
                return Fail(ErrorMessages.Auth.TokenInvalidated, useCookies);
            }
        }
        catch (DbUpdateConcurrencyException)
        {
            if (await ReloadAfterConflictAsync(storedToken, issued.Entity) is { } error)
            {
                return Fail(error, useCookies);
            }

            // Another sibling was issued concurrently (ReissueCount moved). Decide again on fresh state; this
            // recursion is bounded because ReissueCount only grows and the cap routes to revocation, and the
            // explicit attempt counter guarantees termination regardless.
            return await HandleUsedTokenAsync(storedToken, useCookies, presentedAt, attempt + 1);
        }

        logger.LogInformation(
            "Refresh token {TokenId} for user {TargetUserId} re-presented within the reuse grace period, issued sibling token",
            storedToken.Id, storedToken.UserId);

        return Result<AuthenticationOutput>.Success(CompleteIssuance(issued, useCookies));
    }

    /// <summary>
    /// Treats a token presentation as theft: revokes every session of the user and fails with
    /// <see cref="ErrorMessages.Auth.TokenReused"/>, clearing cookies when cookie mode is in use.
    /// </summary>
    private async Task<Result<AuthenticationOutput>> RevokeForReuseAsync(RefreshToken storedToken, bool useCookies)
    {
        // The revocation invalidates this token along with every other token of the user. Not cancellable.
        try
        {
            await RevokeUserTokensAsync(storedToken.UserId);
        }
        catch
        {
            // Never leave a replayed token's cookies in place, even if the revocation itself failed.
            if (useCookies)
            {
                DeleteAuthCookies();
            }

            throw;
        }

        return Fail(ErrorMessages.Auth.TokenReused, useCookies);
    }

    /// <summary>
    /// Returns whether a used token is still inside the reuse grace window. The window is inclusive of
    /// its upper bound: a token used exactly <c>ReuseGracePeriod</c> ago is still inside it.
    /// </summary>
    private bool IsWithinReuseGracePeriod(RefreshToken token, DateTimeOffset presentedAt)
    {
        var gracePeriod = _jwtOptions.RefreshToken.ReuseGracePeriod;
        return gracePeriod > TimeSpan.Zero
            && token.UsedAt is { } usedAt
            && presentedAt.UtcDateTime - usedAt <= gracePeriod;
    }

    /// <summary>
    /// Resolves the access token window for a family ending at <paramref name="familyExpiresAt"/>, so the JWT
    /// <c>exp</c> and the persistent access cookie never outlive the family. Null means the family is expired.
    /// </summary>
    private AccessTokenWindow? ResolveAccessTokenWindow(DateTime familyExpiresAt, DateTimeOffset utcNow)
        => AccessTokenWindow.TryCreate(utcNow, _jwtOptions.AccessTokenLifetime, familyExpiresAt);

    /// <summary>
    /// Generates a new access token and a new refresh token continuing the lineage of <paramref name="parent"/>
    /// (same absolute <see cref="RefreshToken.ExpiredAt"/> and <see cref="RefreshToken.IsPersistent"/>) and adds
    /// the refresh token entity to the change tracker without saving, so the caller can persist it in the same
    /// <c>SaveChanges</c> as the parent update.
    /// </summary>
    private async Task<IssuedLineageToken> PrepareLineageTokenAsync(
        RefreshToken parent, ApplicationUser user, AccessTokenWindow window)
    {
        var sessionId = parent.SessionId ?? throw new InvalidOperationException("Cannot rotate an unbound refresh token.");
        var accessToken = await tokenProvider.GenerateAccessToken(user, sessionId, window);
        var refreshTokenString = tokenProvider.GenerateRefreshToken();

        var entity = new RefreshToken
        {
            Id = Guid.NewGuid(),
            Token = HashHelper.Sha256(refreshTokenString),
            UserId = user.Id,
            CreatedAt = window.IssuedAt.UtcDateTime,
            ExpiredAt = parent.ExpiredAt,
            SessionId = sessionId,
            IsUsed = false,
            IsInvalidated = false,
            IsPersistent = parent.IsPersistent
        };
        dbContext.RefreshTokens.Add(entity);

        return new IssuedLineageToken(entity, accessToken, window.ExpiresAt, refreshTokenString);
    }

    /// <summary>
    /// Lock in revocation order. The optimistic token update claims the parent first, then a shared
    /// session lock protects the binding through commit. A failed check rolls back both token writes.
    /// Retry this transaction only, never the reuse decision or cookie writes.
    /// </summary>
    /// <returns>False if a lost acknowledgement revealed a committed but no longer usable successor.</returns>
    private async Task<bool> SaveLineageAsync(RefreshToken child)
    {
        if (!dbContext.Database.IsRelational())
        {
            await dbContext.SaveChangesAsync(CancellationToken.None);
            return true;
        }

        var usable = true;
        await dbContext.Database.CreateExecutionStrategy().ExecuteInTransactionAsync(
            operation: async () =>
            {
                await dbContext.SaveChangesAsync(acceptAllChangesOnSuccess: false, CancellationToken.None);
                if (!await HasSessionBindingAsync(child, CancellationToken.None, lockForCommit: true)
                    || ResolveAccessTokenWindow(child.ExpiredAt, timeProvider.GetUtcNow()) is null)
                {
                    throw new DbUpdateConcurrencyException("Session changed during refresh.");
                }
            },
            // The exact committed child proves success even if it was subsequently revoked.
            // Retrying that claim would insert the same ID twice or spend another sibling slot.
            verifySucceeded: async () =>
            {
                var committed = await dbContext.RefreshTokens
                    .Where(t => t.Id == child.Id && t.UserId == child.UserId
                        && t.SessionId == child.SessionId && t.Token == child.Token)
                    .Select(t => new { t.IsUsed, t.IsInvalidated })
                    .SingleOrDefaultAsync(CancellationToken.None);
                if (committed is null)
                {
                    return false;
                }

                usable = !committed.IsUsed && !committed.IsInvalidated
                    && await HasSessionBindingAsync(child, CancellationToken.None)
                    && ResolveAccessTokenWindow(child.ExpiredAt, timeProvider.GetUtcNow()) is not null;
                return true;
            });
        dbContext.ChangeTracker.AcceptAllChanges();
        return usable;
    }

    /// <summary>
    /// Sets authentication cookies for a persisted lineage token (when cookie mode is in use) and builds the output.
    /// </summary>
    private AuthenticationOutput CompleteIssuance(IssuedLineageToken issued, bool useCookies)
    {
        if (useCookies)
        {
            SetAuthCookies(issued.AccessToken, issued.AccessTokenExpiresAt, issued.PlainRefreshToken,
                issued.Entity.IsPersistent, new DateTimeOffset(issued.Entity.ExpiredAt, TimeSpan.Zero));
        }

        return new AuthenticationOutput(AccessToken: issued.AccessToken, RefreshToken: issued.PlainRefreshToken);
    }

    /// <summary>
    /// After a lost concurrency race, discards the lineage token that was meant to be saved together with the
    /// parent update and reloads the parent from the database.
    /// <para>
    /// On relational providers the failed batch was rolled back as a whole, so the child row does not exist and the
    /// existence check below finds nothing. Non-transactional providers (EF InMemory) apply batch entries one by
    /// one and may already have inserted the child before hitting the conflict; it is deleted so a lost race never
    /// leaves a live token behind on any provider.
    /// </para>
    /// </summary>
    /// <returns>Null only if a competing claim won and reuse must be evaluated on the reloaded token.</returns>
    private async Task<Error?> ReloadAfterConflictAsync(RefreshToken parent, RefreshToken unsavedChild)
    {
        dbContext.Entry(unsavedChild).State = EntityState.Detached;

        var parentEntry = dbContext.Entry(parent);
        var wasUsed = parentEntry.Property(t => t.IsUsed).OriginalValue;
        var reissues = parentEntry.Property(t => t.ReissueCount).OriginalValue;
        await parentEntry.ReloadAsync(CancellationToken.None);

        if (await dbContext.RefreshTokens.AnyAsync(rt => rt.Id == unsavedChild.Id, CancellationToken.None))
        {
            dbContext.Entry(unsavedChild).State = EntityState.Deleted;
            try
            {
                await dbContext.SaveChangesAsync(CancellationToken.None);
            }
            catch (DbUpdateConcurrencyException)
            {
                // A concurrent revocation already invalidated (or removed) the stray child, so it is dead either
                // way; ignore. Deliberately not guarded by IsRelational(): the delete is also correct when an
                // execution strategy (EnableRetryOnFailure) replays a batch, since the existence check above is
                // authoritative and removing a child of a lost claim is always safe.
            }
            finally
            {
                dbContext.Entry(unsavedChild).State = EntityState.Detached;
            }
        }

        if (parentEntry.State == EntityState.Detached)
        {
            return ErrorMessages.Auth.TokenNotFound;
        }

        if (parent.IsInvalidated || !await HasSessionBindingAsync(parent, CancellationToken.None))
        {
            return ErrorMessages.Auth.TokenInvalidated;
        }

        if (parent.IsUsed && (!wasUsed || parent.ReissueCount > reissues))
        {
            return null;
        }

        // No other claim won. A deadline reached while waiting for the session lock rolls
        // back our own claim. Reapplying the grace window here could misreport delay as theft.
        return ResolveAccessTokenWindow(parent.ExpiredAt, timeProvider.GetUtcNow()) is null
            ? ErrorMessages.Auth.TokenExpired
            : ErrorMessages.Auth.TokenInvalidated;
    }

    /// <summary>
    /// Builds an unauthorized refresh failure, clearing authentication cookies when cookie mode is in use.
    /// </summary>
    private Result<AuthenticationOutput> Fail(Error error, bool useCookies)
    {
        if (useCookies)
        {
            DeleteAuthCookies();
        }

        return Result<AuthenticationOutput>.Failure(error, ErrorType.Unauthorized);
    }

    /// <summary>
    /// A lineage token that has been added to the change tracker, with its plaintext values for the response.
    /// </summary>
    /// <param name="Entity">The tracked refresh token entity (hashed).</param>
    /// <param name="AccessToken">The newly generated JWT access token.</param>
    /// <param name="AccessTokenExpiresAt">The access token's <c>exp</c>, capped at the family deadline.</param>
    /// <param name="PlainRefreshToken">The plaintext refresh token returned to the client.</param>
    private sealed record IssuedLineageToken(
        RefreshToken Entity, string AccessToken, DateTimeOffset AccessTokenExpiresAt, string PlainRefreshToken);
}
