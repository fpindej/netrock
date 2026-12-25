---
description: Choose a release version by compatibility, tag the default branch and publish a GitHub release with upgrade and security notes. Use when asked to cut, tag or publish a release or version.
argument-hint: "[major|minor|patch] or [vX.Y.Z]"
---

!`b=$(git symbolic-ref --quiet --short refs/remotes/origin/HEAD 2>/dev/null); b=${b#origin/}; if [ -z "$b" ]; then d=$(git config --get init.defaultBranch); git rev-parse --verify --quiet "refs/heads/$d" >/dev/null && b=$d; fi; if [ -z "$b" ]; then git rev-parse --verify --quiet refs/heads/main >/dev/null && b=main || b=master; fi; echo "**Default branch:** $b (current: $(git branch --show-current))"; echo "**Latest tag:** $(git tag --merged HEAD --sort=-v:refname | grep -E '^v[0-9]+[.][0-9]+[.][0-9]+$' | head -1)"`

## Steps

1. Update the default branch with `git pull --ff-only` and fetch tags. Use the highest stable `vX.Y.Z` tag merged into that branch as the baseline. Ask for the initial version if none was supplied and there are no tags.
2. Before selecting a version, inspect `git log <prev-tag>..HEAD`, the diff and merged PR bodies, including Heads-up and Breaking Changes. Check `!` and `BREAKING CHANGE` markers and the compatibility checklist in CLAUDE.md. Unmarked fixes can also break clients.
3. For stable releases, apply the highest impact across the whole range. State the proposed version and the change that determines it before tagging.
   - **Major** when supported clients or deployments must change to keep working. Examples include mandatory OAuth parameters, incompatible HTTP status or error code changes, and dropping a supported runtime.
   - **Minor** for backward-compatible features, including new endpoints and optional capabilities.
   - **Patch** for backward-compatible fixes, documentation and maintenance only.
   - Judge dependency upgrades and internal refactors by their effect on consumers. A dependency's major version alone does not determine the project's version.
   - If a requested version or bump is lower than required, explain the conflict and resolve it with the user before publishing. Never move a published tag.
4. Write the notes (format below). Document each required migration in Upgrade notes.
5. Tag and publish. Signing follows git config (`tag.gpgSign`); never pass `-s`/`-S`, fresh clones may have no key.
   ```bash
   git tag -a <version> -m "Release <version>"
   git push origin <version>
   gh release create <version> --verify-tag --title "<version>" --notes-file <notes.md>
   ```
6. Verify the remote tag points to the reviewed commit and GitHub shows the expected release as latest. Report the release URL.

## Notes format

- Intro paragraph: the release's highlights in plain language.
- `## ⚠️ Upgrade notes` first, when anything applies. Each bullet starts with a bold area:
  - **API:** changed values or contracts, new error codes and status codes.
  - **Existing projects:** migrations they must add. The template ships no migrations and `init.sh` generates `Initial`, so every schema change needs a note. Link the upgrade docs (`docs/multitenancy.md#upgrading-an-existing-project`, `docs/before-you-ship.md`) with `https://github.com/{owner}/{repo}/blob/{default-branch}/...` URLs.
  - **Startup** or **First start:** behaviour that changes or can stop the app.
- Then, omitting empty sections: `## New Features`, `## 🔒 Security`, `## Bug Fixes`, `## Improvements`, `## Documentation`, `## Infrastructure`.
- Entries are `- Description (#PR)`; group related PRs on one line.
- Security has no commit type: it collects authority, auth, PII, advisory and permission fixes from any `feat`/`fix`/`chore` PR. A change can appear there and in its own section.
- Infrastructure covers `chore`/`ci`/`build`, including dependency updates and holds (for example framework-aligned majors held to the next LTS).

First release of a generated project (no tags): write a launch announcement covering the capabilities as shipped.
