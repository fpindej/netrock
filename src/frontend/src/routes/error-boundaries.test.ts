import type { Component } from 'svelte';
import { render } from 'svelte/server';
import { afterEach, describe, expect, it } from 'vitest';
import { page } from '$app/state';
import * as m from '#lib/paraglide/messages';
import { buttonClassesFor } from '../test-utils';
import RootError from './+error.svelte';
import AppError from './(app)/+error.svelte';

const SENSITIVE = 'Host=db;Password=secret for jane@example.com';

function renderError(boundary: Component, status: number) {
	Object.assign(page, { status, error: { message: SENSITIVE } });
	return render(boundary);
}

afterEach(() => {
	Object.assign(page, { status: 200, error: null });
});

describe('error boundaries', () => {
	it.each([403, 404, 429, 500, 503])('never render the raw error message for %i', (status) => {
		for (const boundary of [RootError, AppError]) {
			const { head, body } = renderError(boundary, status);

			expect(head + body).not.toContain(SENSITIVE);
		}
	});
});

describe('root error boundary', () => {
	it('is the only main content target, full screen', () => {
		const { body } = renderError(RootError, 404);

		expect(body.match(/<main\b/g)).toHaveLength(1);
		expect(body.match(/id="main-content"/g)).toHaveLength(1);
		expect(body).toContain('min-h-dvh');
	});

	it('shows the reconnecting state instead of the dashboard link on an outage', () => {
		const { body } = renderError(RootError, 503);

		expect(body).toContain(m.error_503_retrying());
		expect(body).not.toContain('href="/dashboard"');
	});
});

describe('in-shell error boundary', () => {
	it('leaves the main landmark, focus target and height to the shell', () => {
		const { body } = renderError(AppError, 404);

		expect(body).not.toContain('<main');
		expect(body).not.toContain('id="main-content"');
		expect(body).not.toContain('min-h-dvh');
	});

	it.each([429, 500, 502, 503])('offers a 44px retry for %i', (status) => {
		const { body } = renderError(AppError, status);

		expect(buttonClassesFor(body, m.error_tryAgain())).toContain('min-h-11');
		expect(body).not.toContain(m.error_503_retrying());
	});

	it.each([403, 404])('links to the dashboard instead of retrying for %i', (status) => {
		const { body } = renderError(AppError, status);

		expect(body).toContain('href="/dashboard"');
		expect(body).not.toContain(m.error_tryAgain());
	});
});
