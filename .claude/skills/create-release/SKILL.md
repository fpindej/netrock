---
description: Tag the default branch and publish a GitHub release whose notes lead with Upgrade notes and Security, in the style of v1.3.0-v1.5.0. Use when asked to cut, tag or publish a release or version.
argument-hint: "[major|minor|patch] or [vX.Y.Z]"
---

!`b=$(git symbolic-ref --quiet --short refs/remotes/origin/HEAD 2>/dev/null); b=${b#origin/}; if [ -z "$b" ]; then d=$(git config --get init.defaultBranch); git rev-parse --verify --quiet "refs/heads/$d" >/dev/null && b=$d; fi; if [ -z "$b" ]; then git rev-parse --verify --quiet refs/heads/main >/dev/null && b=main || b=master; fi; echo "**Default branch:** $b (current: $(git branch --show-current))"; echo "**Latest tag:** $(git tag --list 'v*' --sort=-v:refname | head -1)"`

## Steps

1. Release only from the default branch, up to date: switch to it and `git pull`.
2. Version: use the argument (`vX.Y.Z`, or a bump of the latest tag). With no argument, bump the patch if tags exist; ask if there are none.
3. Collect the merged PRs since the previous tag (`git log <prev-tag>..HEAD --oneline`), and read the PR bodies: their Heads-up sections feed Upgrade notes and Security.
4. Write the notes (format below).
5. Tag and publish. Signing follows git config (`tag.gpgSign`); never pass `-s`/`-S`, fresh clones may have no key.
   ```bash
   git tag -a <version> -m "Release <version>"
   git push origin <version>
   gh release create <version> --title "<version>" --notes-file <notes.md>
   ```
6. Report the release URL.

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
