#!/usr/bin/env node
// PostToolUse hook (Write|Edit, async): best-effort format of the edited file.
// - .ts/.svelte/.js/.json/.css/.html under src/frontend: prettier from that tree's
//   node_modules with cwd src/frontend, so the project's prettier config applies.
// C# is left to `dotnet format` in the CLAUDE.md verification, which CI enforces.
// Formats only files in a worktree of this repository (see lib/repo.mjs); never blocks.

import { readFileSync, existsSync, realpathSync } from 'fs';
import { execFileSync } from 'child_process';
import { dirname, extname, join } from 'path';
import { sameRepoRoot } from './lib/repo.mjs';

let input;
try {
  input = JSON.parse(readFileSync(0, 'utf8'));
} catch {
  process.exit(0);
}

const rawPath = input?.tool_input?.file_path;
if (typeof rawPath !== 'string' || !existsSync(rawPath)) process.exit(0);

try {
  const filePath = realpathSync(rawPath);
  const root = sameRepoRoot(dirname(filePath));
  if (!root) process.exit(0);

  const ext = extname(filePath);
  const frontendDir = join(root, 'src/frontend');
  const inDir = (dir) => filePath.startsWith(dir + '/');

  if (
    ['.ts', '.svelte', '.js', '.json', '.css', '.html'].includes(ext) &&
    inDir(frontendDir)
  ) {
    const prettierBin = join(frontendDir, 'node_modules/.bin/prettier');
    if (existsSync(prettierBin)) {
      execFileSync(prettierBin, ['--write', filePath], {
        cwd: frontendDir,
        stdio: 'ignore',
        timeout: 28000,
      });
    }
  }
} catch {
  // Formatting is best-effort
}

process.exit(0);
