using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;
using MyProject.Application.Tenancy;
using MyProject.Application.Tenancy.Audit;
using MyProject.Application.Tenancy.Invitations;
using MyProject.Application.Tenancy.Members;
using MyProject.Application.Tenancy.Roles;
using MyProject.Infrastructure.Tenancy.Audit;
using MyProject.Infrastructure.Tenancy.Directory;
using MyProject.Infrastructure.Tenancy.Invitations;
using MyProject.Infrastructure.Tenancy.Members;
using MyProject.Infrastructure.Tenancy.Roles;
using MyProject.Infrastructure.Tenancy.Support;

namespace MyProject.Infrastructure.Tenancy.Extensions;

/// <summary>
/// Extension methods for registering the tenant context.
/// </summary>
public static class ServiceCollectionExtensions
{
    extension(IServiceCollection services)
    {
        /// <summary>
        /// Registers the scoped <see cref="ITenantContext"/>. Only the read-only contract is
        /// registered; the internal scope setter is intentionally not resolvable from DI.
        /// Also registers the request-local workspace admission and the handler for
        /// <see cref="WorkspacePermissionRequirement"/>, scoped so it reads this request's admission.
        /// </summary>
        /// <returns>The service collection for chaining.</returns>
        public IServiceCollection AddTenantContext()
        {
            services.AddScoped<ITenantContext, TenantContext>();
            services.AddScoped<IWorkspaceDirectory, WorkspaceDirectory>();
            services.AddScoped<WorkspaceAdmission>();
            services.AddScoped<IWorkspaceSettings, WorkspaceRenameService>();
            services.AddScoped<IWorkspaceProvisioning, WorkspaceProvisioningService>();
            services.AddScoped<IWorkspaceSupportGrants, WorkspaceSupportGrantService>();
            services.AddScoped<IWorkspaceOwnershipTransfer, WorkspaceOwnershipTransferService>();
            services.AddScoped<IWorkspaceInvitations, WorkspaceInvitationService>();
            services.AddScoped<IWorkspaceMembers, WorkspaceMemberService>();
            services.AddScoped<IWorkspaceRoles, WorkspaceRoleService>();
            services.AddScoped<IWorkspaceAuditLog, WorkspaceAuditLogService>();
            services.AddScoped<IWorkspaceAccess>(sp => sp.GetRequiredService<WorkspaceAdmission>());
            services.AddScoped<IAuthorizationHandler, WorkspacePermissionAuthorizationHandler>();
            return services;
        }
    }
}
