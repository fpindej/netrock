# Init Follow-Ups: Template Identity and Dashboard Ports

**Date**: 2026-12-13
**Scope**: The follow-up items from the init experience rework (#652) and the rest of #621

## Summary

Derived projects no longer inherit template links or the NETrock name as their own app name. A new always-run CI job keeps it that way. The Aspire dashboard, OTLP and resource service ports now move with the base port, so two initialized projects run under Aspire at the same time. #621 closes with its last double-compile command and the leftover Paraglide CI step gone.

## Changes Made

| File | Change | Reason |
|------|--------|--------|
| `docs/multitenancy.md` | Issue links to the template repo became plain issue numbers, with one sentence naming the template's tracker | The file survives init. The links made init warn and would have failed the init smoke on its next run |
| `CLAUDE.md`, `.claude/agents/tech-writer.md`, `docs/{architecture,before-you-ship,features,security}.md` | "NETrock" as the app's own name became "the app", "the project" or "this codebase" | The text has to read correctly in a derived project. "NETrock" stays only where it names the upstream template |
| `routes.test.ts`, `audit.test.ts`, Data Protection comments | Reworded so they stay true after init | The init scripts are deleted by init |
| `.init/overlay/CONTRIBUTING.md` | Verify block builds once in Release and tests with `--no-build` | #621 item 3 |
| `.github/workflows/init-scripts.yml` | New `template-identity` job, wired into `init-scripts-passed`; Paraglide compile step removed from the smoke job | The smoke only runs on init paths, so #649 brought template links back unseen. `pnpm run check` compiles Paraglide itself (#621 item 2) |
| `src/frontend/Dockerfile.local` | Deleted | Its only consumer was docker compose, removed in #338 |
| `launchSettings.json`, `init.sh`, `init.ps1` | Dashboard at base+1, OTLP at base+9, resource service at base+10, via new `{INIT_*}` placeholders. The range is base..base+10, the bound 65525, and the free-base suggestion steps by 20 | Two projects collided on the fixed dashboard ports |
| Docs, `init-verify` skill, FILEMAP, overlay README | Port tables, ranges and the dashboard URL follow the new offsets | Same coupling |

## Decisions & Reasoning

### Plain issue numbers instead of links

- **Choice**: Issue numbers stay in `docs/multitenancy.md` as plain text, with one sentence naming the NETrock template's tracker.
- **Alternatives considered**: Relax the CI assertion and init's warning for this file; rewrite links at init.
- **Reasoning**: No template URLs in a derived project was an explicit requirement. GitHub does not autolink `#N` in repository files, so plain numbers cannot point at the wrong tracker.

### A cheap guard instead of a wider paths filter

- **Choice**: The `template-identity` job runs on every PR in seconds and mirrors init's cleanup list. The mirror is noted in both scripts and in CONTRIBUTING.
- **Alternatives considered**: Add `docs/**` and `.claude/**` to the smoke paths filter.
- **Reasoning**: That filter would run five full init legs for every docs PR.

### Port offsets

- **Choice**: The dashboard takes the unused base+1. OTLP and the resource service take +9 and +10. Both launch profiles share the numbers, and the https profile drops its extra http URL.
- **Alternatives considered**: A separate block of ports per profile.
- **Reasoning**: Only one profile runs at a time, and a range of 11 ports keeps the default base 13000 readable.

### Kept as is

- `global.json` keeps `rollForward: latestMajor`. The LTS-only rule is about the target framework. CI pins the SDK through `global-json-file`, and the build sets no `TreatWarningsAsErrors` or `AnalysisLevel` that a newer SDK could break.
- No `*.cs text eol=lf`. The test that broke on Windows is already line-ending independent, and #647 (dotnet format) is the better home for whitespace rules.

## Verification

- Backend build 0 warnings; Unit 144, Architecture 24, Api 520 (+1 skipped), Component 1586 (+15 skipped). Frontend 819 tests, svelte-check 0 errors.
- Two initialized copies (bases 14100 and 14200) ran under Aspire at the same time with the default https profile. Each listened on its own dashboard, OTLP and resource service port, nothing listened on the old fixed ports, and logins worked through both frontends.
- `init.sh` and `init.ps1` on the combined stack exit 0 with no warnings, no `{INIT_` and no template links left. The template identity job passes on the stack and fails when a template link is planted.

## Follow-Up Items

- [ ] Projects initialized before this change keep their fixed dashboard ports; mention the new offsets in the release Upgrade notes.
