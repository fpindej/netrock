// Shared by the hooks: decide which checkout a hook acts on.
//
// Hooks are wired through $CLAUDE_PROJECT_DIR, but sessions often work in a
// sibling worktree of the same repository. A directory from the payload (cwd,
// or the edited file's folder) is trusted only when it belongs to a worktree of
// the project's repository (same `git rev-parse --git-common-dir`). Anything
// else (another repo, a downloaded checkout) is never used, so a hook never
// runs binaries or git state from a tree outside this repository.

import { execFileSync } from 'child_process';
import { realpathSync } from 'fs';

const real = (p) => {
  try {
    return realpathSync(p);
  } catch {
    return null;
  }
};

/** Runs git in `dir` and returns trimmed stdout, or null on any failure. */
export function git(dir, args, timeout = 5000) {
  try {
    return execFileSync('git', ['-C', dir, ...args], {
      encoding: 'utf8',
      stdio: ['ignore', 'pipe', 'ignore'],
      timeout,
    }).trim();
  } catch {
    return null;
  }
}

function repoOf(dir) {
  if (!dir) return null;
  const out = git(dir, [
    'rev-parse',
    '--path-format=absolute',
    '--show-toplevel',
    '--git-common-dir',
  ]);
  if (!out) return null;
  const [top, common] = out.split('\n');
  const root = real(top);
  const commonDir = real(common);
  return root && commonDir ? { root, commonDir } : null;
}

/** The project directory from the hook environment, or null. */
export const projectDir = process.env.CLAUDE_PROJECT_DIR || null;

/**
 * Toplevel of the worktree containing `dir` when it belongs to the same
 * repository as $CLAUDE_PROJECT_DIR, otherwise null.
 */
export function sameRepoRoot(dir) {
  const project = repoOf(projectDir);
  const candidate = repoOf(dir);
  if (!project || !candidate) return null;
  return candidate.commonDir === project.commonDir ? candidate.root : null;
}

/** sameRepoRoot(dir), falling back to $CLAUDE_PROJECT_DIR. */
export function hookRoot(dir) {
  return sameRepoRoot(dir) ?? projectDir;
}
