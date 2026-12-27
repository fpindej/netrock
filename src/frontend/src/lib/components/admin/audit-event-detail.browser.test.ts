import { expect, it, vi } from 'vitest';
import { page } from 'vitest/browser';
import { render } from 'vitest-browser-svelte';
import * as m from '#lib/paraglide/messages';
import AuditEventDetailDialog from './AuditEventDetailDialog.svelte';
import '../../../styles/index.css';

const event = {
	id: '00000000-0000-0000-0000-000000000001',
	userId: '00000000-0000-0000-0000-000000000002',
	targetEntityId: '00000000-0000-0000-0000-000000000003',
	targetEntityType: 'User',
	action: 'AdminLockUser',
	createdAt: '2026-04-04T11:00:00Z'
};

it('keeps audit IDs selectable when copying fails and gates account links independently', async () => {
	await page.viewport(320, 740);
	const screen = await render(AuditEventDetailDialog, { open: true, event, showActor: true });
	const dialog = page.getByRole('dialog');
	await expect.element(dialog).toBeVisible();
	expect(dialog.element().querySelector('a')).toBeNull();
	const write = vi.spyOn(navigator.clipboard, 'writeText').mockRejectedValue(new Error('Denied'));
	try {
		await dialog
			.getByRole('button', { name: m.entity_id_copy({ label: m.audit_detail_targetId() }) })
			.click();
		expect(write).toHaveBeenCalledExactlyOnceWith(event.targetEntityId);
		const id = dialog.getByText(event.targetEntityId);
		await expect.element(id).toBeVisible();
		expect(getComputedStyle(id.element()).userSelect).toBe('all');
	} finally {
		write.mockRestore();
	}
	await screen.rerender({ linkUsers: true });
	expect(
		Array.from(dialog.element().querySelectorAll('a'), (link) => link.getAttribute('href'))
	).toEqual(['/admin/users/' + event.userId, '/admin/users/' + event.targetEntityId]);
	const bounds = dialog.element().getBoundingClientRect();
	for (const element of dialog.element().querySelectorAll('bdi, button, a')) {
		const rect = element.getBoundingClientRect();
		expect(rect.left).toBeGreaterThanOrEqual(bounds.left);
		expect(rect.right).toBeLessThanOrEqual(bounds.right);
		if (element instanceof HTMLElement && element.clientWidth > 0)
			expect(element.scrollWidth).toBe(element.clientWidth);
	}
	await screen.rerender({ linkUsers: false, showActor: false });
	expect(dialog.element().querySelector('a')).toBeNull();
	expect(dialog.element().textContent).not.toContain(event.userId);
});
