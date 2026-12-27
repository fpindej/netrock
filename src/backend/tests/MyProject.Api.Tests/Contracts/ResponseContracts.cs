namespace MyProject.Api.Tests.Contracts;

// Shared
internal record CreatedContract(Guid Id);

// Auth
internal record AuthTokensResponse(string AccessToken, string RefreshToken, bool RequiresTwoFactor, string? ChallengeToken);
internal record TwoFactorSetupContract(string SharedKey, string AuthenticatorUri);
internal record TwoFactorVerifySetupContract(List<string> RecoveryCodes);
internal record ExternalChallengeContract(string AuthorizationUrl);
internal record ExternalCallbackContract(string? AccessToken, string? RefreshToken, bool IsNewUser, string Provider, bool IsLinkOnly);
internal record ExternalProviderContract(string Name, string DisplayName);

// Users
internal record UserMeResponse(Guid Id, string Username, string Email, string? FirstName, string? LastName,
    string? PhoneNumber, string? Bio, bool HasAvatar, List<string> Roles, List<string> Permissions,
    bool EmailConfirmed, bool TwoFactorEnabled);

// Admin - Users
internal record AdminUserResponse(Guid Id, string Username, string Email, string? FirstName, string? LastName,
    string? PhoneNumber, string? Bio, bool HasAvatar, List<string> Roles,
    bool EmailConfirmed, bool LockoutEnabled, DateTimeOffset? LockoutEnd, int AccessFailedCount, bool IsLockedOut,
    bool TwoFactorEnabled, bool RequiresOperatorRecovery, DateTime? CreatedAt);
internal record AdminUserListResponse(List<AdminUserResponse> Items, int TotalCount, int PageNumber, int PageSize,
    int TotalPages, bool HasPreviousPage, bool HasNextPage);

// Admin - Roles
internal record AdminRoleResponse(Guid Id, string Name, string? Description, bool IsSystem, int UserCount,
    int Rank, string Scope, bool GrantsAllPermissions, bool CanManage, bool CanEditDescription, bool HeldByCaller,
    string? LockReason, List<string> MissingPermissions);
internal record RoleDetailResponse(Guid Id, string Name, string? Description, bool IsSystem,
    List<string> Permissions, int UserCount, int Rank, string Scope, bool GrantsAllPermissions, bool CanManage,
    bool CanEditDescription, bool HeldByCaller, string? LockReason, List<string> MissingPermissions,
    RankRangeResponse? RankRange, bool? HasUnverifiedHolders, List<string> GrantablePermissions);
internal record RankRangeResponse(int Min, int Max, bool LimitedByCeiling);
internal record RoleReferenceResponse(Guid Id, string Name);
internal record CallerRoleAuthorityResponse(int Rank, List<RoleReferenceResponse> HighestRoles, bool CanManageRoles,
    RankRangeResponse? NewRoleRankRange, int? TenantRankCeiling);
internal record RolePlacementsResponse(Guid RoleId, int CurrentRank, List<RolePlacementOptionResponse> Options);
internal record RolePlacementOptionResponse(Guid? AnchorRoleId, string? AnchorRoleName, string Placement, bool CanPlace,
    string? LockReason, bool IsCurrent, int RespacedRoleCount);
internal record RolePositionResponse(int Rank, List<Guid> RespacedRoleIds);

// Admin - Platform operator recovery
internal record LockedPlatformOperatorResponse(Guid UserId, Guid LockId, DateTime LockedAt);

// Admin - User role assignment
internal record UserRoleAssignmentResponse(string Relation, int CallerRank, int TargetRank,
    List<RoleReferenceResponse> CallerHighestRoles, List<RoleReferenceResponse> TargetHighestRoles, bool CanManage,
    bool CanAssignRoles, bool CanManageTwoFactor, bool CanViewAuditTrail, List<AssignedRoleResponse> CurrentRoles, List<AssignableRoleResponse> AssignableRoles);
internal record AssignedRoleResponse(Guid Id, string Name, int Rank, string Scope, bool IsSystem, bool CanRemove,
    string? LockReason);
internal record AssignableRoleResponse(Guid Id, string Name, int Rank, string Scope, bool IsSystem, bool CanAssign,
    string? LockReason, List<string> MissingPermissions);
internal record PermissionGroupResponse(string Category, string Scope, List<string> Permissions);

// Jobs
internal record RecurringJobResponse(string Id, string Cron, DateTimeOffset? NextExecution,
    DateTimeOffset? LastExecution, string? LastStatus, string LastRunOutcome, DateTimeOffset? NextRetryAt,
    bool IsPaused, DateTimeOffset? CreatedAt);
internal record RecurringJobDetailResponse(string Id, string Cron, DateTimeOffset? NextExecution,
    DateTimeOffset? LastExecution, string? LastStatus, string LastRunOutcome, DateTimeOffset? NextRetryAt,
    bool IsPaused, DateTimeOffset? CreatedAt,
    List<JobExecutionResponse> ExecutionHistory);
internal record JobExecutionResponse(string JobId, string Status, DateTimeOffset? StartedAt,
    TimeSpan? Duration, string? Error);

// Admin - OAuth Providers
internal record OAuthProviderConfigContract(string Provider, string DisplayName, bool IsEnabled,
    string? ClientId, bool HasClientSecret, string Source, DateTime? UpdatedAt, Guid? UpdatedBy, string Version);
internal record OAuthProviderDependentUsersContract(int Count);

// Audit
internal record AuditEventContract(Guid Id, Guid? UserId, string Action, string? TargetEntityType,
    Guid? TargetEntityId, string? Metadata, DateTime CreatedAt);
internal record ListAuditEventsContract(List<AuditEventContract> Items, int TotalCount, int PageNumber,
    int PageSize, int TotalPages, bool HasPreviousPage, bool HasNextPage);

internal record AssistantStatusContract(bool IsAvailable, string? Model);
internal record AssistantAnswerContract(string Answer, string Model);
internal record AssistantSettingsContract(bool IsEnabled, string Availability, string? Model, DateTime? UpdatedAt);

// Admin - Workspace support
internal record WorkspaceSupportReceiptContract(Guid Id, Guid TenantId, DateTime ExpiresAt);
internal record WorkspaceSupportGrantContract(Guid Id, Guid OperatorUserId, Guid TenantId, string Reason,
    DateTime StartedAt, DateTime ExpiresAt, bool CanInspect);
internal record WorkspaceSupportDiagnosticsContract(Guid GrantId, Guid TenantId, string Name, string Status,
    DateTime ExpiresAt, int MemberCount, int SuspendedMemberCount, int OwnerCount, int SuspendedOwnerCount,
    int RecoverableOwnerCount);

// Workspace audit
internal record WorkspaceAuditContract(Guid TenantId, Guid MembershipId, int TotalCount, int PageNumber, int PageSize,
    List<WorkspaceAuditEventContract> Items);
internal record WorkspaceAuditEventContract(string Action, DateTime OccurredAt, Guid ActorMembershipId, string? TargetType,
    Guid? TargetId);
