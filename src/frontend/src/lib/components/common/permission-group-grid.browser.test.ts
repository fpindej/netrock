import { describe, expect, it, vi } from 'vitest';
import { render } from 'vitest-browser-svelte';
import PermissionGroupGrid, { type PermissionGridGroup } from './PermissionGroupGrid.svelte';

// The platform defaults (raw ids, `perm-` prefix, lock reason) are pinned through
// RolePermissionEditor in admin/role-permission-editor.browser.test.ts and admin/role-detail.test.ts.
// These cover what the workspace editor adds: friendly labels and a distinct id prefix.

const GROUPS: PermissionGridGroup[] = [
	{ category: 'Roles', permissions: ['roles.view'] },
	{ category: 'Assistant', permissions: ['assistant.use', 'assistant.premium'] }
];

const LABELS: Record<string, string> = {
	'roles.view': 'View roles',
	'assistant.use': 'Use the assistant',
	'assistant.premium': 'Use higher-cost models'
};

function label(code: string): string {
	return LABELS[code] ?? code;
}

describe('PermissionGroupGrid', () => {
	it('names each checkbox by its label and prefixes every id', async () => {
		const screen = await render(PermissionGroupGrid, {
			groups: GROUPS,
			selected: ['assistant.use'],
			grantable: null,
			idPrefix: 'workspace-perm',
			label,
			onchange: vi.fn()
		});

		await expect.element(screen.getByRole('heading', { name: 'Roles' })).toBeVisible();
		await expect.element(screen.getByRole('heading', { name: 'Assistant' })).toBeVisible();
		const assistant = screen.getByRole('checkbox', { name: 'Use the assistant', exact: true });
		await expect.element(assistant).toBeChecked();
		await expect.element(assistant).toHaveAttribute('id', 'workspace-perm-assistant.use');
		await expect
			.element(screen.getByRole('checkbox', { name: 'View roles', exact: true }))
			.not.toBeChecked();
		expect(screen.container.querySelector('[id^="perm-"]')).toBeNull();
		expect(screen.container.querySelector('.font-mono')).toBeNull();
	});

	it('reports the toggled selection by key, not by label', async () => {
		const onchange = vi.fn();
		const screen = await render(PermissionGroupGrid, {
			groups: GROUPS,
			selected: ['assistant.use'],
			grantable: null,
			label,
			onchange
		});

		await screen.getByRole('checkbox', { name: 'Use higher-cost models' }).click();

		expect(onchange).toHaveBeenCalledExactlyOnceWith(['assistant.use', 'assistant.premium']);
	});

	it('shows a read-only selection without allowing changes or claiming a lock', async () => {
		const onchange = vi.fn();
		const screen = await render(PermissionGroupGrid, {
			groups: [{ category: 'Assistant', permissions: ['assistant.use'] }],
			selected: ['assistant.use'],
			disabled: true,
			grantable: null,
			unheldReason: 'You do not hold this',
			label,
			onchange
		});
		const checkbox = screen.getByRole('checkbox', { name: 'Use the assistant' });

		await expect.element(checkbox).toBeChecked();
		await expect.element(checkbox).toBeDisabled();
		await checkbox.click({ force: true });

		expect(onchange).not.toHaveBeenCalled();
		await expect.element(screen.getByText('You do not hold this')).not.toBeInTheDocument();
	});
});
