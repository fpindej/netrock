export const meta = {
  name: 'ship-pr',
  description: 'Implement one PR in a worktree, review it in parallel, adversarially verify findings, fix, re-review (max 2 rounds) and final-verify. Agents never commit.',
  whenToUse: 'Shipping one PR (or one layer of a stack) end to end in its own git worktree. Args: {worktree, brief, dims, base?, implement?}.',
  phases: [
    { title: 'Scope' },
    { title: 'Implement' },
    { title: 'Review' },
    { title: 'Verify' },
    { title: 'Fix' },
    { title: 'Re-review' },
    { title: 'Final check' },
  ],
}

// args:
//   worktree  absolute path of the git worktree, branch already checked out (required)
//   brief     what to build: issue number(s), scope, acceptance, decisions already made (required)
//   dims      review lenses, any of: backend, security, frontend, ux, devops, deadcode, docs
//             (default: picked from the changed paths)
//   base      ref the PR diffs against; for a stacked PR pass the previous branch
//             (default: merge-base with origin's default branch)
//   implement false to review and fix changes that already exist in the worktree (default true)
const A = args || {}
if (!A.worktree || !A.brief) throw new Error('ship-pr needs args {worktree, brief, dims?, base?, implement?}')
const WT = A.worktree
const DIMS = ['backend', 'security', 'frontend', 'ux', 'devops', 'deadcode', 'docs']
if (A.dims != null && !Array.isArray(A.dims)) throw new Error(`dims must be an array of: ${DIMS.join(', ')}`)
const badDims = (A.dims || []).filter(d => !DIMS.includes(d))
if (badDims.length) throw new Error(`unknown dims ${badDims.join(', ')}; use any of ${DIMS.join(', ')}`)

const ROLE = {
  backend: 'backend-reviewer.md',
  security: 'security-reviewer.md',
  frontend: 'frontend-reviewer.md',
  ux: 'ux-designer.md',
  devops: 'devops-reviewer.md',
  docs: 'tech-writer.md',
  deadcode: null,
}
const LENS = {
  backend: 'Backend correctness: logic bugs, Result pattern, EF Core translation on PostgreSQL (tests run on InMemory, so flag anything that only works there), transactions, API contract (status codes, ProblemDetails codes, OpenAPI metadata), XML docs, test quality.',
  security: 'Security: authorization bypasses, deny by default, information leaks, PII in logs, URLs and errors, races, supply-chain risk.',
  frontend: 'Frontend correctness: Svelte 5 runes, API usage and generated types, i18n in every locale with natural wording and correct plurals, logical CSS, accessibility, tests.',
  ux: 'UX and visual consistency: reuse of existing components and patterns, copy, behaviour on mobile, tablet, desktop, ultrawide and short landscape viewports, 44px touch targets, no overflow, light and dark themes.',
  devops: 'Infra and CI: Dockerfiles, Aspire, GitHub Actions semantics (needs, if: always(), result values), gates that fail in every failure mode, cross-platform script parity.',
  deadcode: 'Dead code and stale references: anything this change made unused (members, DI registrations, i18n keys in every locale, CSS, test helpers, files), unused imports, commented-out code, stale comments and XML docs, FILEMAP.md rows, docs and .claude text. Prove each with git grep.',
  docs: 'Documentation accuracy: every claim, path, type name and setting in changed or affected docs matches the code; no em dashes.',
}

const FINDINGS = { type: 'object', properties: { findings: { type: 'array', items: { type: 'object', properties: { severity: { type: 'string', enum: ['blocker', 'major', 'minor', 'nit'] }, file: { type: 'string' }, line: { type: 'integer' }, title: { type: 'string' }, detail: { type: 'string' }, fix: { type: 'string' } }, required: ['severity', 'file', 'title', 'detail'] } }, summary: { type: 'string' } }, required: ['findings', 'summary'] }
const VERDICTS = { type: 'object', properties: { verdicts: { type: 'array', items: { type: 'object', properties: { id: { type: 'string' }, verdict: { type: 'string', enum: ['confirmed', 'refuted', 'uncertain'] }, reason: { type: 'string' } }, required: ['id', 'verdict', 'reason'] } } }, required: ['verdicts'] }
const COMMITS = { type: 'array', items: { type: 'object', properties: { message: { type: 'string' }, files: { type: 'string' } }, required: ['message', 'files'] } }
const SCOPE = { type: 'object', properties: { base: { type: 'string' }, changed: { type: 'array', items: { type: 'string' } } }, required: ['base', 'changed'] }
const IMPL = { type: 'object', properties: { base: { type: 'string' }, changed: { type: 'array', items: { type: 'string' } }, summary: { type: 'string' }, decisions: { type: 'array', items: { type: 'string' } }, breakingChanges: { type: 'array', items: { type: 'string' } }, followUps: { type: 'array', items: { type: 'string' } }, verification: { type: 'string' }, green: { type: 'boolean' }, commitMessages: COMMITS }, required: ['base', 'changed', 'summary', 'decisions', 'breakingChanges', 'followUps', 'verification', 'green', 'commitMessages'] }
const FIX = { type: 'object', properties: { fixed: { type: 'array', items: { type: 'object', properties: { id: { type: 'string' }, note: { type: 'string' } }, required: ['id', 'note'] } }, declined: { type: 'array', items: { type: 'object', properties: { id: { type: 'string' }, reason: { type: 'string' } }, required: ['id', 'reason'] } }, verification: { type: 'string' }, green: { type: 'boolean' }, commitMessages: COMMITS }, required: ['fixed', 'declined', 'verification', 'green', 'commitMessages'] }
const FINAL = { type: 'object', properties: { green: { type: 'boolean' }, results: { type: 'string' }, fixes: { type: 'array', items: { type: 'string' } } }, required: ['green', 'results', 'fixes'] }

