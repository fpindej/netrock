using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MyProject.Application.Features.Audit;
using MyProject.Application.Identity.Constants;
using MyProject.Infrastructure.Features.Audit.Models;
using MyProject.Infrastructure.Features.Authentication.Extensions;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Identity.Services;
using MyProject.Infrastructure.Persistence.Options;
using Serilog;

namespace MyProject.Infrastructure.Persistence.Extensions;

/// <summary>
/// Extension methods for database initialization at startup - migrations, role seeding, and user seeding.
/// </summary>
public static class ApplicationBuilderExtensions
{
    /// <summary>
    /// Initializes the database: applies migrations (development only), seeds roles (always),
    /// and seeds users from configuration (always - env vars gate whether any users are seeded).
    /// Every step logs through the configured Serilog logger from DI, so the events follow
    /// <c>Serilog:MinimumLevel</c> and reach OpenTelemetry. The static Serilog logger is the
    /// console-only bootstrap logger, which does neither.
    /// </summary>
    /// <param name="appBuilder">The application builder.</param>
    public static async Task InitializeDatabaseAsync(this IApplicationBuilder appBuilder)
    {
        using var scope = appBuilder.ApplicationServices.CreateScope();
        var services = scope.ServiceProvider;
        var isDevelopment = services.GetRequiredService<IHostEnvironment>().IsDevelopment();
        var log = services.GetRequiredService<ILogger>().ForContext(typeof(ApplicationBuilderExtensions));

        if (isDevelopment)
        {
            await ApplyMigrationsAsync(services, log);
        }

        await SeedRolesAsync(
            services.GetRequiredService<RoleManager<ApplicationRole>>(),
            services.GetRequiredService<MyProjectDbContext>(),
            services.GetRequiredService<HybridCache>(),
            services.GetRequiredService<TimeProvider>(),
            log);
        await SeedUsersFromConfigurationAsync(services, log);
    }

    private static async Task ApplyMigrationsAsync(IServiceProvider serviceProvider, ILogger log)
    {
        var dbContext = serviceProvider.GetRequiredService<MyProjectDbContext>();
        await WaitForDatabaseAsync(dbContext, log);
        await dbContext.Database.MigrateAsync();
    }

    /// <summary>
    /// Blocks until PostgreSQL accepts connections. On first Aspire launch the container
    /// may report healthy before the server is fully ready. <see cref="DatabaseFacade.CanConnectAsync"/>
    /// returns <c>false</c> without logging errors, unlike <see cref="RelationalDatabaseFacadeExtensions.MigrateAsync"/>
    /// which logs at Error level on transient failures.
    /// </summary>
    /// <param name="dbContext">The database context whose connection is probed.</param>
    /// <param name="log">The logger to write to.</param>
    private static async Task WaitForDatabaseAsync(MyProjectDbContext dbContext, ILogger log)
    {
        const int maxAttempts = 30;

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            if (await dbContext.Database.CanConnectAsync())
            {
                return;
            }

            log.Information("Waiting for database to accept connections (attempt {Attempt}/{MaxAttempts})",
                attempt, maxAttempts);
            await Task.Delay(TimeSpan.FromSeconds(2));
        }

