import { describe, expect, it, vi } from 'vitest';
import { page } from 'vitest/browser';
import { render } from 'vitest-browser-svelte';
import { browserClient } from '#lib/api';
import { toast } from '#lib/components/ui/sonner';
import CreateUserDialog from './CreateUserDialog.svelte';

describe('Invite User', () => {
	it('keeps the email and allows retry after validation and a failed request', async () => {
		const post = vi
			.spyOn(browserClient, 'POST')
			.mockResolvedValueOnce({
				response: new Response(null, { status: 422 }),
				error: { errors: { Email: ['Check this address'] } }
			} as never)
			.mockRejectedValueOnce(new TypeError('offline'))
			.mockResolvedValueOnce({ response: new Response(null, { status: 204 }), data: undefined });
		const error = vi.spyOn(toast, 'error');
		await render(CreateUserDialog, { open: true, userId: 'operator' });
		const email = page.getByRole('textbox', { name: 'Email' });
		const invite = page.getByRole('button', { name: 'Invite User' });
		await email.fill('test@example.com');
		await invite.click();
		await expect.element(page.getByText('Check this address')).toBeVisible();
		await expect.element(email).toHaveAttribute('aria-invalid', 'true');
		await invite.click();
		await vi.waitFor(() => expect(error).toHaveBeenCalledWith('Failed to invite user'));
		await expect.element(email).toHaveValue('test@example.com');
		await invite.click();
		await expect.element(invite).not.toBeInTheDocument();
		expect(post).toHaveBeenCalledTimes(3);
	});
});
