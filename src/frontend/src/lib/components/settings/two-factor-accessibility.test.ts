import { afterEach, describe, expect, it, vi } from 'vitest';
import { render } from 'svelte/server';
import type * as DialogModule from '#lib/components/ui/dialog';
import { TwoFactorStep } from '#lib/components/auth';
import { getLocale, overwriteGetLocale } from '#lib/paraglide/runtime';
import TwoFactorSetupDialog from './TwoFactorSetupDialog.svelte';

vi.mock('#lib/components/ui/dialog', async (importOriginal) => {
	const actual = await importOriginal<typeof DialogModule>();
	const Content = (
		renderer: Parameters<typeof actual.Content>[0],
		props: Parameters<typeof actual.Content>[1]
	) => actual.Content(renderer, { ...props, portalProps: { disabled: true } });
	return { ...actual, Content };
});

const originalGetLocale = getLocale;

afterEach(() => overwriteGetLocale(originalGetLocale));

function renderStep(): string {
	return render(TwoFactorStep, {
		props: { challengeToken: 'test-challenge', onSuccess: async () => {}, onBack: () => {} }
	}).body;
}

function renderSetup(): string {
	return render(TwoFactorSetupDialog, { props: { open: true, onEnabled: () => {} } }).body;
}

function tags(body: string, name: string): string[] {
	return body.match(new RegExp(`<${name}\\b[^>]*>`, 'g')) ?? [];
}

function attribute(tag: string | undefined, name: string): string | undefined {
	return new RegExp(`\\s${name}="([^"]*)"`).exec(tag ?? '')?.[1];
}

function labelTarget(body: string, text: string): string | undefined {
	const label = [...body.matchAll(/(<label\b[^>]*>)(.*?)<\/label>/gs)].find((match) =>
		match[2]?.includes(text)
	);
	return attribute(label?.[1], 'for');
}

describe.each([
	{
		locale: 'en',
		stepLabel: 'Authentication code',
		setupLabel: 'Enter the 6-digit code from your app',
		qrAlt: 'QR code for setting up two-factor authentication',
		copyKey: 'Copy setup key'
	},
	{
		locale: 'cs',
		stepLabel: 'Ověřovací kód',
		setupLabel: 'Zadejte 6místný kód z vaší aplikace',
		qrAlt: 'QR kód pro nastavení dvoufaktorového ověření',
		copyKey: 'Kopírovat klíč pro nastavení'
	}
] as const)('two-factor accessible names in $locale', (expected) => {
	it.each([
		['TwoFactorStep', renderStep, expected.stepLabel],
		['TwoFactorSetupDialog', renderSetup, expected.setupLabel]
	])('labels the code input in %s', (_name, renderComponent, label) => {
		overwriteGetLocale(() => expected.locale);
		const body = renderComponent();
		const inputs = tags(body, 'input');

		expect(inputs).toHaveLength(1);
		expect(attribute(inputs[0], 'autocomplete')).toBe('one-time-code');
		const inputId = attribute(inputs[0], 'id');
		expect(inputId).toBeTruthy();
		expect(labelTarget(body, label)).toBe(inputId);
		expect(body.split(`id="${inputId}"`)).toHaveLength(2);
	});

	it('names the QR code and the copy key button', () => {
		overwriteGetLocale(() => expected.locale);
		const body = renderSetup();

		expect(tags(body, 'img').map((tag) => attribute(tag, 'alt'))).toEqual([expected.qrAlt]);
		expect(tags(body, 'button').map((tag) => attribute(tag, 'aria-label'))).toContain(
			expected.copyKey
		);
	});
});
