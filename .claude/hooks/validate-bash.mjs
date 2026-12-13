#!/usr/bin/env node
// PreToolUse hook (Bash): blocks destructive or policy-breaking commands.
// Protocol: exit 2 with the reason on stderr blocks; exit 0 allows.
// Tests: node --test '.claude/hooks/*.test.mjs'
//
// The command is split into segments on shell operators and newlines, and each
// segment is tokenized with quote characters removed. Quoted text is checked on
// purpose: `bash -c "..."`, `eval` and heredocs fed to a shell stay covered.
// Accepted false positive: a commit message or grep pattern quoting a blocked command.

import { readFileSync } from 'fs';

const MSG = {
  npm: 'Use pnpm, not npm. Run: pnpm install',
  force: 'Force push blocked. Use --force-with-lease if you must, or ask the user first.',
  remoteDelete: 'Remote branch deletion blocked. Ask the user first.',
  defaultBranch: 'Pushing to master/main blocked. Push a feature branch and open a PR.',
  rm: 'Destructive rm -rf on sensitive path blocked.',
  reset: "Bare 'git reset --hard' blocked - specify a target commit.",
  clean: 'git clean blocked - this removes untracked files permanently.',
  discardAll: 'Discarding all changes blocked. Specify individual files.',
  branchDelete: 'Force branch deletion blocked. Use -d (safe delete) or ask the user.',
  stash: 'git stash drop/clear blocked - stashed work is lost permanently. Ask the user first.',
  curlSh: 'Piping remote scripts to shell blocked. Download and review first.',
  composeVolumes:
    'docker compose down -v blocked - it deletes volumes (database data). Drop -v or ask the user.',
  prune: 'docker prune blocked - it deletes resources this session did not create. Remove specific ones.',
};

