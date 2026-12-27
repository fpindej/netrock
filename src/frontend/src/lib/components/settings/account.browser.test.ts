import type { ComponentProps } from 'svelte';
import { refreshAll } from '$app/navigation';
import Settings from '../../../routes/(app)/settings/+page.svelte';
import { afterEach, expect, it, vi } from 'vitest';
import { page, userEvent } from 'vitest/browser';
import { render } from 'vitest-browser-svelte';
import { getLocale, overwriteGetLocale } from '#lib/paraglide/runtime';
import * as m from '#lib/paraglide/messages';
import { ConnectedAccountsCard } from '#lib/components/oauth';
import { EmailVerificationBanner } from '#lib/components/auth';
import { ProfileForm, AvatarDialog } from '#lib/components/profile';
import { clearAllFormEdits } from '#lib/utils';
import { MOCK_USER } from '../../../test-utils';
import TwoFactorCard from './TwoFactorCard.svelte';
import DeleteAccountDialog from './DeleteAccountDialog.svelte';
import '../../../styles/index.css';

const client = vi.hoisted(() => ({
	GET: vi.fn(),
	POST: vi.fn(),
	DELETE: vi.fn(),
	PATCH: vi.fn(),
	PUT: vi.fn()
}));
vi.mock('#lib/api/client.ts', () => ({ browserClient: client }));
const originalLocale = getLocale;
const user = {
	...MOCK_USER,
	roles: ['User'],
	permissions: [],
	hasAvatar: false,
	hasPassword: true,
	linkedProviders: [],
	twoFactorEnabled: false
};
const button = (name: string) => page.getByRole('button', { name, exact: true });

afterEach(() => {
	vi.resetAllMocks();
	clearAllFormEdits();
	overwriteGetLocale(originalLocale);
	document.documentElement.classList.remove('dark');
});

it('retries network and HTTP failures locally and protects the last sign-in method', async () => {
	client.GET.mockRejectedValueOnce(new Error('offline'))
		.mockResolvedValueOnce({ response: new Response(null, { status: 500 }) })
		.mockResolvedValueOnce({
			response: new Response(),
			data: [{ name: 'Google', displayName: 'Google' }]
		});
	const screen = await render(ConnectedAccountsCard, {
		linkedProviders: ['Google'],
		hasPassword: false
	});
	await expect.element(page.getByRole('alert')).toHaveTextContent(m.settings_oauth_loadError());
	await button(m.error_tryAgain()).click();
	await button(m.error_tryAgain()).click();
	await expect.element(button('Disconnect')).toBeDisabled();
	await expect.element(page.getByRole('heading', { name: m.settings_oauth_title() })).toHaveFocus();
	await screen.rerender({ hasPassword: true });
	await button('Disconnect').click();
	await button('Cancel').click();
	await expect.element(page.getByRole('dialog')).not.toBeInTheDocument();
	expect(client.POST).not.toHaveBeenCalled();
	await button('Disconnect').click();
	client.POST.mockResolvedValue({ response: new Response() });
	await page.getByRole('dialog').getByRole('button', { name: 'Disconnect' }).click();
	await expect.element(button('Connect')).toBeVisible();
	expect(client.POST).toHaveBeenCalledWith('/api/auth/external/unlink', {
		body: { provider: 'Google' }
	});
});

it('keeps an empty provider list out of settings', async () => {
	client.GET.mockResolvedValue({ response: new Response(), data: [] });
	await render(ConnectedAccountsCard, { linkedProviders: [], hasPassword: true });
	expect(client.GET).toHaveBeenCalledOnce();
	await expect.element(page.getByText('Connected Accounts')).not.toBeInTheDocument();
});

it('clears a cancelled password and prevents dismissal during deletion', async () => {
	const screen = await render(DeleteAccountDialog, { open: true });
	const password = page.getByLabelText('Password', { exact: true });
	await password.fill('fixture');
	await userEvent.keyboard('{Escape}');
	await expect.element(page.getByRole('dialog')).not.toBeInTheDocument();
	expect(client.DELETE).not.toHaveBeenCalled();
	await screen.rerender({ open: true });
	await expect.element(password).toHaveValue('');
	await expect.element(button('Delete My Account')).toBeDisabled();
	const request = Promise.withResolvers<{ response: Response }>();
	client.DELETE.mockReturnValue(request.promise);
	await password.fill('fixture');
	await button('Delete My Account').click();
	await userEvent.keyboard('{Escape}');
	await expect.element(page.getByRole('dialog')).toBeVisible();
	expect(client.DELETE).toHaveBeenCalledExactlyOnceWith('/api/users/me', {
		body: { password: 'fixture' }
	});
	request.resolve({ response: new Response() });
	await expect.element(page.getByRole('dialog')).not.toBeInTheDocument();
});

