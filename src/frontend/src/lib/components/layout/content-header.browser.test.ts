import { afterNavigate, type AfterNavigate } from '$app/navigation';
import { page as route } from '$app/state';
import { afterEach, expect, it, vi } from 'vitest';
import { page } from 'vitest/browser';
import { render } from 'vitest-browser-svelte';
import ContentHeader from './ContentHeader.svelte';
import '../../../styles/index.css';

const originalUrl = route.url;
afterEach(() => {
	route.url = originalUrl;
});

it.each([
	['/admin/jobs', '?outcome=failing'],
	['/admin/users', '?pending=true&page=2&search=Ada']
])('keeps the active filters when returning to %s from a detail', async (path, query) => {
	await page.viewport(2560, 1000);
	route.url = new URL(path + '/example', originalUrl.href);
	const screen = await render(ContentHeader);
	const navigate = vi.mocked(afterNavigate).mock.lastCall?.[0];
	function arriveFrom(source: string) {
		navigate?.({
			from: { url: new URL(source, originalUrl.href) },
			to: { url: route.url }
		} as AfterNavigate);
	}
	const link = screen.getByRole('link', { name: /Users|Jobs/ });
	arriveFrom(path + query);
	await expect.element(link).toHaveAttribute('href', path + query);
	const bounds = screen.getByRole('navigation').element().getBoundingClientRect();
	expect(bounds.width).toBe(1600);
	expect(bounds.left).toBe((innerWidth - bounds.width) / 2);
	arriveFrom(path + '/another');
	await expect.element(link).toHaveAttribute('href', path + query);
	arriveFrom('/admin/roles?unrelated=true');
	await expect.element(link).toHaveAttribute('href', path);
	arriveFrom('/dashboard?unrelated=true');
	await expect.element(link).toHaveAttribute('href', path);
});
