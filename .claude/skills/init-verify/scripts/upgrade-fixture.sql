-- Populated v2.6.3 fixture for upgrade-verify.sh. Synthetic data only: no real person, no
-- usable password hash, token or key. Columns follow the Initial migration that init generates
-- from v2.6.3. The built-in roles carry the names, descriptions, ranks, scopes and default
-- permissions of the v2.6.3 AppRoles definitions that its startup seeder writes.
BEGIN;

INSERT INTO auth."Roles" ("Id", "Name", "NormalizedName", "Description", "System", "Rank", "Scope", "GrantsAllPermissions", "ConcurrencyStamp") VALUES
    ('00000000-0000-4000-8000-000000000101', 'Superuser', 'SUPERUSER', 'Full access to every feature. Permissions are implicit and cannot be edited.', TRUE, 300, 'Platform', TRUE, 'stamp-r1'),
    ('00000000-0000-4000-8000-000000000102', 'Admin', 'ADMIN', 'User and role administration with explicitly granted permissions.', TRUE, 200, 'Tenant', FALSE, 'stamp-r2'),
    ('00000000-0000-4000-8000-000000000103', 'User', 'USER', 'Standard account with access to personal features only.', TRUE, 100, 'Tenant', FALSE, 'stamp-r3'),
    ('00000000-0000-4000-8000-000000000104', 'Support', 'SUPPORT', 'Custom role created by an administrator.', FALSE, 120, 'Tenant', FALSE, 'stamp-r4'),
    ('00000000-0000-4000-8000-000000000105', 'Unranked', 'UNRANKED', 'Custom role left at the default rank.', FALSE, 0, 'Tenant', FALSE, 'stamp-r5');

INSERT INTO auth."RoleClaims" ("RoleId", "ClaimType", "ClaimValue") VALUES
    ('00000000-0000-4000-8000-000000000102', 'permission', 'users.view'),
    ('00000000-0000-4000-8000-000000000102', 'permission', 'users.manage'),
    ('00000000-0000-4000-8000-000000000102', 'permission', 'users.assign_roles'),
    ('00000000-0000-4000-8000-000000000102', 'permission', 'roles.view'),
    ('00000000-0000-4000-8000-000000000104', 'permission', 'users.view'),
    ('00000000-0000-4000-8000-000000000104', 'permission', 'users.view_pii'),
    ('00000000-0000-4000-8000-000000000104', 'permission', 'assistant.use');

