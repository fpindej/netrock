// Run from the template checkout against a disposable, initialized copy.
import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { existsSync, readFileSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';

const [app, name, mode] = process.argv.slice(2);
assert(app && name && ['single', 'multiple'].includes(mode));
const read = path => readFileSync(join(app, path), 'utf8');
const tracked = (root, ...paths) => execFileSync('git', ['ls-files', '-z', '--', ...paths],
  { cwd: root, encoding: 'utf8' }).split('\0').filter(Boolean);

for (const list of ['cleanup', 'remove']) {
  for (const path of readFileSync(`.init/${list}.txt`, 'utf8').split(/\r?\n/)) {
    if (path && !path.startsWith('#')) assert(!existsSync(join(app, path)), `Still present: ${path}`);
  }
}
for (const path of tracked('.', 'src/backend/database', 'src/backend/tests/Postgres', 'src/frontend/static',
  'src/backend/test-postgres.sh', '.config', 'LICENSE', 'docs/sessions/README.md',
  '.github/workflows/ci.yml', '.github/workflows/codeql.yml', '.github/workflows/docker.yml')) {
  assert(existsSync(join(app, path)), `Missing application file: ${path}`);
}
assert.equal(read('LICENSE'), readFileSync('LICENSE', 'utf8'), 'Changed license notice');
for (const [, path] of read('src/frontend/src/app.html').matchAll(/<link [^>]*href="\/([^"]+)"/g)) {
  assert(existsSync(join(app, 'src/frontend/static', path)), path);
}
const manifest = JSON.parse(read('src/frontend/static/site.webmanifest'));
assert.equal(manifest.name, name);
for (const { src } of manifest.icons) assert(existsSync(join(app, 'src/frontend/static', src)), src);

const frontend = read('src/frontend/README.md');
assert(!/\r?\n(?:\r?\n){2}/.test(frontend), 'Extra empty lines in frontend README');
assert(frontend.startsWith(`# ${name} frontend`));
for (const choice of ['single', 'multiple']) {
  assert.equal(frontend.includes(`In ${choice}-workspace mode`), choice === mode);
}
assert(frontend.includes('pnpm exec vitest run workspace.browser'));
assert(read('docs/design/SPEC.md').includes('44px'));
assert(read('docs/security-assurance.md').includes('## Deployment gates'));
assert(read('docs/multitenancy.md').includes('## Upgrading an Existing Project'));

const templateReferences = [
  /\{INIT_|\.init\/|init-verify|init\.(?:sh|ps1)\b|init-scripts\.yml|\b[\w-]+-verify\.sh/,
  /docs\/design\/preview|\bpreview\/.*\.png|workspace-study\.html|study-[\w-]+\.png/,
  /Run init script once|SvelteKit Frontend Template|## Release evidence|### Historical upgrades/,
];
for (const file of tracked(app, '*.md')) {
  const text = read(file);
  for (const pattern of templateReferences) {
    const match = text.match(pattern);
    assert(!match, `Stale template reference in ${file}: ${match?.[0]}`);
  }
  // Check relative Markdown links in the final tree, including renamed source files.
  for (const [, enclosed, plain] of text.matchAll(/\]\((?:<([^>]+)>|([^)\s]+))\)/g)) {
    const link = enclosed ?? plain;
    if (/^(?:[a-z]+:|\/)/i.test(link)) continue;
    const [path, anchor] = link.split('#');
    const target = path ? resolve(app, dirname(file), path) : resolve(app, file);
    assert(existsSync(target), `${file}: missing ${link}`);
    if (anchor && target.endsWith('.md')) {
      const headings = [...readFileSync(target, 'utf8').matchAll(/^#+ (.+)$/gm)];
      const slug = title => title.toLowerCase().replace(/[^\p{L}\p{N} _-]/gu, '').replaceAll(' ', '-');
      assert(headings.some(([, title]) => slug(title) === anchor), `${file}: missing heading ${link}`);
    }
  }
}
console.log(`Verified ${name} (${mode}) after cleanup.`);
