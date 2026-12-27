---
description: Swap the S3-compatible file storage provider (AWS S3, Cloudflare R2, DigitalOcean Spaces, Backblaze B2) or remove file storage and avatars entirely - RustFS in the AppHost, FileStorage config, avatar upload endpoints and UI.
user-invocable: true
argument-hint: "[swap|remove]"
---

## Swap provider

No code change for most providers: `S3FileStorageService` speaks the standard S3 API. Set the `FileStorage__*` env vars on the API: `Endpoint`, `AccessKey`, `SecretKey`, `BucketName`, `UseSSL=true`, and `Region` (`auto` for R2, the region name for Spaces). Use an absolute HTTPS endpoint without embedded credentials. For an Aspire deployment supply `storage-endpoint`, `storage-bucket` and the secrets `storage-access-key` and `storage-secret-key`. The local RustFS parameters are for run mode only. The checklist lives in `docs/before-you-ship.md` (File storage).

Traps in `src/backend/MyProject.Infrastructure/Features/FileStorage/Extensions/ServiceCollectionExtensions.cs`:

- The client always uses `ForcePathStyle = true`, and `Region` maps to `AuthenticationRegion`.
- Checksums are `WHEN_REQUIRED` for broad S3-compatible support. On AWS S3, switch both `RequestChecksumCalculation` and `ResponseChecksumValidation` to `WHEN_SUPPORTED` in code. The `AWS_*_CHECKSUM_*` env vars do not override values set in code.
- The API creates the bucket itself on the first S3 health check or upload (`S3FileStorageService.EnsureBucketExistsAsync`). Pre-create it only when the provider's keys lack CreateBucket permission.

## Remove file storage

**AppHost** (`src/backend/MyProject.AppHost/`): in `Program.cs`, the RustFS `storage` resource, the `storage-*` parameters, `.WaitFor(storage)` and every `FileStorage__*` `WithEnvironment`; the `storage-*` entries under `Parameters` in its `appsettings.json`; the `CommunityToolkit.Aspire.Hosting.RustFs` `PackageReference` in the AppHost csproj and its `PackageVersion`.

**Backend:**
- `Application/Features/FileStorage/`, `Application/Features/Avatar/` (`IImageProcessingService`), `Infrastructure/Features/FileStorage/`, `Infrastructure/Features/Avatar/`.
- The `AddFileStorageServices` and `AddAvatarServices` calls in `src/backend/MyProject.WebApi/Program.cs`.
- The S3 health check in `WebApi/Extensions/HealthCheckExtensions.cs`.
- The avatar actions in `UsersController` and `Features/Users/Dtos/UploadAvatar/`.
- `AWSSDK.S3`, `SkiaSharp` and `SkiaSharp.NativeAssets.Linux.NoDependencies`: remove them from `Directory.Packages.props` and from the `PackageReference`s in `MyProject.Infrastructure.csproj`.

**`HasAvatar`:** this is a schema change and a breaking API change. It lives on `ApplicationUser` (`Infrastructure/Features/Authentication/Models/ApplicationUser.cs`) and flows through `UserOutput`, `AdminUserOutput`, `UserResponse`, `AdminUserResponse`, `UserMapper`, `AdminMapper`, `UserService` and `AdminService`.
- Regenerate the frontend types with /gen-types (`.claude/skills/gen-types/SKILL.md`) and note the change in the commit body.
- Migration: see /new-entity (`.claude/skills/new-entity/SKILL.md`). The template adds none and lists the change under Heads-up; a derived project adds one.

**Audit:** remove `AuditActions.AvatarUpload` and `AvatarRemove`, their cases in `src/frontend/src/lib/utils/audit.ts`, and the `audit_action_avatar*` keys in every locale.

**Frontend:**
- In `#lib/components/profile/`: `AvatarDialog`, `AvatarSelectStep`, `AvatarCropStep` and their exports in the `index.ts` barrel.
- The avatar image in `ProfileHeader.svelte` and `#lib/components/layout/UserNav.svelte`.
- `#lib/utils/crop.ts`, `crop.test.ts` and the `crop` export in `#lib/utils/index.ts`.
- `src/frontend/src/messages/{en,cs}/avatars.json`, the avatar mentions in `dashboard.json`, and the `avatar_*` and `file_storage_*` entries in `#lib/api/error-messages.ts` (`error-messages.test.ts` expects them gone once `ErrorMessages.cs` drops the codes).

**Tests:** `UsersControllerTests`, `ImageProcessingServiceTests`, `FileStorageOptionsValidationTests`, the `HasAvatar` fields in `ResponseContracts`, `AdminMapperPiiTests`, `UserServiceTests` and `AdminServiceTests`.

**Config and docs:**
- The `FileStorage` section in every `appsettings*.json`.
- `docs/before-you-ship.md` (File storage), `docs/features.md`, and `docs/development.md` (RustFS mentions and the `+5`/`+6` rows of the port table).
- `FileStorageOptions` and the bucket in the FILEMAP.md "Config and infra" rows.
