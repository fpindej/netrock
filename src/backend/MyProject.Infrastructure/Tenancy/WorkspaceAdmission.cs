using MyProject.Application.Tenancy;
using MyProject.Infrastructure.Tenancy.Directory;

namespace MyProject.Infrastructure.Tenancy;

/// <summary>
/// Request-local result of workspace admission. Bound once by the request scope middleware, after it
/// has verified the active membership, and used by workspace authorization and the
/// current member's display projection. Never copy these grants into account claims or caches.
/// <para>
/// This is a request entry check. Every workspace write must read the authority again inside its
/// transaction after acquiring the required locks, because the membership can change mid-request.
/// </para>
/// </summary>
internal sealed class WorkspaceAdmission : IWorkspaceAccess
{
    /// <summary>The admitted member's authority, or null outside an admitted workspace request.</summary>
    public WorkspaceAuthority? Authority { get; private set; }

    /// <inheritdoc />
    public WorkspaceAccess? ForMember(Guid tenantId, Guid userId) =>
        Authority is { } authority && authority.TenantId == tenantId && authority.UserId == userId
            ? authority.ToAccess()
            : null;

    /// <summary>Binds the authority once per request.</summary>
    /// <param name="authority">The authority read for the route's workspace and the authenticated account.</param>
    /// <exception cref="InvalidOperationException">Thrown when the request was already admitted.</exception>
    public void Bind(WorkspaceAuthority authority)
    {
        if (Authority is not null)
        {
            throw new InvalidOperationException("The workspace of this request has already been admitted.");
        }

        Authority = authority;
    }
}