const BASE_RULE = A.base
  ? `The PR diffs against ${A.base}.`
  : `The PR diffs against the merge-base of HEAD and origin's default branch (git -C ${WT} symbolic-ref --short refs/remotes/origin/HEAD, then git merge-base HEAD <that>).`
// Agents spawned from a session rooted elsewhere do not auto-load the worktree's CLAUDE.md or
// path-scoped rules, so every prompt names them.
const CONTEXT = `Before anything else read ${WT}/CLAUDE.md (hard rules, verification commands) and the rule files in ${WT}/.claude/rules/ that match the paths you will touch or review (backend.md for src/backend, frontend.md for src/frontend, infra.md for Dockerfiles, .github, AppHost, init scripts). Procedures live in ${WT}/.claude/skills/<name>/SKILL.md; read the one that matches the task (for example add-permission, new-entity, gen-types).`
const ENGINEER = `Adopt the engineer role in ${WT}/.claude/agents/engineer.md (read it first). ${CONTEXT}`
const VERIFY = `Run the verification commands from ${WT}/CLAUDE.md for every stack the change touches (backend, frontend, or both; the frontend checks also run when AuditActions.cs, AppPermissions.cs or ErrorMessages.cs change). Report exact counts per test project and step.`
const NO_COMMIT = `Never commit, push or switch branches. Finally run git -C ${WT} add -A, after removing stray files (temp tests, logs, inlang cache, .orig).`
const diffOf = base => `The change: git -C ${WT} diff ${base} (and git -C ${WT} status --short for untracked files).`

