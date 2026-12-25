import { beforeEach, describe, expect, it, vi } from 'vitest';
import { render } from 'svelte/server';
import type * as DialogModule from '#lib/components/ui/dialog';
import type * as StateModule from '#lib/state';
import { buttonClassesFor, buttonMarkupFor } from '../../../test-utils';
import TwoFactorRecoveryCodesDialog from './TwoFactorRecoveryCodesDialog.svelte';
import TwoFactorSetupDialog from './TwoFactorSetupDialog.svelte';

// The server returns recovery codes once, after it has replaced the old ones, so neither dialog may
// be dismissed by accident while it shows them, and Done waits until they are saved. There is no DOM
// here: the dialogs are server-rendered on the codes step, and the props that make bits-ui ignore
// Escape and outside clicks are read from their Dialog.Content.

type ContentProps = Parameters<typeof DialogModule.Content>[1];

const mocks = vi.hoisted(() => ({
	codes: [] as string[],
	confirmed: false,
	content: undefined as unknown
}));

vi.mock('#lib/state', async (importOriginal) => {
	const actual = await importOriginal<typeof StateModule>();
	return {
		...actual,
		createRecoveryCodes: () => {
			const recovery = actual.createRecoveryCodes();
			recovery.show(mocks.codes);
			recovery.confirmed = mocks.confirmed;
			return recovery;
		}
	};
});

vi.mock('#lib/components/ui/dialog', async (importOriginal) => {
	const actual = await importOriginal<typeof DialogModule>();
	const Content = (renderer: Parameters<typeof actual.Content>[0], props: ContentProps) => {
		mocks.content = props;
		// Rendered in place, so a server render includes the content
		return actual.Content(renderer, { ...props, portalProps: { disabled: true } });
	};
	return { ...actual, Content };
});

const CODES = ['AAAAA-11111', 'BBBBB-22222'];
const DIALOGS = [
	[
		'TwoFactorRecoveryCodesDialog',
		() => render(TwoFactorRecoveryCodesDialog, { props: { open: true } }).body
	],
	[
		'TwoFactorSetupDialog',
		() => render(TwoFactorSetupDialog, { props: { open: true, onEnabled: () => {} } }).body
	]
] as const;

function isDoneDisabled(body: string): boolean {
	return /\sdisabled(=""|\s|>)/.test(buttonMarkupFor(body, 'Done'));
}

beforeEach(() => {
	mocks.codes = CODES;
	mocks.confirmed = false;
	mocks.content = undefined;
});

describe.each(DIALOGS)('%s on the codes step', (_name, renderDialog) => {
	it('ignores Escape and outside clicks and has no close button', () => {
		const body = renderDialog();

		expect(mocks.content).toMatchObject({
			escapeKeydownBehavior: 'ignore',
			interactOutsideBehavior: 'ignore',
			showCloseButton: false
		});
		expect(body).toContain('AAAAA-11111');
		expect(body).toContain('BBBBB-22222');
		expect(body).not.toContain('Close');
	});

	it('keeps Done disabled until the codes are saved', () => {
		expect(isDoneDisabled(renderDialog())).toBe(true);

		mocks.confirmed = true;
		expect(isDoneDisabled(renderDialog())).toBe(false);
	});

	it('offers copy, download and a labelled confirmation, all 44px tall', () => {
		const body = renderDialog();

		expect(buttonClassesFor(body, 'Copy All')).toContain('min-h-11');
		expect(buttonClassesFor(body, 'Download .txt')).toContain('min-h-11');
		expect(buttonClassesFor(body, 'Done')).toContain('min-h-11');
		expect(body).toMatch(
			/<label[^>]*for="recoveryCodesSaved"[^>]*class="[^"]*min-h-11|<label[^>]*class="[^"]*min-h-11[^"]*"[^>]*for="recoveryCodesSaved"/
		);
		expect(body).toContain('id="recoveryCodesSaved"');
	});
});

describe('before the codes step', () => {
	it.each(DIALOGS)('lets Escape close %s', (_name, renderDialog) => {
		mocks.codes = [];
		renderDialog();

		expect(mocks.content).toMatchObject({ escapeKeydownBehavior: 'close' });
	});
});