it.each([320, 1280])('keeps Czech recovery actions usable at %ipx', async (width) => {
	await page.viewport(width, 568);
	overwriteGetLocale(() => 'cs');
	document.documentElement.classList.toggle('dark', width === 320);
	client.POST.mockResolvedValue({
		response: new Response(),
		data: { recoveryCodes: ['AAAAA-11111', 'BBBBB-22222'] }
	});
	await render(TwoFactorCard, { twoFactorEnabled: true, hasPassword: true });
	const regenerate = button(m.settings_twoFactor_regenerateCodes());
	const action = regenerate.element();
	expect(action.scrollWidth).toBeLessThanOrEqual(action.clientWidth);
	expect(action.clientHeight).toBeGreaterThanOrEqual(42);
	await regenerate.click();
	await page.getByLabelText(m.settings_twoFactor_password(), { exact: true }).fill('fixture');
	await button(m.settings_twoFactor_regenerateConfirm()).click();
	await userEvent.keyboard('{Escape}');
	await expect.element(page.getByText('AAAAA-11111')).toBeVisible();
	const dialog = page.getByRole('dialog').element();
	// The shared dialog border extends one pixel beyond the content.
	expect(dialog.scrollWidth).toBeLessThanOrEqual(dialog.clientWidth + 1);
	await expect.element(button(m.settings_twoFactor_done())).toBeDisabled();
	await page.getByRole('checkbox').click();
	await button(m.settings_twoFactor_done()).click();
	await expect.element(page.getByRole('dialog')).not.toBeInTheDocument();
	await regenerate.click();
	await expect
		.element(page.getByLabelText(m.settings_twoFactor_password(), { exact: true }))
		.toHaveValue('');
});

it('restores a profile after a failed save and discards only unsaved changes', async () => {
	client.PATCH.mockRejectedValue(new Error('offline'));
	const screen = await render(ProfileForm, { user });
	await page.getByLabelText('First Name').fill('Edited');
	await page.getByLabelText('Bio').fill('Private draft');
	await button('Save Changes').click();
	expect(client.PATCH).toHaveBeenCalledOnce();
	screen.unmount();
	expect(JSON.stringify(sessionStorage)).not.toContain('Private draft');
	await render(ProfileForm, { user: { ...user, lastName: 'Updated' } });
	await expect.element(page.getByLabelText('First Name')).toHaveValue('Edited');
	await expect.element(page.getByLabelText('Bio')).toHaveValue('Private draft');
	await button('Discard changes').click();
	await expect.element(page.getByLabelText('First Name')).toHaveValue(user.firstName);
	await expect.element(page.getByLabelText('Last Name')).toHaveValue('Updated');
	await expect.element(page.getByLabelText('Bio')).toHaveValue('');
});

it('asks before removing an avatar', async () => {
	await render(AvatarDialog, {
		open: true,
		hasAvatar: true,
		avatarUrl: null,
		displayName: 'Test User',
		initials: 'TU'
	});
	await button('Remove Avatar').click();
	await expect
		.element(page.getByRole('heading', { name: m.profile_avatar_remove() }))
		.toHaveFocus();
	await button('Cancel').click();
	expect(client.DELETE).not.toHaveBeenCalled();
	client.DELETE.mockResolvedValue({ response: new Response() });
	await button('Remove Avatar').click();
	await button('Remove Avatar').click();
	expect(client.DELETE).toHaveBeenCalledExactlyOnceWith('/api/users/me/avatar');
	await expect.element(page.getByRole('dialog')).not.toBeInTheDocument();
});

it('limits repeat verification requests', async () => {
	client.POST.mockResolvedValue({ response: new Response() });
	await render(EmailVerificationBanner);
	await button('Resend verification').click();
	expect(client.POST).toHaveBeenCalledExactlyOnceWith('/api/auth/email/resend-verification');
	await expect.element(page.getByRole('button', { name: /Wait/ })).toBeDisabled();
});

it('fits setup on a short phone and discards a late setup response', async () => {
	await page.viewport(320, 480);
	const stale = Promise.withResolvers<unknown>();
	client.POST.mockReturnValueOnce(stale.promise).mockResolvedValueOnce({
		response: new Response(),
		data: { sharedKey: 'A'.repeat(32), authenticatorUri: 'otpauth://totp/fixture?secret=AAAA' }
	});
	await render(TwoFactorCard, { twoFactorEnabled: false, hasPassword: true });
	await button('Enable 2FA').click();
	await userEvent.keyboard('{Escape}');
	await expect.element(page.getByRole('dialog')).not.toBeInTheDocument();
	await button('Enable 2FA').click();
	await expect.element(page.getByText('A'.repeat(32))).toBeVisible();
	stale.resolve({ response: new Response(null, { status: 400 }) });
	const dialog = page.getByRole('dialog').element();
	expect(dialog.scrollWidth).toBeLessThanOrEqual(dialog.clientWidth + 1);
	expect(dialog.getBoundingClientRect().height).toBeLessThanOrEqual(480);
	await button('Cancel').click();
	await expect.element(page.getByRole('dialog')).not.toBeInTheDocument();
});

