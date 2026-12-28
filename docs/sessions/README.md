# Session Documentation

This directory holds the notes written for each stack of PRs or major feature built with AI assistance.

## When

One session doc per stack or major feature, not per PR or per session. A single small PR needs none.
Session docs are immutable history: never update old ones to match the current state.

<!-- {INIT_TEMPLATE} -->
List each new template session note and asset in `.init/cleanup.txt` so it stays out of generated apps.
<!-- {INIT_END} -->

## File Naming

```
{YYYY-MM-DD}-{topic-slug}.md
```

Examples:
- `2026-02-07-add-orders-feature.md`
- `2026-02-08-fix-auth-refresh-race-condition.md`
- `2026-02-10-refactor-caching-layer.md`

## Required Template

Every session doc must follow this structure:

```markdown
# {Session Title}

**Date**: {YYYY-MM-DD}
**Scope**: {Brief description of what was worked on}

## Summary

{2-3 sentence overview of what was accomplished}

## Changes Made

| File | Change | Reason |
|------|--------|--------|
| `path/to/file` | {What changed} | {Why} |

## Decisions & Reasoning

### {Decision 1 Title}

- **Choice**: {What was decided}
- **Alternatives considered**: {Other options}
- **Reasoning**: {Why this option was chosen}

## Diagrams

{Include Mermaid diagrams where they add clarity - entity relationships,
request flows, state transitions, service maps.

Use the appropriate diagram type:
- flowchart TD - request/data flows
- erDiagram - entity relationships
- sequenceDiagram - multi-step interactions
- classDiagram - interface/implementation maps
- stateDiagram-v2 - state transitions

Skip this section entirely if the work was trivial and diagrams wouldn't add value.}

## Follow-Up Items

- [ ] {Any remaining work or known issues}
```

## Screenshots and Assets

Visual evidence (browser-verification screenshots, diagrams exported as images)
lives in `assets/{YYYY-MM-DD}-{topic-slug}/`, matching the session doc's name.
Commit only the meaningful shots (a handful per session, keep files small) and
embed them in the PR description with SHA-pinned URLs so they survive branch
deletion after squash-merge.

## Commit

Session docs are committed as the **final commit** of the top PR of the stack (or the feature's PR):

```
docs: add session notes for {topic}
```
