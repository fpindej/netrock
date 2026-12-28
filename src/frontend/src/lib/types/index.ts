import type { components } from '#lib/api/v1';

/**
 * Shared type aliases for commonly used API types.
 * Centralizes type definitions to avoid repetition across components.
 */
export type WorkspaceInvitation = components['schemas']['ReceivedWorkspaceInvitationResponse'];
export type OwnerOffer = components['schemas']['OwnershipOfferResponse'];
export type WorkspaceTransferReview = components['schemas']['OwnershipTransferResponse'];
export type PendingWorkspaceInvitation =
	components['schemas']['PendingWorkspaceInvitationResponse'];
export type WorkspaceAudit = components['schemas']['WorkspaceAuditResponse'];
export type WorkspaceMembers = components['schemas']['WorkspaceMembersResponse'];
export type WorkspaceCatalog = components['schemas']['WorkspaceCatalogResponse'];
export type WorkspaceSupportGrant = components['schemas']['WorkspaceSupportGrantResponse'];
export type WorkspaceDiagnosticSummary =
	components['schemas']['WorkspaceSupportDiagnosticsResponse'];
export type WorkspaceEntry = components['schemas']['WorkspaceEntryResponse'];
export type WorkspaceMember = components['schemas']['WorkspaceMemberResponse'];
export type WorkspaceAssistantPolicy = components['schemas']['AssistantWorkspacePolicyResponse'];
export type WorkspaceRoles = components['schemas']['WorkspaceRolesResponse'];
export type WorkspaceRole = components['schemas']['WorkspaceRoleResponse'];
export type WorkspaceAccess = components['schemas']['WorkspaceAccessResponse'];
type DirectoryEntry = components['schemas']['WorkspaceDestinationResponse'];
export type WorkspaceDestination = Pick<DirectoryEntry, 'tenantId' | 'name'> &
	Partial<Pick<DirectoryEntry, 'isSingleWorkspace'>>;
export type User = components['schemas']['UserResponse'];
export type UserSessions = components['schemas']['UserSessionsResponse'];
export type AdminUserPage = components['schemas']['ListUsersResponse'];
export type AdminUser = components['schemas']['AdminUserResponse'];
export type OperatorRecovery =
	components['schemas']['LockedPlatformOperatorResponse'] | 'signIn' | 'unavailable';
export type AdminRole = components['schemas']['AdminRoleResponse'];
export type RoleScope = components['schemas']['RoleScope'];
export type RoleLockReason = components['schemas']['RoleLockReason'];
export type CallerRoleAuthority = components['schemas']['CallerRoleAuthorityResponse'];
export type RolePlacementOption = components['schemas']['RolePlacementOptionResponse'];
export type RolePlacementLockReason = components['schemas']['RolePlacementLockReason'];
export type UserRoleAssignment = components['schemas']['UserRoleAssignmentResponse'];
export type UserHierarchyRelation = components['schemas']['UserHierarchyRelation'];
export type AssignedRole = components['schemas']['AssignedRoleResponse'];
export type AssignableRole = components['schemas']['AssignableRoleResponse'];
export type RoleAssignmentLockReason = components['schemas']['RoleAssignmentLockReason'];
export type CreateRoleRequest = components['schemas']['CreateRoleRequest'];
export type UpdateRoleRequest = components['schemas']['UpdateRoleRequest'];
export type PermissionGroup = components['schemas']['PermissionGroupResponse'];
export type AuditEvent = components['schemas']['AuditEventResponse'];
export type AuditEventPage = components['schemas']['ListAuditEventsResponse'];
export type Job = components['schemas']['RecurringJobResponse'];
export type JobDetail = components['schemas']['RecurringJobDetailResponse'];
export type JobRunOutcome = components['schemas']['JobRunOutcome'];
export type JobExecution = components['schemas']['JobExecutionResponse'];
export type OAuthProviderConfig = components['schemas']['OAuthProviderConfigResponse'];
export type AssistantStatus = components['schemas']['AssistantStatusResponse'];
export type AssistantConversation = components['schemas']['AssistantConversationResponse'];
export type AssistantSettings = components['schemas']['AssistantSettingsResponse'];
export type AssistantAvailability = components['schemas']['AssistantAvailability'];