const pickDims = changed => {
  const rel = changed.map(f => f.replace(WT + '/', '').replace(/^\.\//, ''))
  const has = re => rel.some(f => re.test(f))
  const d = []
  if (has(/^src\/backend\//)) d.push('backend')
  if (has(/^src\/(backend|frontend)\//)) d.push('security')
  if (has(/^src\/frontend\//)) d.push('frontend')
  if (has(/^src\/frontend\/src\/(routes|lib\/components)\//)) d.push('ux')
  if (has(/(^|\/)Dockerfile|^\.github\/|AppHost|^init\.(sh|ps1)$|Directory\.(Packages|Build)\.props$|^\.claude\/(hooks|workflows|skills\/[^/]+\/scripts)\//)) d.push('devops')
  if (has(/\.md$/)) d.push('docs')
  d.push('deadcode')
  return d
}

let base, changed, impl
if (A.implement !== false) {
  phase('Implement')
  impl = await agent([
    `Implement this in the git worktree ${WT} (branch already checked out):\n${A.brief}`,
    ENGINEER, BASE_RULE,
    'Keep the change focused. Write tests alongside it. Remove anything your change makes unused, and update FILEMAP.md consumers, docs and .claude text it makes stale.',
    VERIFY, NO_COMMIT,
    'Report: the base ref (as a commit SHA), changed files, summary, decisions, breaking changes, follow-ups, verification with counts, green, and Conventional Commit messages (subject + short body, no Co-Authored-By) with the files each covers.',
  ].join('\n\n'), { label: 'implement', phase: 'Implement', schema: IMPL })
  if (!impl) return { error: 'implementation returned nothing' }
  base = impl.base; changed = impl.changed
} else {
  phase('Scope')
  const s = await agent(`${BASE_RULE} Resolve that base to a commit SHA in ${WT} and list every changed path (committed since base, staged, unstaged and untracked). Read-only.`, { label: 'scope', phase: 'Scope', schema: SCOPE, effort: 'low' })
  if (!s) return { error: 'scope returned nothing' }
  base = s.base; changed = s.changed
}

const dims = A.dims && A.dims.length ? A.dims : pickDims(changed)
log(`base ${base.slice(0, 12)}, ${changed.length} files, lenses: ${dims.join(', ')}`)
let ctx = impl ? `${impl.summary}\nDecisions: ${impl.decisions.join('; ')}` : 'Review-only run: no implementer report.'
let commits = impl ? impl.commitMessages : []
const history = []

for (let round = 1; round <= 2; round++) {
  const reviewPhase = round === 1 ? 'Review' : 'Re-review'
  const prior = round === 1 ? '' : `Re-review. Earlier findings and outcomes:\n${history.flatMap(h => h.findings).map(f => `- [${f.id}] ${f.file} ${f.title} -> ${f.outcome || f.verdict}`).join('\n')}\nConfirm the fixes, do not re-raise refuted or declined items without new evidence, and look for regressions.`
  const reviews = await parallel(dims.map(d => () => agent([
    `Review a change in the git worktree ${WT}. Brief:\n${A.brief}`,
    diffOf(base), 'Read-only: no edits, builds, tests or state-changing git commands.',
    ROLE[d] ? `Adopt the reviewer in ${WT}/.claude/agents/${ROLE[d]} (read it first).` : '',
    CONTEXT,
    `Lens: ${LENS[d]}`,
    `For every changed file or symbol that has a row in ${WT}/FILEMAP.md, check that the listed consumers changed too, if your lens covers them.`,
    `Implementer report (claims to check, not trust):\n${ctx}`,
    prior,
    'Report only real, evidenced issues in this change or code it touches: file:line, failure scenario, fix. Severity blocker/major/minor/nit, at most 10, most severe first. Empty list if clean. Flag scope creep and whether the brief is fully met.',
  ].filter(Boolean).join('\n\n'), { label: `${d} r${round}`, phase: reviewPhase, schema: FINDINGS })))

  const entry = { round, summaries: [], findings: [] }
  history.push(entry)
  // One adversarial verifier per reviewer, started as soon as that reviewer's findings exist.
  const verified = await parallel(reviews.map((r, i) => async () => {
    const d = dims[i]
    entry.summaries.push(`${d}: ${r ? r.summary : '(no result)'}`)
    if (!r || !r.findings.length) return []
    const found = r.findings.map((f, j) => ({ id: `${d}-r${round}.${j + 1}`, dim: d, ...f }))
    const v = await agent([
      `Adversarially verify review findings on a change in ${WT}.`, diffOf(base), 'Read-only.',
      'Try to refute each finding from the actual code: is it true, in scope, and would it cause the stated problem? Verdict confirmed / refuted / uncertain with a short file:line reason. One verdict per id.',
      `Findings:\n${JSON.stringify(found, null, 1)}`,
    ].join('\n\n'), { label: `verify ${d} r${round}`, phase: 'Verify', schema: VERDICTS })
    const by = new Map(((v && v.verdicts) || []).map(x => [x.id, x]))
    for (const f of found) {
      const x = by.get(f.id)
      f.verdict = x ? x.verdict : 'unverified'
      f.reason = x ? x.reason : ''
      if (f.verdict === 'refuted') f.outcome = 'refuted'
    }
    return found
  }))
  entry.findings = verified.flat()
  const toFix = entry.findings.filter(f => f.verdict !== 'refuted' && !(round > 1 && f.severity === 'nit'))
  if (!toFix.length) break

  const fx = await agent([
    `Fix review findings (round ${round}) in the git worktree ${WT}. Brief:\n${A.brief}`,
    ENGINEER, `Context:\n${ctx}`,
    `Findings with verifier verdicts:\n${JSON.stringify(toFix, null, 1)}`,
    'Fix each properly (add or adjust tests for behaviour bugs) or decline it with a concrete reason. Stay in scope. No dead code.',
    VERIFY, NO_COMMIT,
    'Report fixed and declined ids, verification, green, and updated commit messages (empty list if unchanged).',
  ].join('\n\n'), { label: `fix r${round}`, phase: 'Fix', schema: FIX })
  entry.fix = fx
  if (!fx) break
  const fixed = new Map(fx.fixed.map(x => [x.id, x.note]))
  const declined = new Map(fx.declined.map(x => [x.id, x.reason]))
  for (const f of toFix) f.outcome = fixed.has(f.id) ? `fixed: ${fixed.get(f.id)}` : declined.has(f.id) ? `declined: ${declined.get(f.id)}` : 'not addressed'
  if (fx.commitMessages.length) commits = fx.commitMessages
  ctx += `\nRound ${round} fixes: ${fx.fixed.map(x => x.note).join('; ')}`
}

phase('Final check')
const final = await agent([
  `Run the full verification for the change in ${WT} and make sure it is green.`,
  VERIFY,
  `If something fails, fix the root cause (${ENGINEER}). Never weaken tests. If test counts drop suspiciously, rebuild without incremental build.`,
  NO_COMMIT,
  'Report green, exact counts per test project and frontend step, and any fixes.',
].join('\n\n'), { label: 'final', phase: 'Final check', schema: FINAL })

// The last fix round is checked by the final verification only, not re-reviewed: review history[last].fix before merging.
return { worktree: WT, base, dims, impl, commits, history, lastFixUnreviewed: history.length ? history[history.length - 1].fix || null : null, final }
