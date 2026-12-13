---
description: Build or polish a frontend surface to a high design standard - design direction from taste and style-pack skills, image-to-code for mockups, a Web Interface Guidelines audit, and real-browser verification at every breakpoint and theme. Use when building or polishing a page or component, implementing a mockup or screenshot, or when asked to make a UI "look great".
argument-hint: "[route, component path, or image path] [optional style: shadcn|clean|premium]"
---

Composes user-level skills in `~/.claude/skills/`. Install any that are missing:

```bash
npx skills add leonxlnx/taste-skill --skill design-taste-frontend --skill image-to-code -g -a claude-code -y
npx skills add vercel-labs/agent-skills --skill web-design-guidelines -g -a claude-code -y
npx skills add microsoft/playwright-cli --skill playwright-cli -g -a claude-code -y
npx skills add bergside/awesome-design-skills --skill shadcn --skill clean --skill premium -g -a claude-code -y
```

Arguments: a target (route, component path, or image/mockup; ask if missing) and an optional style pack, `shadcn` by default because it matches this app. Style packs inform direction only: the app's existing tokens and components always win, and no page may feel like a different product.

## Steps

1. **Direction**: invoke `design-taste-frontend` and the style pack, and distill a short brief for the target (hierarchy, spacing rhythm, typography, restraint). Drop anything that conflicts with the hard rules: shadcn-svelte components, existing tokens, logical CSS, 44px touch targets, no overflow.
2. **Mockup input**: for an image target, use `image-to-code`'s analysis method (section by section, readable reference views, no cards inside cards) and translate it to Svelte 5 runes, `interface Props` + `$props()`, shadcn-svelte and feature folders. Ignore its Codex image-generation instructions; analyze the given image.
3. **Implement**: steps 1-2 produce a brief, not code. Implement it, or hand it to the `engineer` agent with the brief verbatim in the prompt so the direction survives the handoff.
4. **Audit**: run `web-design-guidelines` on the changed files (accessibility, focus states, interaction details), then `frontend-reviewer` + `ux-designer` in parallel. Fix findings until both reviewers return APPROVE.
5. **Browser verification**: sweep the target at every breakpoint and orientation in the breakpoint list of `.claude/rules/frontend.md` (section 'Breakpoints'), in light and dark. Check: no scrollbars in dialogs or modals, no horizontal overflow, touch targets at least 44px, no console errors. Screenshots go to the scratchpad first.
   - Template repo (`.claude/skills/init-verify/` exists): run it inside the `/init-verify` loop and capture with its `scripts/shots.mjs`, which logs in, sets theme and locale, and reports overflow, small targets and console errors per shot.
   - Generated project: run the app, probe for the frontend URL (never assume a port), and drive it with `playwright-cli` or the project Playwright MCP (`.mcp.json`).
   A broken breakpoint is a finding to fix, not a caveat to report.
6. **Finish**: run the CLAUDE.md Verification commands and commit.
7. **PR evidence**: commit the meaningful screenshots under `docs/sessions/assets/<date>-<topic>/` and embed them as `/create-pr` describes (grouped by breakpoint and theme, SHA-pinned URLs).
