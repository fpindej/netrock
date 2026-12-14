---
description: Throttle an endpoint or protect it from abuse with a new rate limit policy (429) - RateLimitPolicies.cs, RateLimitingOptions.cs, RateLimiterExtensions.cs and the appsettings files. State-changing admin and job endpoints reuse AdminMutations instead.
user-invocable: true
---

State-changing admin and job endpoints reuse `RateLimitPolicies.AdminMutations`; add a new policy only for a different audience or budget.

Copy the `AdminMutations` policy end to end:

- `src/backend/MyProject.WebApi/Shared/RateLimitPolicies.cs`: the constant (kebab-case name).
- `src/backend/MyProject.WebApi/Options/RateLimitingOptions.cs`: a nested `{Name}LimitOptions : FixedWindowPolicyOptions` with ctor defaults, plus a `[Required] [ValidateObjectMembers]` property.
- `src/backend/MyProject.WebApi/Extensions/RateLimiterExtensions.cs`: register with `AddIpPolicy` (anonymous endpoints, partitioned by IP) or `AddUserPolicy` (authenticated, partitioned by user).
- The endpoint, as in `src/backend/MyProject.WebApi/Features/Admin/JobsController.cs`: `[EnableRateLimiting(RateLimitPolicies.X)]` only. No `[ProducesResponseType]` or `/// <response code="429">`: `PipelineResponsesOperationTransformer` (`Features/OpenApi/Transformers`) declares 429 on every operation without `[DisableRateLimiting]`, since the global limiter covers them all.

## Traps

- Add the section to `appsettings.json`, `appsettings.Development.json` and `appsettings.Testing.json`. The Testing file sets every policy to `PermitLimit` 10000. Without it, API tests fall back to the strict ctor defaults and start returning 429.
- `PermitLimit` must be 1-10000 (`MyProject.Api.Tests/Validation/RateLimitingOptionsValidationTests.cs`).
- Update the policy list in the Rate Limiting row of `docs/features.md`.
