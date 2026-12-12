import { existsSync, mkdtempSync, readFileSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { compile } from '@inlang/paraglide-js';
import { afterEach, describe, expect, it, vi } from 'vitest';

/** The frontend root: relative `modules` paths in `settings.json` resolve against it. */
const FRONTEND_ROOT = fileURLToPath(new URL('..', import.meta.url));

/** The inlang project Paraglide compiles from (see `vite.config.ts`). */
const PROJECT_PATH = join(FRONTEND_ROOT, 'project.inlang');

/** The subset of `project.inlang/settings.json` these tests read. */
interface InlangSettings {
	modules: string[];
}

/** The subset of `package.json` these tests read. */
interface PackageJson {
	devDependencies: Record<string, string>;
}

const settings = JSON.parse(
	readFileSync(join(PROJECT_PATH, 'settings.json'), 'utf8')
) as InlangSettings;

const packageJson = JSON.parse(
	readFileSync(join(FRONTEND_ROOT, 'package.json'), 'utf8')
) as PackageJson;

/** Extracts the npm package name from a `./node_modules/<name>/...` module path. */
function packageNameOf(modulePath: string): string | undefined {
	return /^\.\/node_modules\/((?:@[^/]+\/)?[^/]+)\//.exec(modulePath)?.[1];
}

describe('inlang plugin modules', () => {
	it('loads both plugins', () => {
		expect(settings.modules.map(packageNameOf)).toEqual([
			'@inlang/plugin-message-format',
			'@inlang/plugin-m-function-matcher'
		]);
	});

	it.each(settings.modules)('loads %s from node_modules, not a URL', (modulePath) => {
		expect(modulePath).not.toMatch(/^[a-z]+:/i);
		expect(packageNameOf(modulePath)).toBeDefined();
	});

	it.each(settings.modules)('pins %s through a devDependency', (modulePath) => {
		const name = packageNameOf(modulePath) ?? '';
		expect(packageJson.devDependencies).toHaveProperty([name]);
	});

	it.each(settings.modules)('resolves %s to an installed file', (modulePath) => {
		expect(existsSync(join(FRONTEND_ROOT, modulePath))).toBe(true);
	});
});

/*
 * Deliberate integration guard: a real Paraglide compile with `fetch` failing, so a CDN URL in
 * `modules` fails CI even when a developer has a warm plugin cache. It is the slowest test here.
 * The SDK also writes its gitignored metadata files into `project.inlang/`, which is harmless.
 */
describe('paraglide compile without network', () => {
	let outdir: string | undefined;

	afterEach(() => {
		vi.unstubAllGlobals();
		if (outdir) rmSync(outdir, { recursive: true, force: true });
		outdir = undefined;
	});

	it('emits the messages when every fetch fails', async () => {
		const fetchMock = vi.fn((input: RequestInfo | URL) =>
			Promise.reject(new Error(`network disabled in this test: ${String(input)}`))
		);
		vi.stubGlobal('fetch', fetchMock);
		outdir = mkdtempSync(join(tmpdir(), 'paraglide-offline-'));

		await compile({ project: PROJECT_PATH, outdir });

		expect(existsSync(join(outdir, 'messages', 'app_name.js'))).toBe(true);
		const remoteCalls = fetchMock.mock.calls.filter(([input]) => /^https?:/.test(String(input)));
		expect(remoteCalls).toEqual([]);
	}, 60_000);
});
