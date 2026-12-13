#!/usr/bin/env node
// Stop hook: blocks the main session from finishing with uncommitted changes
// (staged, unstaged or untracked, repo-wide, ignored files excluded). Subagents
// never commit, so this runs on Stop, not SubagentStop.
//
// Checks one tree: the worktree of the payload cwd when it belongs to this
// repository, else $CLAUDE_PROJECT_DIR. Work done only through `git -C <other
// worktree>` or absolute paths is not seen.
//
// Never loops: it blocks at most once per (session, dirty-file set). The marker
// os.tmpdir()/claude-stop-gate-<session> holds a hash of the set; delete it to
// re-arm. stop_hook_active is the fallback when the marker cannot be written.

import { readFileSync, writeFileSync } from 'fs';
import { createHash } from 'crypto';
import { tmpdir } from 'os';
import { join } from 'path';
import { git, hookRoot } from './lib/repo.mjs';

let input = {};
try {
  input = JSON.parse(readFileSync(0, 'utf8'));
} catch {
  // No input - fall through with defaults
}

const root = hookRoot(input.cwd);
if (!root) process.exit(0);

const lines = (args) => {
  const out = git(root, args);
  if (out === null) throw new Error(`git ${args.join(' ')} failed`);
  return out.split('\n').filter(Boolean);
};

let dirtyFiles;
try {
  dirtyFiles = [
    ...new Set([
      ...lines(['diff', '--cached', '--name-only']),
      ...lines(['diff', '--name-only']),
      ...lines(['ls-files', '--others', '--exclude-standard']),
    ]),
  ].sort();
} catch {
  process.exit(0);
}

if (dirtyFiles.length === 0) process.exit(0);

// origin/HEAD when known; otherwise init.defaultBranch plus main and master.
function defaultBranches() {
  const originHead = git(root, ['symbolic-ref', '--quiet', '--short', 'refs/remotes/origin/HEAD']);
  if (originHead) return [originHead.replace(/^origin\//, '')];
  const configured = git(root, ['config', '--get', 'init.defaultBranch']);
  return [configured, 'main', 'master'].filter(Boolean);
}

const branch = git(root, ['rev-parse', '--abbrev-ref', 'HEAD']);
const branchWarning =
  branch && defaultBranches().includes(branch)
    ? `On ${branch} (default branch) - create a feature branch before committing.`
    : '';

// Block only once per (session, tree, dirty-file set): if we already blocked for
// this exact set, Claude has decided not to commit - let it stop with a note.
const setHash = createHash('sha256')
  .update([root, ...dirtyFiles].join('\n'))
  .digest('hex')
  .slice(0, 16);
const sessionId =
  String(input.session_id || 'unknown').replace(/[^A-Za-z0-9-]/g, '').slice(0, 64) || 'unknown';
const marker = join(tmpdir(), `claude-stop-gate-${sessionId}`);
let alreadyBlocked = input.stop_hook_active === true;
try {
  if (readFileSync(marker, 'utf8') === setHash) alreadyBlocked = true;
} catch {
  // No marker yet
}

if (alreadyBlocked) {
  console.log(
    JSON.stringify({
      systemMessage:
        `Quality gate: ${dirtyFiles.length} file(s) still uncommitted in ${root}. ${branchWarning}`.trim(),
    }),
  );
  process.exit(0);
}

try {
  writeFileSync(marker, setHash);
} catch {
  // Best effort - stop_hook_active still prevents a loop
}
const list = dirtyFiles.slice(0, 10).join(', ');
const more = dirtyFiles.length > 10 ? ` (+${dirtyFiles.length - 10} more)` : '';
console.log(
  JSON.stringify({
    decision: 'block',
    reason:
      `Uncommitted changes in ${root}: ${list}${more}. ` +
      `If this is a logically complete unit of work, commit it now (Conventional Commit). ` +
      (branchWarning ? `${branchWarning} ` : '') +
      `If the work is intentionally unfinished or not yours to commit, you may stop - but tell the user why it is uncommitted.`,
  }),
);
process.exit(0);
