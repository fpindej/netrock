/**
 * Locale isolation between visitors on the server (#653).
 *
 * One server process renders pages for every visitor, so a locale kept in module state
 * leaks into later requests. These tests run the real server hook, the real Paraglide
 * middleware and the real root layout load, and read back the locale a page renders in.
 */
import type { ResolveOptions } from '@sveltejs/kit/hooks';
import type { RequestEvent } from '@sveltejs/kit';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { createMockCookies } from './test-utils';

// The global setup mocks `browser: true`; these tests cover server rendering.
vi.mock('$app/env', () => ({ browser: false, dev: false, building: false, version: 'test' }));

const LOGIN_TITLE = { en: 'Welcome back', cs: 'Vítejte zpět' };

interface Visitor {
	/** Value of the locale cookie, when the visitor has one. */
	cookie?: string;
	/** `Accept-Language` header, when the visitor sends one. */
	acceptLanguage?: string;
}

interface RenderedPage {
	/** `<html lang>` of the page. */
	lang: string | undefined;
	/** Locale the root layout sends to the client. */
	dataLocale: string;
	/** A translated message as server-rendered. */
	title: string;
}

/** The page an English or Czech visitor must get: every locale source agrees. */
function pageIn(locale: 'en' | 'cs'): RenderedPage {
	return { lang: locale, dataLocale: locale, title: LOGIN_TITLE[locale] };
}

describe('server locale isolation', () => {
	let visit: (visitor?: Visitor, beforeRender?: () => Promise<void>) => Promise<RenderedPage>;

	beforeEach(async () => {
		// A fresh module graph per test stands in for a freshly started server process.
		vi.resetModules();
		const { handle } = await import('./hooks.server');
		const { load } = await import('./routes/+layout');
		const { cookieName } = await import('#lib/paraglide/runtime');
		const m = await import('#lib/paraglide/messages');

		visit = async ({ cookie, acceptLanguage } = {}, beforeRender) => {
			const headers = new Headers();
			if (cookie) headers.set('cookie', `${cookieName}=${cookie}`);
			if (acceptLanguage) headers.set('accept-language', acceptLanguage);
			const url = new URL('http://localhost/login');
			const event = {
				url,
				request: new Request(url, { headers }),
				cookies: createMockCookies((name) => (name === cookieName ? cookie : undefined)),
				locals: {}
			} as unknown as RequestEvent;

			let dataLocale = '';
			const resolve = async (resolved: RequestEvent, opts?: ResolveOptions) => {
				dataLocale = resolved.locals.locale;
				await load({ data: { locale: dataLocale } } as unknown as Parameters<typeof load>[0]);
				await beforeRender?.();
				const html = `<html lang="%lang%"><h1>${m.auth_login_title()}</h1></html>`;
				return new Response(await opts?.transformPageChunk?.({ html, done: true }));
			};

			const html = await (await handle({ event, resolve })).text();
			return {
				lang: /lang="([^"]*)"/.exec(html)?.[1],
				dataLocale,
				title: /<h1>(.*)<\/h1>/.exec(html)?.[1] ?? ''
			};
		};
	});

	it('visitor without a cookie after a Czech cookie visitor - gets the base locale', async () => {
		expect(await visit({ cookie: 'cs' })).toEqual(pageIn('cs'));
		expect(await visit()).toEqual(pageIn('en'));
	});

	it('visitor without a cookie after a Czech Accept-Language visitor - gets the base locale', async () => {
		expect(await visit({ acceptLanguage: 'cs' })).toEqual(pageIn('cs'));
		expect(await visit()).toEqual(pageIn('en'));
	});

	it('English Accept-Language after a Czech visitor - gets English', async () => {
		await visit({ cookie: 'cs' });
		expect(await visit({ acceptLanguage: 'en-US,en;q=0.9' })).toEqual(pageIn('en'));
	});

	it('first visit with Czech Accept-Language - renders Czech text, not only lang="cs"', async () => {
		expect(await visit({ acceptLanguage: 'cs-CZ,cs;q=0.9,en;q=0.8' })).toEqual(pageIn('cs'));
	});

	it('locale cookie - wins over Accept-Language', async () => {
		expect(await visit({ cookie: 'en', acceptLanguage: 'cs' })).toEqual(pageIn('en'));
	});

	it('unsupported locales - fall back to the base locale', async () => {
		await visit({ cookie: 'cs' });
		expect(await visit({ acceptLanguage: 'de-DE,de;q=0.9' })).toEqual(pageIn('en'));
		expect(await visit({ cookie: 'xx' })).toEqual(pageIn('en'));
	});

	it('overlapping requests - each renders in its own locale', async () => {
		let release = () => {};
		const czechVisitorDone = new Promise<void>((done) => {
			release = done;
		});

		const english = visit({}, () => czechVisitorDone);
		const czech = await visit({ cookie: 'cs' });
		release();

		expect(czech).toEqual(pageIn('cs'));
		expect(await english).toEqual(pageIn('en'));
	});
});