-- One row per account shape: operator, admin, custom role, plain, legacy (no CreatedAt),
-- invited (no password yet), locked out, two-factor with an external login, and no role at all.
INSERT INTO auth."Users" ("Id", "UserName", "NormalizedUserName", "Email", "NormalizedEmail", "EmailConfirmed", "PasswordHash", "SecurityStamp", "ConcurrencyStamp", "FirstName", "LastName", "Bio", "HasAvatar", "CreatedAt", "InvitedAt", "PhoneNumber", "PhoneNumberConfirmed", "TwoFactorEnabled", "LockoutEnd", "LockoutEnabled", "AccessFailedCount") VALUES
    ('00000000-0000-4000-8000-000000000201', 'operator@example.test', 'OPERATOR@EXAMPLE.TEST', 'operator@example.test', 'OPERATOR@EXAMPLE.TEST', TRUE, 'synthetic-hash-1', 'SECSTAMP1', 'stamp-u1', 'Olive', 'Operator', NULL, FALSE, '2025-01-02 10:00:00+00', NULL, NULL, FALSE, FALSE, NULL, TRUE, 0),
    ('00000000-0000-4000-8000-000000000202', 'admin@example.test', 'ADMIN@EXAMPLE.TEST', 'admin@example.test', 'ADMIN@EXAMPLE.TEST', TRUE, 'synthetic-hash-2', 'SECSTAMP2', 'stamp-u2', 'Ada', 'Admin', 'Runs the team.', TRUE, '2025-02-03 11:00:00+00', NULL, '+10000000002', TRUE, FALSE, NULL, TRUE, 0),
    ('00000000-0000-4000-8000-000000000203', 'support@example.test', 'SUPPORT@EXAMPLE.TEST', 'support@example.test', 'SUPPORT@EXAMPLE.TEST', TRUE, 'synthetic-hash-3', 'SECSTAMP3', 'stamp-u3', 'Sam', 'Support', NULL, FALSE, '2025-03-04 12:00:00+00', NULL, NULL, FALSE, FALSE, NULL, TRUE, 1),
    ('00000000-0000-4000-8000-000000000204', 'user@example.test', 'USER@EXAMPLE.TEST', 'user@example.test', 'USER@EXAMPLE.TEST', TRUE, 'synthetic-hash-4', 'SECSTAMP4', 'stamp-u4', 'Uma', 'User', NULL, FALSE, '2025-04-05 13:00:00+00', NULL, NULL, FALSE, FALSE, NULL, TRUE, 0),
    ('00000000-0000-4000-8000-000000000205', 'legacy@example.test', 'LEGACY@EXAMPLE.TEST', 'legacy@example.test', 'LEGACY@EXAMPLE.TEST', TRUE, 'synthetic-hash-5', 'SECSTAMP5', 'stamp-u5', NULL, NULL, NULL, FALSE, NULL, NULL, NULL, FALSE, FALSE, NULL, TRUE, 0),
    ('00000000-0000-4000-8000-000000000206', 'invited@example.test', 'INVITED@EXAMPLE.TEST', 'invited@example.test', 'INVITED@EXAMPLE.TEST', FALSE, NULL, 'SECSTAMP6', 'stamp-u6', NULL, NULL, NULL, FALSE, '2025-06-07 15:00:00+00', '2025-06-07 15:00:00+00', NULL, FALSE, FALSE, NULL, TRUE, 0),
    ('00000000-0000-4000-8000-000000000207', 'locked@example.test', 'LOCKED@EXAMPLE.TEST', 'locked@example.test', 'LOCKED@EXAMPLE.TEST', TRUE, 'synthetic-hash-7', 'SECSTAMP7', 'stamp-u7', NULL, NULL, NULL, FALSE, '2025-07-08 16:00:00+00', NULL, NULL, FALSE, FALSE, '9999-12-31 23:59:59+00', TRUE, 5),
    ('00000000-0000-4000-8000-000000000208', 'twofactor@example.test', 'TWOFACTOR@EXAMPLE.TEST', 'twofactor@example.test', 'TWOFACTOR@EXAMPLE.TEST', TRUE, 'synthetic-hash-8', 'SECSTAMP8', 'stamp-u8', NULL, NULL, NULL, FALSE, '2025-08-09 17:00:00+00', NULL, NULL, FALSE, TRUE, NULL, TRUE, 0),
    ('00000000-0000-4000-8000-000000000209', 'norole@example.test', 'NOROLE@EXAMPLE.TEST', 'norole@example.test', 'NOROLE@EXAMPLE.TEST', TRUE, 'synthetic-hash-9', 'SECSTAMP9', 'stamp-u9', NULL, NULL, NULL, FALSE, '2025-09-10 18:00:00+00', NULL, NULL, FALSE, FALSE, NULL, TRUE, 0);

INSERT INTO auth."UserRoles" ("UserId", "RoleId") VALUES
    ('00000000-0000-4000-8000-000000000201', '00000000-0000-4000-8000-000000000101'),
    ('00000000-0000-4000-8000-000000000202', '00000000-0000-4000-8000-000000000102'),
    ('00000000-0000-4000-8000-000000000202', '00000000-0000-4000-8000-000000000103'),
    ('00000000-0000-4000-8000-000000000203', '00000000-0000-4000-8000-000000000104'),
    ('00000000-0000-4000-8000-000000000203', '00000000-0000-4000-8000-000000000103'),
    ('00000000-0000-4000-8000-000000000204', '00000000-0000-4000-8000-000000000103'),
    ('00000000-0000-4000-8000-000000000205', '00000000-0000-4000-8000-000000000103'),
    ('00000000-0000-4000-8000-000000000205', '00000000-0000-4000-8000-000000000105'),
    ('00000000-0000-4000-8000-000000000206', '00000000-0000-4000-8000-000000000103'),
    ('00000000-0000-4000-8000-000000000207', '00000000-0000-4000-8000-000000000103'),
    ('00000000-0000-4000-8000-000000000208', '00000000-0000-4000-8000-000000000102');

