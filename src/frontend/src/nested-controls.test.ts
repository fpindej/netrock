import { globSync, readFileSync } from 'node:fs';
import { describe, expect, it } from 'vitest';

const SOURCES = globSync('src/**/*.svelte').map((path) => ({
	path,
	source: readFileSync(path, 'utf8')
}));

describe('nested controls', () => {
	it('never puts a button inside a link: use <Button href>', () => {
		const offenders = SOURCES.filter(({ source }) =>
			[...source.matchAll(/<a\s[\s\S]*?<\/a>/g)].some(([link]) => /<(?:Button|button)\b/.test(link))
		).map(({ path }) => path);

		expect(SOURCES).not.toHaveLength(0);
		expect(offenders).toEqual([]);
	});
});
