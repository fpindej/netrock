import axe from 'axe-core';
import { afterEach, expect, it, vi } from 'vitest';
import { page, userEvent } from 'vitest/browser';
import { render } from 'vitest-browser-svelte';
import { browserClient } from '#lib/api';
import { toast } from '#lib/components/ui/sonner';
import { getLocale, overwriteGetLocale } from '#lib/paraglide/runtime';
import * as m from '#lib/paraglide/messages';
import WorkspaceAssistantKeys from './WorkspaceAssistantKeys.svelte';
import '../../../styles/index.css';

const original = getLocale;
const tenantId = '00000000-0000-0000-0000-000000000001';
const membershipId = '00000000-0000-0000-0000-000000000002';
const revision = '00000000-0000-0000-0000-000000000003';
const endpoint = '/api/v1/t/{tenantId}/assistant/workspace-keys';
const stored = { provider: 'Gateway', revision, usable: true, hasKey: true, canSave: true };
const fresh = { ...stored, provider: 'Second', usable: false, hasKey: false };
const params = { path: { tenantId } };
const status = {
	isAvailable: true,
	membershipId,
	usedToday: 0,
	userLimit: 20,
	sharedLimitReached: false,
	historyEnabled: false,
	workspaceModels: { Gateway: ['Large', 'Atlas'] },
	premiumModels: { Gateway: ['Large'] },
	workspaceKeyRevisions: { Gateway: revision }
};

async function show(providers = [stored, fresh], member = membershipId) {
	const get = vi.spyOn(browserClient, 'GET').mockResolvedValue({
		response: new Response(),
		data: { membershipId: member, providers }
	} as unknown as Awaited<ReturnType<typeof browserClient.GET>>);
	const put = vi
		.spyOn(browserClient, 'PUT')
		.mockResolvedValue({ response: new Response(null, { status: 204 }) } as Awaited<
			ReturnType<typeof browserClient.PUT>
		>);
	const post = vi
		.spyOn(browserClient, 'POST')
		.mockResolvedValue({ response: new Response(null, { status: 204 }) } as Awaited<
			ReturnType<typeof browserClient.POST>
		>);
	vi.spyOn(toast, 'success').mockReturnValue('ok');
	const screen = await render(WorkspaceAssistantKeys, { tenantId, membershipId, status });
	const button = (name: string) => screen.getByRole('button', { name, exact: true });
	return { screen, get, put, post, button };
}

afterEach(() => {
	overwriteGetLocale(original);
	document.documentElement.classList.remove('dark');
	delete document.documentElement.dataset.palette;
	document.body.style.padding = '';
});

it('binds a replacement to the displayed provider and revision, clearing drafts on switches', async () => {
	const { screen, get, put, post, button } = await show();
	await button('Add key').click();
	expect(get).toHaveBeenCalledWith(
		endpoint,
		expect.objectContaining({ params, cache: 'no-store' })
	);
	await screen.getByLabelText('New API key for Second').fill('discard-this');
	await button('Replace key').click();
	const input = screen.getByLabelText('New API key for Gateway');
	await expect.element(input).toHaveValue('');
	await expect.element(input).toHaveAttribute('type', 'password');
	await input.fill('bad key');
	await expect.element(button('Replace key')).toBeDisabled();
	await input.fill('synthetic');
	await userEvent.keyboard('{Enter}');
	expect(put).toHaveBeenCalledWith(
		endpoint,
		expect.objectContaining({
			params,
			body: {
				expectedMembershipId: membershipId,
				expectedRevision: revision,
				provider: 'Gateway',
				revoke: false,
				apiKey: 'synthetic'
			}
		})
	);
	await expect.element(input).not.toBeInTheDocument();
	expect(post).not.toHaveBeenCalled();
});

it('confirms one billable test against the saved revision and prefers a standard model', async () => {
	const { screen, post, button } = await show();
	await button('Test connection').click();
	await expect.element(screen.getByText(/Gateway \/ Atlas/)).toBeVisible();
	await expect.element(button('Cancel')).toHaveFocus();
	await button('Cancel').click();
	expect(post).not.toHaveBeenCalled();
	await button('Test connection').click();
	await button('Send test').click();
	expect(post).toHaveBeenCalledExactlyOnceWith(
		endpoint + '/test',
		expect.objectContaining({
			params,
			body: {
				expectedMembershipId: membershipId,
				expectedRevision: revision,
				model: 'Atlas',
				provider: 'Gateway',
				confirmBillable: true
			}
		})
	);
});

it('drops confirmation when the key changes and rejects a different membership', async () => {
	const { screen, post, button } = await show();
	await button('Test connection').click();
	await screen.rerender({ status: { ...status, workspaceKeyRevisions: { Gateway: 'changed' } } });
	await expect.element(button('Send test')).not.toBeInTheDocument();
	await expect.element(button('Test connection')).not.toBeInTheDocument();
	await button('Replace key').click();
	const input = screen.getByLabelText('New API key for Gateway');
	await input.fill('discard-this');
	await screen.rerender({ membershipId: 'other' });
	await expect.element(input).not.toBeInTheDocument();
	expect(post).not.toHaveBeenCalled();
});

it('does not display another membership’s inventory', async () => {
	const { screen } = await show([stored], 'other');
	await expect.element(screen.getByRole('alert')).toBeVisible();
	await expect.element(screen.getByText('Gateway')).not.toBeInTheDocument();
});

it('allows removal alone for an unapproved provider after confirmation', async () => {
	const { button, put } = await show([{ ...stored, usable: false, canSave: false }]);
	await expect.element(button('Test connection')).not.toBeInTheDocument();
	await expect.element(button('Replace key')).not.toBeInTheDocument();
	await button('Remove key').click();
	expect(put).not.toHaveBeenCalled();
	await button('Revoke key').click();
	expect(put).toHaveBeenCalledExactlyOnceWith(
		endpoint,
		expect.objectContaining({
			params,
			body: {
				expectedMembershipId: membershipId,
				expectedRevision: revision,
				provider: 'Gateway',
				revoke: true
			}
		})
	);
});

it.each([320, 568, 820, 1440, 2560])(
	'keeps confirmations and long names usable at %i px',
	async (width) => {
		await page.viewport(width, width === 568 ? 320 : 850);
		overwriteGetLocale(() => (width < 820 ? 'cs' : 'en'));
		document.documentElement.dataset.palette =
			width === 820 ? 'pine' : width === 320 ? 'lagoon' : 'iris';
		document.documentElement.classList.toggle('dark', width === 320 || width === 820);
		document.body.style.padding = '16px';
		const { button, screen } = await show([
			stored,
			width === 1440 || width === 320 ? fresh : { ...fresh, provider: 'Provider'.repeat(16) }
		]);
		await button(m.admin_assistant_test()).click();
		await expect.element(button(m.assistant_keys_sendTest())).toBeVisible();
		expect(document.documentElement.scrollWidth).toBeLessThanOrEqual(innerWidth);
		for (const b of screen.getByRole('button').elements())
			expect(b.getBoundingClientRect().height).toBeGreaterThanOrEqual(44);
		if (width === 1440) {
			const { violations } = await axe.run(screen.container);
			expect(violations.map((v) => v.id)).toEqual([]);
		}
		if (import.meta.env.VITE_WORKSPACE_SCREENSHOTS === '1') {
			await document.fonts.ready;
			await page.screenshot({
				path: '../../../../test-results/workspace/funding-owner-' + width + '.png'
			});
		}
	}
);