        throw new InvalidOperationException(
            $"Database did not become available after {maxAttempts} attempts ({maxAttempts * 2}s).");
    }

    /// <summary>
    /// Upserts the built-in roles from <see cref="AppRoles.Definitions"/> and enforces the role
    /// scope invariants. In order:
    /// <list type="number">
    /// <item>validates the definitions (<see cref="ValidateRoleDefinitions"/>);</item>
    /// <item>aborts startup while a stored role's scope is not exactly one of the
    /// <see cref="RoleScope"/> names, before any role is read or written;</item>
    /// <item>creates missing roles with their metadata and converges the metadata of drifted
    /// roles (no writes on a converged database), rotating the holders' security stamps when a
    /// role's scope or grants-all flag changes;</item>
    /// <item>additively seeds missing default permission claims, so operator customizations are
    /// preserved;</item>
    /// <item>aborts startup while a stored tenant-scope role's rank is negative or not below every
    /// platform role's rank (<see cref="RoleRankRules"/>);</item>
    /// <item>aborts startup while a stored tenant-scope role is flagged to grant all permissions;</item>
    /// <item>revokes platform-scope permission claims stored on tenant-scope roles, the one
    /// exception to additive seeding.</item>
    /// </list>
    /// A failed role upsert aborts startup: running with wrong role metadata could strip every
    /// platform operator of the wildcard and lock all admins out.
    /// </summary>
    /// <param name="roleManager">The role manager, sharing <paramref name="dbContext"/>.</param>
    /// <param name="dbContext">The database context the roles are seeded in.</param>
    /// <param name="hybridCache">The cache whose user entries are evicted after stamp rotations.</param>
    /// <param name="timeProvider">The clock for the revocation audit events.</param>
    /// <param name="log">The logger to write to.</param>
    internal static async Task SeedRolesAsync(
        RoleManager<ApplicationRole> roleManager,
        MyProjectDbContext dbContext,
        HybridCache hybridCache,
        TimeProvider timeProvider,
        ILogger log)
    {
        ValidateRoleDefinitions(AppRoles.Definitions);
        await EnsureEveryRoleScopeIsKnownAsync(dbContext);

        foreach (var definition in AppRoles.Definitions)
        {
            var role = await roleManager.FindByNameAsync(definition.Name);

            if (role is null)
            {
                role = await CreateRoleAsync(roleManager, definition, log);
            }
            else if (HasMetadataDrift(role, definition))
            {
                role = await ConvergeRoleMetadataAsync(dbContext, hybridCache, role.Id, definition, log);
            }

            await SeedDefaultPermissionsAsync(roleManager, role, definition);
        }

        await EnsureEveryTenantRoleRankIsValidAsync(dbContext);
        await EnsureNoTenantRoleGrantsAllPermissionsAsync(dbContext);
        await RevokePlatformPermissionsFromTenantRolesAsync(dbContext, hybridCache, timeProvider, log);
    }

    /// <summary>
    /// Validates the invariants of the role definitions before seeding, throwing on the first
    /// violated rule:
    /// <list type="number">
    /// <item>no definition has a negative rank, which the role API never stores either;</item>
    /// <item>only platform-scope definitions grant all permissions, so a tenant administrator can
    /// never hold the wildcard;</item>
    /// <item>every platform-scope rank is above every tenant-scope rank, so no tenant role can
    /// manage a platform operator;</item>
    /// <item>tenant-scope definitions list no platform-scope default permissions, which a
    /// tenant-scope role could never grant;</item>
    /// <item>platform-scope definitions are system roles, so they cannot be renamed or deleted;</item>
    /// <item>platform-operator definitions (<see cref="RoleAuthorityRules.IsPlatformOperatorRole"/>)
    /// carry the highest rank of all definitions (a tie is allowed), so no other role, not even
    /// another platform-scope one, outranks an operator: the hierarchy checks alone guard who can
    /// lock, delete or demote an operator, and the lockout invariant (another operator can always
    /// reach the last one) relies on it.</item>
    /// </list>
    /// </summary>
    /// <param name="definitions">The role definitions to validate.</param>
    /// <exception cref="InvalidOperationException">A rule is violated; the message names the offending definitions.</exception>
    internal static void ValidateRoleDefinitions(IReadOnlyList<RoleDefinition> definitions)
    {
        ThrowIfAny(
            definitions.Where(d => d.Rank < 0).Select(d => d.Name),
            "Role ranks cannot be negative");

        ThrowIfAny(
            definitions.Where(d => d.GrantsAllPermissions && d.Scope != RoleScope.Platform).Select(d => d.Name),
            "Only platform-scope roles may grant all permissions");

        var platformDefinitions = definitions.Where(d => d.Scope == RoleScope.Platform).ToList();
        var tenantDefinitions = definitions.Where(d => d.Scope != RoleScope.Platform).ToList();

        if (platformDefinitions.Count > 0 && tenantDefinitions.Count > 0)
        {
            var highestTenantRank = tenantDefinitions.Max(d => d.Rank);
            ThrowIfAny(
                platformDefinitions.Where(d => d.Rank <= highestTenantRank).Select(d => d.Name),
                $"Platform-scope roles must rank above every tenant-scope role (highest tenant rank: {highestTenantRank})");
        }

        ThrowIfAny(
            tenantDefinitions
                .Where(d => d.DefaultPermissions.Any(p => AppPermissions.Platform.Contains(p, StringComparer.Ordinal)))
                .Select(d => d.Name),
            "Tenant-scope roles cannot have platform-scope default permissions");

        ThrowIfAny(
            platformDefinitions.Where(d => !d.IsSystem).Select(d => d.Name),
            "Platform-scope roles must be system roles");

        if (definitions.Count > 0)
        {
            var highestRank = definitions.Max(d => d.Rank);
            ThrowIfAny(
                definitions
                    .Where(d => RoleAuthorityRules.IsPlatformOperatorRole(d.Scope, d.GrantsAllPermissions)
                                && d.Rank != highestRank)
                    .Select(d => d.Name),
                $"Platform-operator roles must carry the highest rank of all roles ({highestRank})");
        }

        static void ThrowIfAny(IEnumerable<string> offendingRoles, string rule)
        {
            var offending = offendingRoles.ToList();
            if (offending.Count > 0)
            {
                throw new InvalidOperationException(
                    $"Invalid role definitions. {rule}: {string.Join(", ", offending)}.");
            }
        }
    }

    /// <summary>
    /// Creates a missing built-in role with its metadata. A new role has no holders, so no
    /// security stamps need rotating.
    /// </summary>
    /// <returns>The created role.</returns>
    private static async Task<ApplicationRole> CreateRoleAsync(
        RoleManager<ApplicationRole> roleManager,
        RoleDefinition definition,
        ILogger log)
    {
        var role = new ApplicationRole
        {
            Name = definition.Name,
            Description = definition.Description,
            IsSystem = definition.IsSystem,
            Rank = definition.Rank,
            Scope = definition.Scope,
            GrantsAllPermissions = definition.GrantsAllPermissions
        };

        var createResult = await roleManager.CreateAsync(role);
        if (!createResult.Succeeded)
        {
            var errors = string.Join("; ", createResult.Errors.Select(e => e.Code));
            throw new InvalidOperationException(
                $"Seeding failed to create role '{definition.Name}': {errors}");
        }

        log.Information("Seed: created role {RoleName}", definition.Name);
        return role;
    }

    /// <summary>
    /// Whether a stored role's metadata columns differ from its definition. Description is
    /// deliberately excluded: it is seeded only on create, because operators may edit a system
    /// role's description at runtime and seeding must not revert that.
    /// </summary>
    private static bool HasMetadataDrift(ApplicationRole role, RoleDefinition definition)
        => role.IsSystem != definition.IsSystem
           || role.Rank != definition.Rank
           || role.Scope != definition.Scope
           || role.GrantsAllPermissions != definition.GrantsAllPermissions;

    /// <summary>
    /// Converges a drifted role's metadata columns to its definition. When the scope or the
    /// grants-all flag changes, in either direction, what the role grants changes (for example
    /// the first run after the scope column was added turns the existing <c>Superuser</c> row from
    /// tenant scope into the platform operator role), so the holders' security stamps are rotated
    /// in the same transaction: their access tokens carry the old permissions, and the frontend
    /// silently refreshes them. A change of only the rank or the system flag rotates nothing: the
    /// rank is in no token or cache entry, every check resolves it from the database per request.
    /// <para>
    /// The update is committed through <see cref="SecurityStampRotationExtensions.CommitRoleChangeAsync"/>:
    /// every attempt re-reads the role from a clean change tracker, a holder written concurrently
    /// (a failed sign-in) only makes its chunk of holders be read and saved again, a role row
    /// written concurrently (another instance converging the same role) makes the update retry
    /// from fresh rows, and startup aborts, naming the role, only when every attempt conflicts.
    /// The holders' cached stamps are evicted only after the commit. The returned role
    /// is the instance the context tracks after the commit: later Identity writes for the role must
    /// use it, because writing a stale instance would revert the converged columns.
    /// </para>
    /// </summary>
    /// <returns>The converged role, tracked by <paramref name="dbContext"/>.</returns>
    /// <exception cref="InvalidOperationException">Every attempt conflicted with a concurrent change.</exception>
    private static async Task<ApplicationRole> ConvergeRoleMetadataAsync(
        MyProjectDbContext dbContext,
        HybridCache hybridCache,
        Guid roleId,
        RoleDefinition definition,
        ILogger log)
    {
        ApplicationRole role;
        IReadOnlyList<Guid> rotatedUserIds;
        try
        {
            (role, rotatedUserIds) = await dbContext.CommitRoleChangeAsync(async () =>
            {
                var storedRole = await dbContext.Roles.SingleAsync(r => r.Id == roleId);
                var grantsChanged = storedRole.Scope != definition.Scope
                                    || storedRole.GrantsAllPermissions != definition.GrantsAllPermissions;

                storedRole.IsSystem = definition.IsSystem;
                storedRole.Rank = definition.Rank;
                storedRole.Scope = definition.Scope;
                storedRole.GrantsAllPermissions = definition.GrantsAllPermissions;
                // Mirrors Identity's role update, so a concurrent edit with the old stamp fails
                storedRole.ConcurrencyStamp = Guid.NewGuid().ToString();

                var rotated = grantsChanged
                    ? await dbContext.RotateRoleHolderStampsAsync(roleId, CancellationToken.None)
                    : [];

                return (storedRole, rotated);
            }, CancellationToken.None);
        }
        catch (DbUpdateConcurrencyException exception)
        {
            throw new InvalidOperationException(
                $"Seeding failed to update metadata for role '{definition.Name}': the role or its users " +
                "kept changing concurrently. Restart the application to retry.", exception);
        }

        await hybridCache.EvictUserAuthCachesAsync(rotatedUserIds);

        log.Information("Seed: updated metadata for role {RoleName}", definition.Name);
        if (rotatedUserIds.Count > 0)
        {
            log.Information("Seed: rotated security stamps for {UserCount} user(s) in role '{RoleId}'",
                rotatedUserIds.Count, roleId);
        }

        return role;
    }

    /// <summary>
    /// Adds missing default permission claims for a role. Additive: permissions granted by
    /// operators at runtime are never removed here (see
    /// <see cref="RevokePlatformPermissionsFromTenantRolesAsync"/> for the one exception).
    /// </summary>
    private static async Task SeedDefaultPermissionsAsync(
        RoleManager<ApplicationRole> roleManager,
        ApplicationRole role,
        RoleDefinition definition)
    {
        if (definition.DefaultPermissions.Count == 0)
        {
            return;
        }

        var existingClaims = await roleManager.GetClaimsAsync(role);
        var existingPermissions = existingClaims
            .Where(c => c.Type == AppPermissions.ClaimType)
            .Select(c => c.Value)
            .ToHashSet(StringComparer.Ordinal);

        foreach (var permission in definition.DefaultPermissions)
        {
            if (!existingPermissions.Contains(permission))
            {
                await roleManager.AddClaimAsync(role, new Claim(AppPermissions.ClaimType, permission));
            }
        }
    }

    /// <summary>
    /// Aborts startup while a stored role's scope is anything but exactly <c>'Tenant'</c> or
    /// <c>'Platform'</c>, such as a manual edit or a value written by a newer version before a
    /// downgrade. EF throws reading an unknown name, so every request that loads such a role
    /// (sign-in, token refresh, the role list) would fail; and the values EF does read (a number,
    /// another letter case, an empty string) can mean something else in C# than in the SQL checks,
    /// which compare the exact names. Runs before any other role is read or written, so the message
    /// names a broken built-in role too, and <see cref="RolesWithUnknownScope"/> compares the stored
    /// text in SQL, so this check never reads the broken value itself.
    /// </summary>
    /// <exception cref="InvalidOperationException">A role stores an unknown scope; the message names it.</exception>
    private static async Task EnsureEveryRoleScopeIsKnownAsync(MyProjectDbContext dbContext)
    {
        var offending = await RolesWithUnknownScope(dbContext).ToListAsync();

        if (offending.Count > 0)
        {
            throw new InvalidOperationException(
                "Every role must store Scope as exactly 'Tenant' or 'Platform', but these roles store " +
                $"another value: {string.Join(", ", offending.Select(name => $"'{name}'"))}. Set Scope to " +
                "'Tenant' on these roles (the seeder then converges built-in roles to their defined scope) " +
                "before starting the application.");
        }
    }

    /// <summary>
    /// The names of the roles whose stored scope is neither <see cref="RoleScope.Tenant"/> nor
    /// <see cref="RoleScope.Platform"/>. On a relational provider the filter compares the stored
    /// text with the two names and only the name is selected, so the query never converts a stored
    /// scope back to <see cref="RoleScope"/>.
    /// </summary>
    internal static IQueryable<string?> RolesWithUnknownScope(MyProjectDbContext dbContext)
        => dbContext.Roles
            .AsNoTracking()
            .Where(r => r.Scope != RoleScope.Tenant && r.Scope != RoleScope.Platform)
            .Select(r => r.Name);

    /// <summary>
    /// Aborts startup while a stored tenant-scope role's rank is outside the range
    /// <see cref="RoleRankRules.IsValidTenantRank(int)"/> allows: negative, or at or above the lowest
    /// platform role rank. The role API never stores such a rank, so the row comes from a manual
    /// database edit. Platform roles must outrank every tenant role (a higher tenant rank would let
    /// its holders manage a platform operator), and a negative rank is outside the range the API
    /// accepts. Runs after the upserts, so the built-in roles already carry their defined rank (an upgraded database turns
    /// the old 3/2/1 ranks into the gapped ones before this check).
    /// </summary>
    /// <exception cref="InvalidOperationException">A tenant-scope role stores an out-of-range rank; the message names it.</exception>
    private static async Task EnsureEveryTenantRoleRankIsValidAsync(MyProjectDbContext dbContext)
    {
        // Anything but Platform counts as tenant scope, failing closed. The roles table is small,
        // so the range is checked in memory through the one rule the role API uses too.
        var tenantRoles = await dbContext.Roles
            .AsNoTracking()
            .Where(r => r.Scope != RoleScope.Platform)
            .Select(r => new { r.Name, r.Rank })
            .ToListAsync();
        var offending = tenantRoles.Where(r => !RoleRankRules.IsValidTenantRank(r.Rank)).ToList();

        if (offending.Count > 0)
        {
            throw new InvalidOperationException(
                "Tenant-scope roles must store a rank of at least 0 and below " +
                $"{RoleRankRules.TenantRankCeiling} (the lowest platform role rank), but these roles do not: " +
                $"{string.Join(", ", offending.Select(r => $"'{r.Name}' ({r.Rank})"))}. Set Rank on these " +
                "roles to a value in that range before starting the application.");
        }
    }

    /// <summary>
    /// Aborts startup while a stored role is flagged to grant all permissions without being
    /// platform-scope. Such a flag grants nothing (<see cref="RoleAuthorityRules"/> fails closed),
    /// so the role is not a platform operator, but the row contradicts the rule that only
    /// platform-scope roles grant everything (a manual edit or a pre-scope custom role) and must be
    /// fixed deliberately in the database: clear the flag or delete the role. Runs after the
    /// upserts, so the built-in roles are already converged.
    /// </summary>
    /// <exception cref="InvalidOperationException">A tenant-scope role grants all permissions; the message names it.</exception>
    private static async Task EnsureNoTenantRoleGrantsAllPermissionsAsync(MyProjectDbContext dbContext)
    {
        // Anything but Platform counts as tenant scope, failing closed
        var offending = await dbContext.Roles
            .AsNoTracking()
            .Where(r => r.GrantsAllPermissions && r.Scope != RoleScope.Platform)
            .Select(r => r.Name)
            .ToListAsync();

        if (offending.Count > 0)
        {
            throw new InvalidOperationException(
                "Only platform-scope roles may grant all permissions, but these tenant-scope roles are " +
                $"flagged to: {string.Join(", ", offending.Select(name => $"'{name}'"))}. Clear " +
                "GrantsAllPermissions on these roles (or delete them) before starting the application.");
        }
    }

    /// <summary>
    /// Revokes platform-scope permission claims stored on tenant-scope roles, the one exception
    /// to additive seeding. Such claims were granted before roles had a scope. This version never
    /// honors them (<see cref="RolePermissionPolicy.Effective"/> drops them at every reader), but
    /// access tokens issued before the upgrade still carry them, so their holders' security stamps
    /// are rotated, and the claims must not linger in the database. In one transaction the claims
    /// are deleted, the holders' security stamps rotated, and one
    /// <see cref="AuditActions.SystemRevokePlatformPermissions"/> event per role recorded (no
    /// acting user; metadata names the role and the revoked permissions). The audit events share
    /// the transaction, so a revocation is never committed without its audit trail. The
    /// transaction is committed through <see cref="SecurityStampRotationExtensions.CommitRoleChangeAsync"/>:
    /// every attempt re-reads the claims, a holder written concurrently (a failed sign-in) only
    /// makes its chunk of holders be read and saved again, a claim written concurrently (another
    /// instance revoking the same claims) makes the revocation retry from fresh rows, and startup
    /// aborts, naming the roles, only when every attempt conflicts. After the commit the holders' cached
    /// stamps are evicted and one Warning per role is logged with the role id and the permission
    /// names. Idempotent: detection runs first, so a database without such claims (every boot
    /// after the revocation) is not written to.
    /// </summary>
    /// <param name="dbContext">The database context the claims are revoked in.</param>
    /// <param name="hybridCache">The cache whose user entries are evicted after the commit.</param>
    /// <param name="timeProvider">The clock for the audit events.</param>
    /// <param name="log">The logger to write to.</param>
    /// <exception cref="InvalidOperationException">Every attempt conflicted with a concurrent change.</exception>
    private static async Task RevokePlatformPermissionsFromTenantRolesAsync(
        MyProjectDbContext dbContext,
        HybridCache hybridCache,
        TimeProvider timeProvider,
        ILogger log)
    {
        if (!await PlatformClaimsOnTenantRoles(dbContext).AnyAsync())
        {
            return;
        }

        // The revocations of the latest attempt, so a failure can name the roles
        IReadOnlyList<PlatformPermissionRevocation> revocations = [];
        IReadOnlyList<Guid> rotatedUserIds;
        try
        {
            rotatedUserIds = await dbContext.CommitRoleChangeAsync(async () =>
            {
                var claims = await PlatformClaimsOnTenantRoles(dbContext).ToListAsync();
                var roleIds = claims.Select(c => c.RoleId).Distinct().ToList();
                var roleNames = await dbContext.Roles
                    .Where(r => roleIds.Contains(r.Id))
                    .ToDictionaryAsync(r => r.Id, r => r.Name);

                revocations = claims
                    .GroupBy(c => c.RoleId)
                    .Select(g => new PlatformPermissionRevocation(
                        g.Key,
                        roleNames.GetValueOrDefault(g.Key),
                        g.Select(c => c.ClaimValue).OfType<string>()
                            .Distinct(StringComparer.Ordinal)
                            .Order(StringComparer.Ordinal)
                            .ToList()))
                    .ToList();

                dbContext.RoleClaims.RemoveRange(claims);

                var rotated = new List<Guid>();
                var now = timeProvider.GetUtcNow().UtcDateTime;
                foreach (var revocation in revocations)
                {
                    rotated.AddRange(await dbContext.RotateRoleHolderStampsAsync(revocation.RoleId, CancellationToken.None));

                    dbContext.AuditEvents.Add(new AuditEvent
                    {
                        Id = Guid.NewGuid(),
                        UserId = null,
                        Action = AuditActions.SystemRevokePlatformPermissions,
                        TargetEntityType = AuditTargetTypes.Role,
                        TargetEntityId = revocation.RoleId,
                        Metadata = JsonSerializer.Serialize(new
                        {
                            role = revocation.RoleName,
                            permissions = revocation.Permissions
                        }),
                        CreatedAt = now
                    });
                }

                return rotated;
            }, CancellationToken.None);
        }
        catch (DbUpdateConcurrencyException exception)
        {
            throw new InvalidOperationException(
                "Seeding failed to revoke platform-scope permissions from the tenant-scope roles " +
                $"{string.Join(", ", revocations.Select(r => $"'{r.RoleName}'"))}: their claims or users " +
                "kept changing concurrently. Restart the application to retry.", exception);
        }

        await hybridCache.EvictUserAuthCachesAsync(rotatedUserIds);

        foreach (var revocation in revocations)
        {
            log.Warning(
                "Seed: revoked platform-scope permissions {Permissions} from tenant-scope role '{RoleId}': tenant-scope " +
                "roles cannot hold platform permissions, and its holders' security stamps were rotated",
                revocation.Permissions, revocation.RoleId);
        }
    }

    /// <summary>
    /// Platform-scope permission claims stored on roles that are not platform-scope. Anything but
    /// <see cref="RoleScope.Platform"/> counts as tenant scope, failing closed.
    /// </summary>
    private static IQueryable<IdentityRoleClaim<Guid>> PlatformClaimsOnTenantRoles(MyProjectDbContext dbContext)
    {
        var platformPermissions = AppPermissions.Platform;

        return dbContext.RoleClaims.Where(rc =>
            rc.ClaimType == AppPermissions.ClaimType
            && rc.ClaimValue != null
            && platformPermissions.Contains(rc.ClaimValue)
            && dbContext.Roles.Any(r => r.Id == rc.RoleId && r.Scope != RoleScope.Platform));
    }

    /// <summary>
    /// The platform-scope permissions revoked from one tenant-scope role.
    /// </summary>
    /// <param name="RoleId">The role the permissions were revoked from.</param>
    /// <param name="RoleName">The role's name, recorded in the audit event.</param>
    /// <param name="Permissions">The revoked permissions, distinct and in ordinal order.</param>
    private sealed record PlatformPermissionRevocation(Guid RoleId, string? RoleName, IReadOnlyList<string> Permissions);

    /// <summary>
    /// Seeds users from the <c>Seed:Users</c> configuration section.
    /// Each entry must have a non-empty Email, Password, and a valid Role.
    /// Incomplete or invalid entries are logged as warnings and skipped.
    /// Idempotent - an existing account whose user name equals the configured email keeps its
    /// password and profile; the only change is assigning the configured role when the account
    /// lacks it, its email is confirmed, and it has no pending invitation or administrative lock.
    /// </summary>
    /// <param name="serviceProvider">The startup scope's service provider.</param>
    /// <param name="log">The logger to write to.</param>
    private static async Task SeedUsersFromConfigurationAsync(IServiceProvider serviceProvider, ILogger log)
    {
        var configuration = serviceProvider.GetRequiredService<IConfiguration>();
        var seedOptions = configuration.GetSection(SeedOptions.SectionName).Get<SeedOptions>();

        if (seedOptions?.Users is not { Count: > 0 })
        {
            return;
        }

        var userManager = serviceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var validRoles = AppRoles.All.ToHashSet(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < seedOptions.Users.Count; i++)
        {
            var entry = seedOptions.Users[i];

            if (string.IsNullOrWhiteSpace(entry.Email) || string.IsNullOrWhiteSpace(entry.Password))
            {
                log.Warning("Seed:Users[{Index}] is missing Email or Password - skipping", i);
                continue;
            }

            if (!validRoles.Contains(entry.Role))
            {
                // The configured value is not logged: a mis-substituted deploy variable can put the
                // password or the email into the role slot. The index identifies the entry.
                log.Warning(
                    "Seed:Users[{Index}] has an invalid role - skipping. Valid roles: {ValidRoles}",
                    i, string.Join(", ", AppRoles.All));
                continue;
            }

            // Resolve the exact role name (case-insensitive match → canonical casing).
            var role = AppRoles.All.First(r => string.Equals(r, entry.Role, StringComparison.OrdinalIgnoreCase));

            await SeedUserAsync(userManager, serviceProvider.GetRequiredService<MyProjectDbContext>(), entry.Email, entry.Password, role, i, log);
        }
    }

    /// <summary>
    /// Creates a configured seed user and assigns the role. An existing user that lacks the role
    /// (for example after an earlier assignment failed) gets it only with confirmed email, no pending invitation and no administrative lock;
    /// otherwise a Warning is logged and the account is left untouched, because registration is
    /// anonymous and leaves the email unconfirmed, so anyone could have registered the configured
    /// email first. Failed Identity results (user creation or role assignment) are logged with the
    /// entry index and the error codes (never descriptions, which can embed the email) instead of
    /// thrown, so a bad seed entry cannot block startup.
    /// </summary>
    /// <param name="userManager">The user manager.</param>
    /// <param name="email">The seed user's email, also used as the username.</param>
    /// <param name="password">The seed user's password.</param>
    /// <param name="role">
    /// The canonical name of the role to assign. The role must exist: <see cref="SeedRolesAsync"/>
    /// creates every role in <see cref="AppRoles.Definitions"/> before users are seeded.
    /// </param>
    /// <param name="index">The entry's index in <c>Seed:Users</c>, for log correlation.</param>
    /// <param name="log">The logger to write to.</param>
    /// <param name="dbContext">The startup scope's database for administrative lock checks.</param>
    internal static async Task SeedUserAsync(
        UserManager<ApplicationUser> userManager,
        MyProjectDbContext dbContext,
        string email,
        string password,
        string role,
        int index,
        ILogger log)
    {
        var existing = await userManager.FindByNameAsync(email);
        if (existing is not null)
        {
            if (await userManager.IsInRoleAsync(existing, role))
            {
                log.Debug("Seed:Users[{Index}] already exists - skipping", index);
                return;
            }

            // Anyone can register the configured email, and registration leaves it unconfirmed, so
            // an unconfirmed account is never promoted (the admin API applies the same rule).
            if (!existing.EmailConfirmed)
            {
                log.Warning("Seed:Users[{Index}] exists as user '{TargetUserId}' without role {Role} but its email is not confirmed - skipping",
                    index, existing.Id, role);
                return;
            }

            if (existing.InvitedAt is not null
                || await dbContext.Set<AdministrativeLock>().AnyAsync(l => l.UserId == existing.Id))
            {
                log.Warning("Seed:Users[{Index}] cannot assign role {Role} to invited or administratively locked user '{TargetUserId}' - skipping",
                    index, role, existing.Id);
                return;
            }

            if (await TryAssignSeedRoleAsync(userManager, existing, role, index, log))
            {
                log.Information("Seed:Users[{Index}] existed as user '{TargetUserId}' without role {Role} - role assigned",
                    index, existing.Id, role);
            }

            return;
        }

        var user = new ApplicationUser { UserName = email, Email = email, EmailConfirmed = true };
        var result = await userManager.CreateAsync(user, password);

        if (!result.Succeeded)
        {
            // Identity error descriptions can embed the configured email - log codes only
            log.Error("Seed:Users[{Index}] failed to create the user: {ErrorCodes}",
                index, string.Join("; ", result.Errors.Select(e => e.Code)));
            return;
        }

        if (await TryAssignSeedRoleAsync(userManager, user, role, index, log))
        {
            log.Information("Seed:Users[{Index}] created as user '{TargetUserId}' with role {Role}", index, user.Id, role);
        }
    }

    /// <summary>
    /// Assigns <paramref name="role"/> to a seed user. A failed Identity result is logged as an Error
    /// with the entry index, the user ID and the error codes.
    /// </summary>
    /// <returns><c>true</c> when the role was assigned.</returns>
    private static async Task<bool> TryAssignSeedRoleAsync(
        UserManager<ApplicationUser> userManager,
        ApplicationUser user,
        string role,
        int index,
        ILogger log)
    {
        var result = await userManager.AddToRoleAsync(user, role);
        if (!result.Succeeded)
        {
            log.Error("Seed:Users[{Index}] failed to assign role {Role} to user '{TargetUserId}': {ErrorCodes}",
                index, role, user.Id, string.Join("; ", result.Errors.Select(e => e.Code)));
            return false;
        }

        return true;
    }
}
