#!/usr/bin/env node
// PreToolUse hook (Bash): blocks destructive or policy-breaking commands.
// Protocol: exit 2 with the reason on stderr blocks; exit 0 allows.
// Tests: node --test '.claude/hooks/*.test.mjs'
//
// The command is split into segments on shell operators and newlines, and each
// segment is tokenized with quote characters removed. Quoted text is checked on
// purpose: `bash -c "..."`, `eval` and heredocs fed to a shell stay covered.
// Every command is checked twice: once with quotes turned into spaces, once with
// quotes and backslash escapes deleted, so `gi''t`, `g\it` and `"git"` stay covered.
// Accepted false positive: a commit message or grep pattern quoting a blocked command.

import { readFileSync } from 'fs';
import { homedir } from 'os';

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
  alias:
    'Git aliases that wrap push, reset, clean or branch are blocked. Run the command directly.',
  dockerHost:
    'docker run/create with host-level access blocked (--privileged, host namespaces, --cap-add, unconfined security, or a root/home mount). Ask the user first.',
  composeVolumes:
    'docker compose down -v blocked - it deletes volumes (database data). Drop -v or ask the user.',
  prune: 'docker prune blocked - it deletes resources this session did not create. Remove specific ones.',
};

const SHELL = '(?:ba|z|da|k|fi)?sh';
const INTERPRETER = `(?:${SHELL}|python[\\d.]*|node|perl|ruby)`;
const PREFIX =
  '(?:(?:\\S*\\/)?(?:sudo(?:\\s+-\\S+)*|env(?:\\s+(?:-\\S+|\\w+=\\S*))*)\\s+)?(?:\\S*\\/)?';
