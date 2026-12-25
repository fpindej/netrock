import { describe, expect, it } from 'vitest';
import { render } from 'vitest-browser-svelte';
import { ProviderIcon } from '#lib/components/oauth';

/** A shape or brand color that appears only in the given provider's logo. */
const markers = {
	Google: '[fill="#4285F4"]',
	GitHub: 'path[d^="M12 2C6.477 2"]',
	Discord: '[fill="#5865F2"]',
	Apple: 'path[d^="M17.05 20.28"]',
	Microsoft: 'rect[fill="#F25022"]',
	LinkedIn: '[fill="#0A66C2"]',
	GitLab: '[fill="#FC6D26"]',
	Facebook: '[fill="#1877F2"]',
	Slack: '[fill="#E01E5A"]',
	Twitch: '[fill="#9146FF"]'
};

describe('ProviderIcon', () => {
	it.each(Object.keys(markers))('renders only the %s icon', async (provider) => {
		const { container } = await render(ProviderIcon, { provider, class: 'h-5 w-5' });

		const matches = Object.entries(markers)
			.filter(([, marker]) => container.querySelector(marker) !== null)
			.map(([name]) => name);
		expect(matches).toEqual([provider]);

		const icons = container.querySelectorAll('svg');
		expect(icons).toHaveLength(1);
		expect(icons[0]?.getAttribute('class')).toBe('h-5 w-5');
		expect(icons[0]?.getAttribute('aria-hidden')).toBe('true');
	});

	it('renders nothing for an unknown provider', async () => {
		const { container } = await render(ProviderIcon, { provider: 'Unknown' });

		expect(container.querySelector('svg')).toBeNull();
	});
});
