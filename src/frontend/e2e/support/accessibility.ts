import { AxeBuilder } from '@axe-core/playwright';
import { expect, type Page } from '@playwright/test';

const BLOCKING_IMPACTS = ['serious', 'critical'];

/**
 * Reports every serious or critical axe violation on the current page. The assertion is soft: the
 * test fails, but the flow goes on, so one run lists the violations of every page.
 */
export async function checkAccessibility(page: Page, name: string): Promise<void> {
	// A half-finished fade has a lower contrast than the page a user reads.
	await page.evaluate(async () => {
		const finite = document
			.getAnimations()
			.filter((animation) => animation.effect?.getComputedTiming().endTime !== Infinity);
		await Promise.allSettled(finite.map((animation) => animation.finished));
	});

	const { violations } = await new AxeBuilder({ page }).analyze();
	const blocking = violations
		.filter(({ impact }) => impact && BLOCKING_IMPACTS.includes(impact))
		.map(({ id, impact, helpUrl, nodes }) => ({
			rule: `${id} (${impact})`,
			helpUrl,
			targets: nodes.map(({ target, failureSummary }) => `${target.join(' ')}: ${failureSummary}`)
		}));
	expect.soft(blocking, `serious or critical axe violations: ${name}`).toEqual([]);
}
