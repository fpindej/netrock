---
description: Give a new top-level area its own CI job - a new folder or project under src/ (mobile app, worker, docs site) that needs checks in .github/workflows/ci.yml, and docker.yml if it ships an image.
user-invocable: true
---

Copy the `frontend-checks` job in `.github/workflows/ci.yml`, with its `frontend` entry in the `dorny/paths-filter` step and its output on the `changes` job.

- Add a paths-filter entry and a matching output on `changes`, then a job with `needs: changes` and `if: needs.changes.outputs.<area> == 'true'`.
- The filter must also match files outside the area that its tests read. Precedent: the `frontend` filter includes `AuditActions.cs`, `AppPermissions.cs` and `ErrorMessages.cs` because `audit.test.ts`, `routes.test.ts` and `error-messages.test.ts` parse them.
- Add the job to `ci-passed` `needs`, and keep `changes` in that list. If change detection fails or is cancelled, every area job is skipped, and a gate that listed only area jobs would pass with nothing run. The gate fails only on a `failure` or `cancelled` result, so skipped jobs are fine.
- The `CI passed` gate is the single required check, so branch protection needs no change.
- If the area ships a Dockerfile, add a job to `.github/workflows/docker.yml`, plus its path to both `on.paths` lists and its `dorny/paths-filter` entry. docker.yml has no gate job.