INSERT INTO auth."UserClaims" ("UserId", "ClaimType", "ClaimValue") VALUES
    ('00000000-0000-4000-8000-000000000204', 'locale', 'cs');

INSERT INTO auth."UserLogins" ("LoginProvider", "ProviderKey", "ProviderDisplayName", "UserId") VALUES
    ('Google', 'synthetic-provider-key-8', 'Google', '00000000-0000-4000-8000-000000000208');

INSERT INTO auth."UserTokens" ("UserId", "LoginProvider", "Name", "Value") VALUES
    ('00000000-0000-4000-8000-000000000208', '[AspNetUserStore]', 'AuthenticatorKey', 'SYNTHETICAUTHKEY');

-- Refresh tokens: two legacy families without a session (SessionId NULL, as older upgrades left
-- them), one already rotated, and one current family with a session.
INSERT INTO auth."RefreshTokens" ("Id", "SessionId", "Token", "CreatedAt", "ExpiredAt", "Used", "UsedAt", "ReissueCount", "Invalidated", "Persistent", "UserId") VALUES
    ('00000000-0000-4000-8000-000000000301', NULL, 'synthetic-token-hash-1', '2025-10-01 08:00:00+00', '2099-10-01 08:00:00+00', FALSE, NULL, 0, FALSE, TRUE, '00000000-0000-4000-8000-000000000204'),
    ('00000000-0000-4000-8000-000000000302', NULL, 'synthetic-token-hash-2', '2025-10-02 08:00:00+00', '2099-10-02 08:00:00+00', TRUE, '2025-10-02 09:00:00+00', 1, FALSE, FALSE, '00000000-0000-4000-8000-000000000202'),
    ('00000000-0000-4000-8000-000000000303', NULL, 'synthetic-token-hash-3', '2025-10-02 09:00:00+00', '2099-10-02 09:00:00+00', FALSE, NULL, 0, FALSE, FALSE, '00000000-0000-4000-8000-000000000202'),
    ('00000000-0000-4000-8000-000000000304', '00000000-0000-4000-8000-000000000391', 'synthetic-token-hash-4', '2025-10-03 08:00:00+00', '2099-10-03 08:00:00+00', FALSE, NULL, 0, FALSE, FALSE, '00000000-0000-4000-8000-000000000201');

-- A pending invitation link and a pending email verification.
INSERT INTO auth."EmailTokens" ("Id", "Token", "IdentityToken", "Purpose", "CreatedAt", "ExpiresAt", "Used", "UserId") VALUES
    ('00000000-0000-4000-8000-000000000401', 'synthetic-email-token-1', 'synthetic-identity-token-1', 'PasswordReset', '2025-06-07 15:00:00+00', '2099-06-07 15:00:00+00', FALSE, '00000000-0000-4000-8000-000000000206'),
    ('00000000-0000-4000-8000-000000000402', 'synthetic-email-token-2', 'synthetic-identity-token-2', 'EmailVerification', '2025-06-07 15:00:00+00', '2099-06-07 15:00:00+00', FALSE, '00000000-0000-4000-8000-000000000204');

INSERT INTO auth."TwoFactorChallenges" ("Id", "Token", "UserId", "CreatedAt", "ExpiresAt", "Used", "RememberMe", "FailedAttempts") VALUES
    ('00000000-0000-4000-8000-000000000501', 'synthetic-2fa-challenge-1', '00000000-0000-4000-8000-000000000208', '2025-10-04 08:00:00+00', '2099-10-04 08:05:00+00', FALSE, TRUE, 1);

INSERT INTO auth."ExternalAuthStates" ("Id", "Token", "Provider", "RedirectUri", "UserId", "CreatedAt", "ExpiresAt", "Used") VALUES
    ('00000000-0000-4000-8000-000000000502', 'synthetic-oauth-state-1', 'Google', 'https://app.example.test/oauth/callback', NULL, '2025-10-04 08:00:00+00', '2099-10-04 08:10:00+00', FALSE);