// `curl ... | [sudo|env] <interpreter> [args]`; group 1 is the interpreter, group 2 its args.
const PIPE_TO_INTERPRETER = new RegExp(
  `\\b(?:curl|wget)\\b[^\\n;]*?\\|\\s*${PREFIX}(${INTERPRETER})(?=[\\s;|&)]|$)([^\\n;|&]*)`,
  'g',
);
// Flags that make a non-shell interpreter run inline code or a module and read stdin as data.
const DATA_MODE = new Set(['-c', '-e', '-E', '-m', '--eval']);
const REMOTE_SCRIPT = [
  new RegExp(`\\b${INTERPRETER}\\b[^\\n;|]*(<\\(|\\$\\()\\s*(curl|wget)\\b`),
  /(^|[\s;&|(])(source|\.)\s+<\(\s*(curl|wget)\b/,
  /\beval\b[^\n;|]*\$\(\s*(curl|wget)\b/,
];

/** True when remote content is piped into an interpreter that executes it. */
function pipesRemoteScript(command) {
  for (const [, interpreter, rest] of command.matchAll(PIPE_TO_INTERPRETER)) {
    if (new RegExp(`^${SHELL}$`).test(interpreter)) return true;
    const args = rest.trim().split(/\s+/).filter(Boolean);
    const dataMode = args.some((a) => DATA_MODE.has(a)) || (args[0] && !args[0].startsWith('-'));
    if (!dataMode) return true;
  }
  return false;
}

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
const HOME = homedir().replace(/\/+$/, '') || '/';
const DOCKER_RUN_OPT_WITH_VALUE = new Set(['-v', '--volume', '--mount']);

/**
 * Normalizes a path argument: expands a leading ~, $HOME or ${HOME}, collapses
 * `.` and `..` segments and drops trailing `*` / `.*` globs (they target the
 * parent's contents). Returns an absolute path, `.` or a relative path.
 */
function normalizePath(arg) {
  let p = arg.replace(/^(~|\$HOME|\$\{HOME\})(?=\/|$)/, HOME);
  const absolute = p.startsWith('/');
  const out = [];
  for (const seg of p.split('/')) {
    if (seg === '' || seg === '.') continue;
    if (seg === '..') {
      if (out.length && out[out.length - 1] !== '..') out.pop();
      else if (!absolute) out.push('..');
    } else {
      out.push(seg);
    }
  }
  while (out.length && (out[out.length - 1] === '*' || out[out.length - 1] === '.*')) {
    out.pop();
  }
  if (absolute) return '/' + out.join('/');
  return out.length ? out.join('/') : '.';
}

/** True for `/`, the home directory and every ancestor of it. */
const isRootOrHome = (abs) => abs === '/' || abs === HOME || HOME.startsWith(abs + '/');

function isDangerousRmTarget(arg) {
  const p = normalizePath(arg);
  if (p.startsWith('/')) return isRootOrHome(p);
  return p === '.' || p === '..' || p.startsWith('../');
}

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
  // First positional is the remote, unless --repo names it; the rest are refspecs.
  const refspecs = has('--repo') ? pos : pos.slice(1);
  const toDefault = refspecs.some((ref) =>
    /^\+?(refs\/)?(heads\/)?(master|main)$/.test(ref.split(':').pop()),
  );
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
      return p.has('--force') || p.short('f') || p.pos.some((x) => DISCARD_ALL.has(x))
        ? MSG.discardAll
        : null;
    case 'switch':
      return p.has('--force', '--discard-changes') || p.short('f') ? MSG.discardAll : null;
    case 'config': {
      // `git config [--global] alias.x "push --force"` and `git config set alias.x ...`
      const k = args.findIndex((a) => /^alias\./i.test(a));
      return k !== -1 && wrapsBlocked(args.slice(k + 1).join(' ')) ? MSG.alias : null;
    }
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

const wrapsBlocked = (value) => /\b(push|reset|clean|branch)\b/.test(value);

/** True when git global options define an alias (`-c alias.x=...`) that wraps a guarded command. */
function definesBlockedAlias(tokens, i, j) {
  const end = j === -1 ? tokens.length : j;
  for (let k = i + 1; k < end; k++) {
    const t = tokens[k];
    const value = t === '-c' ? tokens[k + 1] : t.startsWith('-c') ? t.slice(2) : null;
    // A quoted value is split into several tokens, so check the rest of the segment.
    if (value && /^alias\./i.test(value)) {
      const rest = [value, ...tokens.slice(t === '-c' ? k + 2 : k + 1)].join(' ');
      if (wrapsBlocked(rest.slice(rest.indexOf('=') + 1))) return true;
    }
  }
  return false;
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
  return recursive && pos.some(isDangerousRmTarget) ? MSG.rm : null;
}

function checkNpm(tokens, i) {
  const { pos, has } = parseArgs(argsAfter(tokens, i), NPM_OPT_WITH_VALUE);
  // Installs outside the project (init-verify's `npm i --prefix <scratch>`) are fine.
  const outside = has('--prefix', '-C', '-g', '--global', '--location');
  return NPM_INSTALL.has(pos[0]) && !outside ? MSG.npm : null;
}

/** Index of the first positional argument, skipping options (and their values). */
function firstPositional(args, withValue) {
  for (let k = 0; k < args.length; k++) {
    if (!args[k].startsWith('-')) return k;
    if (withValue.has(args[k])) k++;
  }
  return -1;
}

/** Bind-mount source of a -v/--volume value or a --mount spec. */
function mountSource(flag, value) {
  if (flag === '--mount') {
    const kv = value.split(',').find((part) => /^(source|src)=/.test(part));
    return kv ? kv.slice(kv.indexOf('=') + 1) : null;
  }
  return value.split(':')[0];
}

const isHostMount = (source) =>
  !!source && /^(\/|~|\$HOME|\$\{HOME\})/.test(source) && isRootOrHome(normalizePath(source));

/** `docker run` / `create` options that hand the container host-level access. */
function checkRun(args) {
  for (let k = 0; k < args.length; k++) {
    const a = args[k];
    const eq = a.startsWith('--') ? a.indexOf('=') : -1;
    const [flag, inline] = eq === -1 ? [a, null] : [a.slice(0, eq), a.slice(eq + 1)];
    const value = () => inline ?? args[k + 1] ?? '';
    if (flag === '--privileged' && inline !== 'false') return MSG.dockerHost;
    if (flag === '--cap-add') return MSG.dockerHost;
    if (['--pid', '--net', '--network', '--userns'].includes(flag) && value() === 'host') {
      return MSG.dockerHost;
    }
    if (flag === '--security-opt' && value().includes('unconfined')) return MSG.dockerHost;
    if (DOCKER_RUN_OPT_WITH_VALUE.has(flag) && isHostMount(mountSource(flag, value()))) {
      return MSG.dockerHost;
    }
    if (/^-v[^-]/.test(a) && isHostMount(mountSource('-v', a.slice(2).replace(/^=/, '')))) {
      return MSG.dockerHost;
    }
  }
  return null;
}

function checkCompose(args) {
  const { pos, opts } = parseArgs(args, COMPOSE_OPT_WITH_VALUE);
  if (pos[0] === 'run') {
    return checkRun(args.slice(firstPositional(args, COMPOSE_OPT_WITH_VALUE) + 1));
  }
  if (pos[0] !== 'down') return null;
  const volumes = opts.some((o) => o === '--volumes' || (isShortCluster(o) && o.includes('v')));
  return volumes ? MSG.composeVolumes : null;
}

function checkDocker(tokens, j) {
  const args = argsAfter(tokens, j);
  if (tokens[j] === 'compose') return checkCompose(args);
  if (['run', 'create'].includes(tokens[j])) return checkRun(args);
  if (tokens[j] === 'container' && ['run', 'create'].includes(args[0])) {
    return checkRun(args.slice(1));
  }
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
      if (git && definesBlockedAlias(tokens, i, j)) return MSG.alias;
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
  const joined = raw.replace(/\\\r?\n/g, ' '); // join line continuations
  // Pass 2 deletes quotes and backslash escapes: `gi''t`, `g\it` and `"git"` become `git`.
  const unquoted = joined.replace(/\\(.)/g, '$1').replace(/["']/g, '');
  for (const command of [joined, unquoted]) {
    const reason = checkCommand(command);
    if (reason) return reason;
  }
  return null;
}

/** Checks one variant of the command: remote-script patterns, then each segment. */
function checkCommand(command) {
  if (pipesRemoteScript(command) || REMOTE_SCRIPT.some((re) => re.test(command))) return MSG.curlSh;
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
