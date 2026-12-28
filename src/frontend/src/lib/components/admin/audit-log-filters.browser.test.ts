import { describe, expect, it, vi } from 'vitest';
import { cdp } from 'vitest/browser';
import '../../../styles/index.css';
import { render } from 'vitest-browser-svelte';
import AuditLogFilters from './AuditLogFilters.svelte';
import { EMPTY_AUDIT_LOG_FILTERS, type AuditLogFilters as Filters } from '#lib/utils/audit-log.ts';

const ACTOR = '3f2504e0-4f89-11d3-9a0c-0305e82c3301';

async function renderFilters(filters: Filters = { ...EMPTY_AUDIT_LOG_FILTERS }) {
	const onApply = vi.fn<(filters: Filters) => void>();
	const screen = await render(AuditLogFilters, { filters, onApply, total: 37 });
	return { screen, onApply };
}

describe('AuditLogFilters', () => {
	it.each(['no-preference', 'reduce'])(
		'keeps filters usable while the chevron turns (%s)',
		async (motion) => {
			await cdp().send('Emulation.setEmulatedMedia', {
				features: [{ name: 'prefers-reduced-motion', value: motion }]
			});
			try {
				const { screen } = await renderFilters();
				const summary = screen.getByText('Filters', { exact: true }).element().closest('summary')!;
				const arrow = summary.querySelector('svg:last-child')!;
				const target = screen.getByLabelText('Target ID');
				expect(getComputedStyle(arrow).transitionDuration).toBe(
					motion === 'reduce' ? '0s' : '0.2s'
				);
				summary.click();
				await expect.element(target).toBeVisible();
				summary.click();
				summary.click();
				await Promise.all(arrow.getAnimations().map((animation) => animation.finished));
				expect(getComputedStyle(arrow).rotate).toBe('180deg');
				await expect.element(target).toBeVisible();
			} finally {
				await cdp().send('Emulation.setEmulatedMedia', { features: [] });
			}
		}
	);

	it('applies the typed filters, trimmed', async () => {
		const { screen, onApply } = await renderFilters();
		await expect.element(screen.getByLabelText('Target ID')).not.toBeVisible();
		await screen.getByText('Filters', { exact: true }).click();

		await screen.getByLabelText('Performed by (user ID)').fill(`  ${ACTOR} `);
		await screen.getByLabelText('From (UTC)').fill('2026-01-01');
		await screen.getByLabelText('To (UTC)').fill('2026-01-31');
		await screen.getByRole('button', { name: 'Apply filters' }).click();

		expect(onApply).toHaveBeenCalledExactlyOnceWith({
			...EMPTY_AUDIT_LOG_FILTERS,
			actor: ACTOR,
			from: '2026-01-01',
			to: '2026-01-31'
		});
	});

	it('keeps the filters from the URL, showing the action by its label', async () => {
		const { screen, onApply } = await renderFilters({
			...EMPTY_AUDIT_LOG_FILTERS,
			action: 'AdminSetRolePermissions',
			targetType: 'Role'
		});

		await expect.element(screen.getByText('Active filters')).toBeInTheDocument();
		await expect.element(screen.getByText('37 events')).toHaveAttribute('aria-hidden', 'true');
		await expect.element(screen.getByLabelText('Action')).toHaveTextContent('Permissions updated');
		await screen.getByRole('button', { name: 'Apply filters' }).click();

		expect(onApply).toHaveBeenCalledWith(
			expect.objectContaining({ action: 'AdminSetRolePermissions', targetType: 'Role' })
		);
	});

	it('refuses a malformed id and says why', async () => {
		const { screen, onApply } = await renderFilters();
		await expect.element(screen.getByLabelText('Target ID')).not.toBeVisible();
		await screen.getByText('Filters', { exact: true }).click();
		const target = screen.getByLabelText('Target ID');

		await target.fill('42');
		await screen.getByRole('button', { name: 'Apply filters' }).click();

		expect(onApply).not.toHaveBeenCalled();
		await expect.element(target).toHaveAttribute('aria-invalid', 'true');
		await expect.element(screen.getByText(/Enter a full ID/)).toBeVisible();
	});

	it('flags a reversed range at once and refuses to apply it', async () => {
		const { screen, onApply } = await renderFilters({
			...EMPTY_AUDIT_LOG_FILTERS,
			from: '2026-02-01',
			to: '2026-01-01'
		});

		await expect
			.element(screen.getByText('The end date must not be before the start date.'))
			.toBeVisible();
		await screen.getByRole('button', { name: 'Apply filters' }).click();

		expect(onApply).not.toHaveBeenCalled();
	});

	it('offers Clear filters only while filters are set', async () => {
		const empty = await renderFilters();
		await expect
			.element(empty.screen.getByRole('button', { name: 'Clear filters' }))
			.not.toBeInTheDocument();
		empty.screen.unmount();

		const { screen, onApply } = await renderFilters({ ...EMPTY_AUDIT_LOG_FILTERS, actor: ACTOR });
		await screen.getByRole('button', { name: 'Clear filters' }).click();

		expect(onApply).toHaveBeenCalledExactlyOnceWith(EMPTY_AUDIT_LOG_FILTERS);
	});
});