it('keeps account key removal available after all assistant grants are lost', async () => {
	const endpoint = '/api/v1/assistant/personal-keys';
	const revision = '00000000-0000-0000-0000-000000000001';
	client.GET.mockImplementation(async (path: string) => ({
		response: new Response(),
		data:
			path === endpoint
				? { allowed: false, keys: [{ provider: 'Gateway', revision, usable: false }] }
				: path.endsWith('audit')
					? { items: [], pageNumber: 1, hasNextPage: false }
					: []
	}));
	const data = (permissions: string[]) =>
		({
			user: { ...user, permissions },
			assistantStatus: { personalModels: { Gateway: ['model'] } }
		}) as unknown as ComponentProps<typeof Settings>['data'];
	const screen = await render(Settings, { data: data(['assistant.personal_keys']) });
	await expect.element(button(m.assistant_keys_remove())).toBeVisible();
	await expect.element(button(m.assistant_keys_replace())).not.toBeInTheDocument();
	await screen.rerender({ data: data(['assistant.use']) });
	await expect.element(button(m.assistant_keys_remove())).toBeVisible();
	await expect.element(button(m.assistant_keys_add())).not.toBeInTheDocument();
	await expect.element(button(m.assistant_keys_replace())).not.toBeInTheDocument();
	await screen.rerender({ data: data([]) });
	await expect.element(button(m.assistant_keys_remove())).toBeVisible();
	await expect.element(button(m.assistant_keys_add())).not.toBeInTheDocument();
	await expect.element(button(m.assistant_keys_replace())).not.toBeInTheDocument();
	await button(m.assistant_keys_remove()).click();
	expect(client.DELETE).not.toHaveBeenCalled();
	client.DELETE.mockResolvedValueOnce({ response: new Response(null, { status: 204 }) });
	client.GET.mockResolvedValueOnce({
		response: new Response(),
		data: { allowed: false, keys: [] }
	});
	await button(m.assistant_keys_remove()).click();
	expect(client.DELETE).toHaveBeenCalledWith(
		endpoint + '/{revision}',
		expect.objectContaining({ params: { path: { revision } } })
	);
	await expect.element(button(m.assistant_keys_remove())).not.toBeInTheDocument();
	expect(client.PUT).not.toHaveBeenCalled();
});

it('updates password and 2FA controls after local changes and a route refresh', async () => {
	await page.viewport(320, 640);
	client.GET.mockImplementation(async (path: string) => ({
		response: new Response(),
		data: path.endsWith('personal-keys')
			? { allowed: false, keys: [] }
			: path.endsWith('audit')
				? { items: [], pageNumber: 1, hasNextPage: false }
				: []
	}));
	client.POST.mockResolvedValue({ response: new Response() });
	const data = (hasPassword: boolean, twoFactorEnabled: boolean) =>
		({ user: { ...user, hasPassword, twoFactorEnabled } }) as unknown as ComponentProps<
			typeof Settings
		>['data'];
	const screen = await render(Settings, { data: data(false, true) });
	expect(document.querySelectorAll('#security, #activity')).toHaveLength(2);
	await expect.element(button('Delete Account')).toBeDisabled();
	await page.getByLabelText('New Password', { exact: true }).fill('FixturePassword123');
	await page.getByLabelText('Confirm Password', { exact: true }).fill('FixturePassword123');
	await button('Set Password').click();
	await expect.element(button('Delete Account')).toBeEnabled();
	await expect.element(page.getByLabelText('New Password', { exact: true })).toHaveValue('');
	await button('Disable 2FA').click();
	const dialog = page.getByRole('dialog');
	await dialog.getByLabelText('Password', { exact: true }).fill('fixture');
	await dialog.getByRole('button', { name: 'Disable 2FA' }).click();
	await expect.element(button('Enable 2FA')).toBeVisible();
	await expect.element(dialog).not.toBeInTheDocument();
	await page.viewport(1440, 900);
	expect(refreshAll).toHaveBeenCalledTimes(2);
	await screen.rerender({ data: data(false, true) });
	await expect.element(button('Disable 2FA')).toBeDisabled();
	await expect.element(button('Delete Account')).toBeDisabled();
});

it('crops and uploads a synthetic avatar', async () => {
	await page.viewport(320, 568);
	client.PUT.mockResolvedValue({ response: new Response() });
	await render(AvatarDialog, {
		open: true,
		hasAvatar: false,
		avatarUrl: null,
		displayName: 'Test User',
		initials: 'TU'
	});
	const canvas = document.createElement('canvas');
	canvas.width = 128;
	canvas.height = 128;
	const blob = await new Promise<Blob>((resolve, reject) =>
		canvas.toBlob((value) => (value ? resolve(value) : reject(new Error('Missing fixture'))))
	);
	const files = new DataTransfer();
	files.items.add(new File([blob], 'fixture.png', { type: 'image/png' }));
	const input = document.querySelector<HTMLInputElement>('input[type=file]')!;
	input.files = files.files;
	input.dispatchEvent(new Event('change', { bubbles: true }));
	await button('Save Avatar').click();
	await expect.element(page.getByRole('dialog')).not.toBeInTheDocument();
	expect(client.PUT).toHaveBeenCalledWith(
		'/api/users/me/avatar',
		expect.objectContaining({ body: { File: expect.any(Blob) } })
	);
});
