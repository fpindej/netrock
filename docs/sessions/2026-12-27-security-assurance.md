# NETrock v3 security assurance

**Date** 2026-12-27
**Scope** Account, workspace, assistant and operational boundaries since v3.0.0, tracked in [#863](https://github.com/fpindej/netrock/issues/863).

## Summary

We checked the platform and workspace access rules against the running template, initialized applications and a populated upgrade with synthetic data. The [assurance report](../security-assurance.md) records the release evidence, remaining risks and deployment gates. The review supports controlled staging with synthetic data.

## Changes Made

These changes span the full [assurance initiative](https://github.com/fpindej/netrock/issues/863).

| File | Change | Reason |
| --- | --- | --- |
| [Authentication controller](../../src/backend/MyProject.WebApi/Features/Authentication/AuthController.cs) | Separate browser cookies from direct token responses | Keep reusable browser credentials out of JSON |
| [External authentication](../../src/backend/MyProject.Infrastructure/Features/Authentication/Services/ExternalAuthService.cs) | Require explicit linking for 2FA and platform roles | Preserve the account holder’s choice during concurrent changes |
| [Membership](../../src/backend/MyProject.Infrastructure/Tenancy/Members/WorkspaceMemberService.cs) | Check eligibility when adding grants | Keep identity verification separate from role selection |
| [Assistant](../../src/backend/MyProject.Infrastructure/Features/Assistant/Services/AssistantService.cs) | Preserve authorization checks during delivery | Stop further delivery after a failed check |
| [PostgreSQL regression](../../src/backend/tests/MyProject.Component.Tests/Persistence/WorkspaceScopeReusePostgresTests.cs) | Reuse a restricted connection across workspaces, cancellation and rollback | Verify both denied and permitted operations with the deployed policies |
| [Assurance report](../security-assurance.md) | Map trust boundaries to tests, deployment gates and known limitations | Separate engineering evidence from deployment assurance |
| [Generated client](../../src/frontend/src/lib/api/v1.d.ts) | Correct the platform role and permission descriptions from the API | Keep workspace roles out of platform access decisions |
| [Deployment checklist](../before-you-ship.md) | Specify credentials, trusted proxies, identity and retention checks | Make deployment responsibilities explicit |

## Evidence index

The [assurance report](../security-assurance.md) stays with generated projects. This index keeps the upstream references in the template.

- [v3.0.0 baseline](https://github.com/fpindej/netrock/releases/tag/v3.0.0) and prior decisions in [#590](https://github.com/fpindej/netrock/issues/590), [#816](https://github.com/fpindej/netrock/issues/816), [#832](https://github.com/fpindej/netrock/issues/832)
- Accounts, roles and invitations in [#871](https://github.com/fpindej/netrock/pull/871), [#880](https://github.com/fpindej/netrock/pull/880), [#881](https://github.com/fpindej/netrock/pull/881), [#887](https://github.com/fpindej/netrock/pull/887)
- Browser and proxy boundaries in [#876](https://github.com/fpindej/netrock/pull/876), [#882](https://github.com/fpindej/netrock/pull/882), [#883](https://github.com/fpindej/netrock/pull/883)
- Assistant authorization and cleanup in [#873](https://github.com/fpindej/netrock/pull/873), [#879](https://github.com/fpindej/netrock/pull/879)
- Initialization, deployment and supply chain in [#874](https://github.com/fpindej/netrock/pull/874), [#877](https://github.com/fpindej/netrock/pull/877), [#878](https://github.com/fpindej/netrock/pull/878), [#884](https://github.com/fpindej/netrock/pull/884) and the [initializer checks](../../.github/workflows/init-scripts.yml)
- Connection reuse in [#885](https://github.com/fpindej/netrock/pull/885)

## Decisions & Reasoning

### Keep account creation separate from workspace membership

- **Choice** Invite a verified account directly from the workspace once account setup is complete.
- **Alternative considered** Bind a pending invitation automatically when someone later verifies the address.
- **Reasoning** An address may change hands. The owner must issue a new invitation to bind a new account. Platform administration alone grants no workspace membership.

### Require deployment evidence

- **Choice** Recommend one API process initially and require an independent assessment before admitting sensitive customer data.
- **Alternative considered** Infer production readiness from successful multi-host revocation tests.
- **Reasoning** Those tests exercise shared database authority. They leave routing, per-process throttling, provider caches and external data retention to the deployment owner.

## Diagrams

See [request and storage boundaries](../security-assurance.md#trust-boundaries) and [assistant delivery](../security-assurance.md#assistant-delivery-and-who-pays).

## Follow-Up Items

- [ ] Deployment owners must complete the [deployment gates](../security-assurance.md#deployment-gates) for their own environment.
- [ ] Verify shared throttling and cache behavior before horizontal scaling in [#886](https://github.com/fpindej/netrock/issues/886).
