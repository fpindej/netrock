---
description: File a GitHub issue with a Conventional Commit title and labels, split into linked sub-issues when the work crosses backend and frontend or has independent deliverables. Use when asked to file, open or create an issue, or to record a follow-up.
---

Infer type, scope, labels and the split from context; ask only if the user has not said what needs doing.

1. Title: `type(scope): description`, with type `feat`, `fix`, `refactor`, `chore` or `docs`.
2. Body: problem, proposed approach, affected files or areas.
3. Labels, all that fit: `backend`, `frontend`, `security`, `feature`, `bug`, `documentation`.
4. Split into sub-issues when the work crosses backend and frontend or has independent deliverables; keep small, tightly coupled work in one issue. Linking needs the numeric id, and the argument order below matches the `gh api` allowlist entries in `.claude/settings.json`:
   ```bash
   gh issue create --title "..." --body "..." --label "..."
   gh api --method GET /repos/{owner}/{repo}/issues/{sub_number} --jq '.id'
   gh api --method POST /repos/{owner}/{repo}/issues/{parent_number}/sub_issues --field sub_issue_id={id}
   ```
5. Report the created URL(s).
