import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { render } from 'svelte/server';
import * as m from '#lib/paraglide/messages';
import {
	NAVIGATION_PROGRESS_DELAY_MS,
	stopNavigationProgress,
	syncNavigationProgress
} from '#lib/state/navigation-progress.svelte.ts';
import NavigationProgress from './NavigationProgress.svelte';

const navigating = vi.hoisted(() => ({ type: null as 'link' | 'goto' | null }));

vi.mock('$app/state', () => ({ navigating }));

function setNavigation(type: typeof navigating.type) {
	navigating.type = type;
	syncNavigationProgress();
}

function markup() {
	return render(NavigationProgress).body;
}

describe('NavigationProgress', () => {
	beforeEach(() => {
		vi.useFakeTimers();
	});

	afterEach(() => {
		navigating.type = null;
		stopNavigationProgress();
		vi.useRealTimers();
	});

	it('stays hidden while idle', () => {
		setNavigation(null);

		expect(vi.getTimerCount()).toBe(0);
		expect(markup()).not.toContain('progressbar');
	});

	it('appears only after the delay', () => {
		setNavigation('link');

		vi.advanceTimersByTime(NAVIGATION_PROGRESS_DELAY_MS - 1);
		expect(markup()).not.toContain('progressbar');

		vi.advanceTimersByTime(1);
		expect(markup()).toContain('role="progressbar"');
	});

	it('never appears for a navigation that ends before the delay', () => {
		setNavigation('link');
		vi.advanceTimersByTime(NAVIGATION_PROGRESS_DELAY_MS - 1);
		setNavigation(null);

		expect(vi.getTimerCount()).toBe(0);
		vi.advanceTimersByTime(NAVIGATION_PROGRESS_DELAY_MS);
		expect(markup()).not.toContain('progressbar');
	});

	it('hides when a visible navigation ends and delays the next one again', () => {
		setNavigation('link');
		vi.advanceTimersByTime(NAVIGATION_PROGRESS_DELAY_MS);
		setNavigation(null);
		expect(markup()).not.toContain('progressbar');

		setNavigation('link');
		expect(markup()).not.toContain('progressbar');
		vi.advanceTimersByTime(NAVIGATION_PROGRESS_DELAY_MS);
		expect(markup()).toContain('progressbar');
	});

	it('keeps one delay and stays visible across redirected or superseded navigations', () => {
		setNavigation('link');
		vi.advanceTimersByTime(NAVIGATION_PROGRESS_DELAY_MS - 1);
		setNavigation('goto');
		expect(vi.getTimerCount()).toBe(1);
		vi.advanceTimersByTime(1);
		expect(markup()).toContain('progressbar');

		setNavigation('link');
		expect(markup()).toContain('progressbar');
	});

	it('clears a pending delay when stopped', () => {
		setNavigation('link');
		stopNavigationProgress();

		expect(vi.getTimerCount()).toBe(0);
	});

	it('is labelled, indeterminate and does not take pointer or focus', () => {
		setNavigation('link');
		vi.advanceTimersByTime(NAVIGATION_PROGRESS_DELAY_MS);
		const body = markup();

		expect(body).toContain('aria-label="Loading page"');
		expect(body).toContain('pointer-events-none');
		expect(body).not.toContain('aria-valuenow');
		expect(body).not.toContain('tabindex');
		expect(m.nav_loadingPage({}, { locale: 'cs' })).toBe('Načítání stránky');
	});
});