const REMOTE_SCRIPT = [
  /\b(curl|wget)\b[^\n;]*\|\s*(sudo\s+)?(\S*\/)?(ba|z|da|k)?sh\b/,
  /\b(ba|z|da|k)?sh\b[^\n;|]*(<\(|\$\()\s*(curl|wget)\b/,
  /\beval\b[^\n;|]*\$\(\s*(curl|wget)\b/,
];

const GIT_GLOBAL_WITH_VALUE = new Set([
  '-C',
  '-c',
  '--git-dir',
  '--work-tree',
  '--namespace',
  '--config-env',
  '--exec-path',
]);
const DOCKER_GLOBAL_WITH_VALUE = new Set(['-H', '--host', '--context', '-c', '--config', '-l']);
const PUSH_OPT_WITH_VALUE = new Set(['-o', '--push-option', '--repo', '--receive-pack', '--exec']);
const NPM_OPT_WITH_VALUE = new Set(['--prefix', '-C', '--registry', '--cache', '-w', '--workspace']);
const NPM_INSTALL = new Set(['install', 'i', 'in', 'ins', 'isntall', 'add', 'ci', 'clean-install', 'ic']);
const COMPOSE_OPT_WITH_VALUE = new Set([
  '-p',
  '--project-name',
  '-f',
  '--file',
  '--profile',
  '--env-file',
  '--project-directory',
  '--ansi',
  '--progress',
  '--parallel',
]);
// Whole-argument targets only: absolute scratch paths and sibling folders stay allowed.
const RM_DANGEROUS = new Set([
  '/',
  '/*',
  '/.',
  '~',
  '~/*',
  '$HOME',
  '${HOME}',
  '$HOME/*',
  '${HOME}/*',
  '..',
  '../*',
  '.',
  './*',
]);

const isCmd = (token, name) => token === name || token.endsWith('/' + name);
const isRedirect = (token) => /^\d*[<>]/.test(token);
const isShortCluster = (token) => /^-[A-Za-z]+$/.test(token);

/** Tokens after a command, up to the first redirect. */
function argsAfter(tokens, i) {
  const rest = tokens.slice(i + 1);
  const stop = rest.findIndex(isRedirect);
  return stop === -1 ? rest : rest.slice(0, stop);
}

/** Splits args into options and positionals; `withValue` options consume the next token. */
function parseArgs(args, withValue = new Set()) {
  const opts = [];
  const pos = [];
  for (let k = 0; k < args.length; k++) {
    const a = args[k];
    if (a === '--') {
      pos.push(...args.slice(k + 1));
      break;
    }
    if (a.startsWith('-') && a.length > 1) {
      opts.push(a);
      if (withValue.has(a)) k++;
    } else {
      pos.push(a);
    }
  }
  const has = (...names) => opts.some((o) => names.some((n) => o === n || o.startsWith(n + '=')));
  const short = (ch) => opts.some((o) => isShortCluster(o) && o.includes(ch));
  return { opts, pos, has, short };
}

function checkPush(args) {
  const { pos, has, short } = parseArgs(args, PUSH_OPT_WITH_VALUE);
  if (
    has('--force') ||
    short('f') ||
    (has('--force-if-includes') && !has('--force-with-lease')) ||
    pos.some((p) => p.startsWith('+'))
  ) {
    return MSG.force;
  }
  if (has('--delete', '--mirror', '--prune') || short('d') || pos.some((p) => p.startsWith(':'))) {
    return MSG.remoteDelete;
  }
  // First positional is the remote; the rest are refspecs. Check each destination.
  const toDefault = pos
    .slice(1)
    .some((ref) => /^(refs\/heads\/)?(master|main)$/.test(ref.split(':').pop()));
  return toDefault ? MSG.defaultBranch : null;
}

const DISCARD_ALL = new Set(['.', './', ':/', ':/.', '*', ':(top)']);

function checkGit(sub, args) {
  const p = parseArgs(args);
  switch (sub) {
    case 'push':
      return checkPush(args);
    case 'reset':
      return p.has('--hard') && p.pos.length === 0 ? MSG.reset : null;
    case 'clean':
      return p.has('--force') || p.short('f') ? MSG.clean : null;
    case 'checkout':
      return p.pos.some((x) => DISCARD_ALL.has(x)) ? MSG.discardAll : null;
    case 'restore': {
      const all = p.pos.some((x) => DISCARD_ALL.has(x));
      const staged = p.has('--staged') || p.short('S');
      const worktree = p.has('--worktree') || p.short('W');
      return all && (!staged || worktree) ? MSG.discardAll : null;
    }
    case 'branch': {
      const del = p.has('--delete') || p.short('d');
      const force = p.has('--force') || p.short('f');
      return p.short('D') || (del && force) ? MSG.branchDelete : null;
    }
    case 'stash':
      return ['drop', 'clear'].includes(p.pos[0]) ? MSG.stash : null;
    default:
      return null;
  }
}

/** Index of the subcommand after `tokens[i]`, skipping global options (`git -C <path> -c k=v`). */
function subcommandIndex(tokens, i, withValue) {
  let j = i + 1;
  while (j < tokens.length && tokens[j].startsWith('-')) {
    if (withValue.has(tokens[j])) j++;
    j++;
  }
  return j < tokens.length && !isRedirect(tokens[j]) ? j : -1;
}

function checkRm(tokens, i) {
  const { opts, pos } = parseArgs(argsAfter(tokens, i));
  const recursive = opts.some((o) => o === '--recursive' || (isShortCluster(o) && /[rR]/.test(o)));
  const dangerous = pos.some((t) => RM_DANGEROUS.has(t.replace(/(.)\/+$/, '$1')));
  return recursive && dangerous ? MSG.rm : null;
}

function checkNpm(tokens, i) {
  const { pos, has } = parseArgs(argsAfter(tokens, i), NPM_OPT_WITH_VALUE);
  // Installs outside the project (init-verify's `npm i --prefix <scratch>`) are fine.
  const outside = has('--prefix', '-C', '-g', '--global', '--location');
  return NPM_INSTALL.has(pos[0]) && !outside ? MSG.npm : null;
}

function checkCompose(args) {
  const { pos, opts } = parseArgs(args, COMPOSE_OPT_WITH_VALUE);
  if (pos[0] !== 'down') return null;
  const volumes = opts.some((o) => o === '--volumes' || (isShortCluster(o) && o.includes('v')));
  return volumes ? MSG.composeVolumes : null;
}

function checkDocker(tokens, j) {
  const args = argsAfter(tokens, j);
  if (tokens[j] === 'compose') return checkCompose(args);
  return ['system', 'volume', 'container', 'image'].includes(tokens[j]) && args[0] === 'prune'
    ? MSG.prune
    : null;
}

function checkSegment(segment) {
  const tokens = segment.replace(/["']/g, ' ').split(/\s+/).filter(Boolean);
  const subcommands = new Set(); // `git rm`, `docker rm`: not the rm command
  for (let i = 0; i < tokens.length; i++) {
    const t = tokens[i];
    if (subcommands.has(i)) continue;
    let reason = null;
    if (isCmd(t, 'git') || isCmd(t, 'docker')) {
      const git = isCmd(t, 'git');
      const j = subcommandIndex(tokens, i, git ? GIT_GLOBAL_WITH_VALUE : DOCKER_GLOBAL_WITH_VALUE);
      if (j === -1) continue;
      subcommands.add(j);
      reason = git ? checkGit(tokens[j], argsAfter(tokens, j)) : checkDocker(tokens, j);
    } else {
      reason =
        (isCmd(t, 'rm') && checkRm(tokens, i)) ||
        (isCmd(t, 'npm') && checkNpm(tokens, i)) ||
        (isCmd(t, 'docker-compose') && checkCompose(argsAfter(tokens, i)));
    }
    if (reason) return reason;
  }
  return null;
}

/** Returns the block reason for a command, or null when it is allowed. */
function check(raw) {
  const command = raw.replace(/\\\r?\n/g, ' '); // join line continuations
  if (REMOTE_SCRIPT.some((re) => re.test(command))) return MSG.curlSh;
  // A command substitution leaves a placeholder argument in the outer command
  // (`git reset --hard $(...)` has a target) and is checked as its own segment.
  const segments = command.replace(/\$\(|`/g, ' $SUBST\n').split(/\r?\n|;|&&|\|\||\||&|\(|\)/);
  for (const segment of segments) {
    const reason = checkSegment(segment);
    if (reason) return reason;
  }
  return null;
}

let input;
try {
  input = JSON.parse(readFileSync(0, 'utf8'));
} catch {
  process.exit(0);
}

const command = input?.tool_input?.command;
if (typeof command !== 'string' || !command) process.exit(0);

const reason = check(command);
if (reason) {
  process.stderr.write(reason + '\n');
  process.exit(2);
}
process.exit(0);