INSERT INTO auth."ExternalProviderConfigs" ("Id", "Provider", "Enabled", "EncryptedClientId", "EncryptedClientSecret", "CreatedAt", "UpdatedAt", "UpdatedBy") VALUES
    ('00000000-0000-4000-8000-000000000601', 'Google', TRUE, 'synthetic-ciphertext-id', 'synthetic-ciphertext-secret', '2025-05-01 09:00:00+00', NULL, '00000000-0000-4000-8000-000000000201');

INSERT INTO auth."DataProtectionKeys" ("FriendlyName", "Xml") VALUES
    ('key-synthetic', '<key id="synthetic" />');

INSERT INTO audit."AuditEvents" ("Id", "UserId", "Action", "TargetEntityType", "TargetEntityId", "Metadata", "CreatedAt") VALUES
    ('00000000-0000-4000-8000-000000000701', '00000000-0000-4000-8000-000000000201', 'RoleCreated', 'Role', '00000000-0000-4000-8000-000000000104', '{"name": "Support"}', '2025-03-01 09:00:00+00'),
    ('00000000-0000-4000-8000-000000000702', '00000000-0000-4000-8000-000000000202', 'UserRoleAssigned', 'User', '00000000-0000-4000-8000-000000000203', NULL, '2025-03-04 12:05:00+00');

-- Jobs: one paused recurring job.
INSERT INTO hangfire.pausedjobs ("Id", "JobId", "OriginalCron", "PausedAt") VALUES
    ('00000000-0000-4000-8000-000000000801', 'expired-token-cleanup', '0 * * * *', '2025-10-05 08:00:00+00');

-- User content: assistant settings, a conversation with one exchange, a personal key and usage.
INSERT INTO "AssistantSettings" ("Id", "Enabled", "UpdatedAt", "UpdatedBy", "Provider", "Model", "Destination", "EncryptedKey", "OtherConnections", "UserLimit", "DeploymentLimit", "PersonalKeysEnabled", "Revision", "ConnectionRevision") VALUES
    (1, FALSE, '2025-05-02 09:00:00+00', '00000000-0000-4000-8000-000000000201', 'OpenAI', 'gpt-4.1-mini', NULL, 'synthetic-ciphertext-key', NULL, 20, 500, NULL, '00000000-0000-4000-8000-000000000901', '00000000-0000-4000-8000-000000000902');

INSERT INTO "AssistantConversations" ("Id", "UserId", "Slot", "EncryptedMetadata", "UpdatedAt", "TurnCount", "Revision") VALUES
    ('00000000-0000-4000-8000-000000000911', '00000000-0000-4000-8000-000000000203', 0, 'synthetic-ciphertext-meta', '2025-10-06 08:00:00+00', 1, '00000000-0000-4000-8000-000000000912');

INSERT INTO "AssistantExchanges" ("ConversationId", "Sequence", "EncryptedTurn") VALUES
    ('00000000-0000-4000-8000-000000000911', 0, 'synthetic-ciphertext-turn');

INSERT INTO "AssistantPersonalKeys" ("UserId", "Provider", "Revision", "EncryptedKey") VALUES
    ('00000000-0000-4000-8000-000000000203', 'OpenAI', '00000000-0000-4000-8000-000000000913', 'synthetic-ciphertext-personal');

INSERT INTO "AssistantUsage" ("Id", "Day", "Requests", "Revision", "UserId") VALUES
    ('00000000-0000-4000-8000-000000000921', '2025-10-06', 3, '00000000-0000-4000-8000-000000000922', '00000000-0000-4000-8000-000000000203');

INSERT INTO "AssistantActionApprovals" ("Id", "TokenHash", "UserId", "ScopeKind", "TenantId", "Operation", "JobId", "Paused", "ConnectionRevision", "CreatedAt", "ExpiresAt") VALUES
    ('00000000-0000-4000-8000-000000000931', 'synthetic-approval-hash', '00000000-0000-4000-8000-000000000201', 'SingleTenant', NULL, 'Resume', 'expired-token-cleanup', TRUE, '00000000-0000-4000-8000-000000000902', '2025-10-06 08:00:00+00', '2099-10-06 08:10:00+00');

COMMIT;
