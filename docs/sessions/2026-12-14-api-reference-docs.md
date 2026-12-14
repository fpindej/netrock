# API Reference Docs: Error Codes and Summaries

**Date**: 2026-12-14
**Scope**: A 2-PR stack for #667 and #668, finishing the OpenAPI documentation work from #623. It lists the error codes on the remaining controllers, declares the pipeline statuses once, and turns long summaries into titles plus remarks. Spec only.

## Summary

Every 4xx response in the spec now names the ProblemDetails codes it can carry. A single operation transformer declares the 429 and the cross-origin 403 that the middleware returns before any action runs. Every operation summary is a one-line title, with the details in the operation description. No runtime status, code, route or body changed.

## Changes Made

| PR | Change | Reason |
|----|--------|--------|
| #681 `docs/api-error-codes-pipeline-statuses` | Codes on every 400/401/403/404 tag in Admin, Jobs, OAuthProviders and Users. Six reachable 400s declared. `PipelineResponsesOperationTransformer` adds 429 to rate-limited operations and the cross-origin 403 to unsafe methods; the 42 hand-written 429s are removed | Only the auth controllers listed codes, and 18 operations could return 429 and 23 a cross-origin 403 without declaring them |
| #682 `docs/api-short-summaries` | Every summary is one sentence of 80 chars or less; the rest moves unchanged into `<remarks>` (the operation description). A spec test guards it | Scalar showed paragraphs as operation titles, and `v1.d.ts` opened JSDoc with them |

## Decisions & Reasoning

### Pipeline statuses come from a transformer

- **Choice**: One operation transformer declares 429 and the cross-origin 403. It appends its clause to a hand-written 403 instead of replacing it, and reads no configuration.
- **Alternatives considered**: Hand-written tags on every action.
- **Reasoning**: The middleware applies to every endpoint, so the declaration belongs to the pipeline too. A new endpoint is covered automatically. Reading no configuration keeps the `/gen-types` export identical to a live API.

### Remove the hand-written 429s

- **Choice**: Remove all 42 hand-written 429s.
- **Alternatives considered**: Keep them next to the transformer.
- **Reasoning**: The spec was exported before and after the removal, and every 429 node was byte-identical. Keeping them would leave two sources for the same text.

### Move remarks verbatim

- **Choice**: Keep the first sentence as the summary when it is short enough. Otherwise write a new title and move the whole original text unchanged into `<remarks>`.
- **Alternatives considered**: Rewrite each description to drop the clause the title repeats.
- **Reasoning**: Moving text verbatim guarantees that no fact is lost or reworded, and a script verified it. The cost is that 14 descriptions repeat their title's lead clause.

## Follow-Up Items

- [ ] 14 descriptions open by repeating their summary's lead clause; trim them in a later editorial pass if it reads badly in Scalar.
