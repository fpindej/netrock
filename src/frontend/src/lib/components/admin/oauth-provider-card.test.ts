import { beforeEach, describe, expect, it, vi } from 'vitest';
import type { Component, ComponentProps } from 'svelte';
import { render } from 'svelte/server';
import { refreshAll } from '$app/navigation';
import { browserClient } from '#lib/api';
import type * as AlertDialogModule from '#lib/components/ui/alert-dialog';
import type * as ButtonModule from '#lib/components/ui/button';
import type * as CardModule from '#lib/components/ui/card';
import type * as InputModule from '#lib/components/ui/input';
import type * as SwitchModule from '#lib/components/ui/switch';
import { toast } from '#lib/components/ui/sonner';
import type { OAuthProviderConfig } from '#lib/types';
import OAuthProviderCard from './OAuthProviderCard.svelte';

// No DOM is installed, so the mocks record the props the card passes. The props of the two roots
// hold the live state, so rendering them again shows the card and the dialog after an event.

type DialogProps = ComponentProps<typeof AlertDialogModule.Root>;
type CardProps = ComponentProps<typeof CardModule.Root>;
type ButtonProps = ComponentProps<typeof ButtonModule.Button>;
type SwitchProps = ComponentProps<typeof SwitchModule.Switch>;
type InputProps = ComponentProps<typeof InputModule.Input>;
type ActionProps = ComponentProps<typeof AlertDialogModule.Action>;

const mocks = vi.hoisted(() => ({
	dialogs: [] as unknown[],
	cards: [] as unknown[],
	buttons: [] as unknown[],
	switches: [] as unknown[],
	inputs: [] as unknown[],
	actions: [] as unknown[]
}));

vi.mock('#lib/components/ui/alert-dialog', async (importOriginal) => {
	const actual = await importOriginal<typeof AlertDialogModule>();
	const Root = (renderer: Parameters<typeof actual.Root>[0], props: DialogProps) => {
		mocks.dialogs.push(props);
		return actual.Root(renderer, props);
	};
	const Content = (
		renderer: Parameters<typeof actual.Content>[0],
		props: Parameters<typeof actual.Content>[1]
	) => actual.Content(renderer, { ...props, portalProps: { disabled: true } });
	const Action = (renderer: Parameters<typeof actual.Action>[0], props: ActionProps) => {
		mocks.actions.push(props);
		return actual.Action(renderer, props);
	};
	return { ...actual, Root, Content, Action };
});
vi.mock('#lib/components/ui/card', async (importOriginal) => {
	const actual = await importOriginal<typeof CardModule>();
	const Root = (renderer: Parameters<typeof actual.Root>[0], props: CardProps) => {
		mocks.cards.push(props);
		return actual.Root(renderer, props);
	};
	return { ...actual, Root };
});
vi.mock('#lib/components/ui/button', async (importOriginal) => {
	const actual = await importOriginal<typeof ButtonModule>();
	const Button = (renderer: Parameters<typeof actual.Button>[0], props: ButtonProps) => {
		mocks.buttons.push(props);
		return actual.Button(renderer, props);
	};
	return { ...actual, Button };
});
vi.mock('#lib/components/ui/switch', async (importOriginal) => {
	const actual = await importOriginal<typeof SwitchModule>();
	const Switch = (renderer: Parameters<typeof actual.Switch>[0], props: SwitchProps) => {
		mocks.switches.push(props);
		return actual.Switch(renderer, props);
	};
	return { ...actual, Switch };
});
vi.mock('#lib/components/ui/input', async (importOriginal) => {
	const actual = await importOriginal<typeof InputModule>();
	const Input = (renderer: Parameters<typeof actual.Input>[0], props: InputProps) => {
		mocks.inputs.push(props);
		return actual.Input(renderer, props);
	};
	return { ...actual, Input };
});

const PROVIDER: OAuthProviderConfig = {
	provider: 'Google',
	displayName: 'Google',
	isEnabled: true,
	clientId: 'client-id',
	hasClientSecret: true,
	source: 'database',
	version: '1'
};

const ok = () => Promise.resolve({ response: new Response(null, { status: 204 }) });
const conflict = () =>
	Promise.resolve({
		response: new Response(null, { status: 400 }),
		error: { code: 'external_auth_provider_config_conflict' }
	});
const counted = (count: number) =>
	Promise.resolve({ response: new Response(null, { status: 200 }), data: { count } });

async function renderCard(provider: Partial<OAuthProviderConfig> = {}) {
	const AlertDialog = await import('#lib/components/ui/alert-dialog');
	const Card = await import('#lib/components/ui/card');
	const current = { ...PROVIDER, ...provider };
	const { body } = render(OAuthProviderCard, { props: { provider: current, canManage: true } });
	expect(body).toContain('Google');
	const dialog = mocks.dialogs[0] as DialogProps;
	const card = mocks.cards[0] as CardProps;
	const showCard = () => render(Card.Root as Component<CardProps>, { props: card }).body;
	const showDialog = () =>
		render(AlertDialog.Root as Component<DialogProps>, { props: dialog }).body;
	const click = (props: { onclick?: unknown }) => (props.onclick as () => Promise<void>)();
	return {
		reload: (changes: Partial<OAuthProviderConfig>) => Object.assign(current, changes),
		values: () => {
			showCard();
			return mocks.inputs.slice(-2).map((input) => (input as InputProps).value);
		},
		showDialog,
		isDialogOpen: () => dialog.open,
		dismiss: () => (dialog.open = false),
		toggle: (value: boolean) => (mocks.switches.at(-1) as SwitchProps).onCheckedChange?.(value),
		type: (index: number, value: string) => ((mocks.inputs[index] as InputProps).value = value),
		save: () => click(mocks.buttons.at(-1) as ButtonProps),
		confirm: () => {
			showDialog();
			return click(mocks.actions.at(-1) as ActionProps);
		},
		// Without Save: server rendering computes its dirty state only once.
		controls: () => {
			showCard();
			return {
				checked: (mocks.switches.at(-1) as SwitchProps).checked,
				disabled: [
					(mocks.switches.at(-1) as SwitchProps).disabled,
					...mocks.inputs.slice(-2).map((input) => (input as InputProps).disabled)
				]
			};
		}
	};
}

beforeEach(() => {
	for (const calls of Object.values(mocks)) calls.length = 0;
	vi.mocked(refreshAll).mockReset();
	vi.spyOn(toast, 'success').mockReturnValue('');
	vi.spyOn(toast, 'error').mockReturnValue('');
});

describe('OAuthProviderCard', () => {
	it.each([
		[true, false],
		[false, true]
	] as const)(
		'checks stored secret availability (%s) before allowing a connection test',
		async (hasClientSecret, disabled) => {
			await renderCard({ hasClientSecret });
			expect((mocks.buttons.at(-2) as ButtonProps).disabled).toBe(disabled);
		}
	);
	const mockGet = () => vi.spyOn(browserClient, 'GET');
	const mockPut = () => vi.spyOn(browserClient, 'PUT').mockImplementation(ok as never);
	const putBody = (put: ReturnType<typeof mockPut>, call = 0) =>
		(put.mock.calls[call]?.[1] as unknown as { body: unknown }).body;

	it('asks with the count before disabling, and saves once confirmed', async () => {
		const get = mockGet().mockReturnValue(counted(3) as never);
		const put = mockPut();
		const card = await renderCard();
		card.toggle(false);
		await card.save();

		expect(get).toHaveBeenCalledExactlyOnceWith(
			'/api/v1/admin/oauth-providers/{provider}/dependent-users',
			{ params: { path: { provider: 'Google' } }, cache: 'no-store' }
		);
		expect(put).not.toHaveBeenCalled();
		expect(card.isDialogOpen()).toBe(true);
		expect(card.showDialog()).toContain('role="alertdialog"');
		expect(card.showDialog()).toContain('3 users can sign in only through Google.');

		await card.confirm();
		expect(put).toHaveBeenCalledOnce();
		expect(putBody(put)).toEqual({
			isEnabled: false,
			clientId: 'client-id',
			clientSecret: undefined,
			expectedVersion: '1'
		});
		expect(card.isDialogOpen()).toBe(false);
		expect(refreshAll).toHaveBeenCalledOnce();
	});

	it('cancel sends nothing, turns the switch back on and keeps typed credentials', async () => {
		mockGet().mockReturnValue(counted(1) as never);
		const put = mockPut();
		const card = await renderCard();
		card.toggle(false);
		card.type(0, 'new-id');
		await card.save();
		card.dismiss();

		expect(put).not.toHaveBeenCalled();
		expect(card.isDialogOpen()).toBe(false);
		expect(card.controls()).toEqual({ checked: true, disabled: [false, false, false] });

		await card.save();
		expect(putBody(put)).toMatchObject({ isEnabled: true, clientId: 'new-id' });
	});

	it('counts again on every attempt', async () => {
		mockGet()
			.mockReturnValueOnce(counted(1) as never)
			.mockReturnValueOnce(counted(5) as never);
		mockPut();
		const card = await renderCard();
		card.toggle(false);
		await card.save();
		card.dismiss();
		card.toggle(false);
		await card.save();

		expect(card.showDialog()).toContain('5 users can sign in only through Google.');
	});

	it('disables without asking when nobody depends on the provider', async () => {
		mockGet().mockReturnValue(counted(0) as never);
		const put = mockPut();
		const card = await renderCard();
		card.toggle(false);
		await card.save();

		expect(card.isDialogOpen()).toBe(false);
		expect(putBody(put)).toMatchObject({ isEnabled: false });
	});

	it.each([
		['enabling', { isEnabled: false }, true],
		['editing credentials while enabled', { isEnabled: true }, true],
		['editing credentials while disabled', { isEnabled: false }, false]
	])('does not count or ask when %s', async (_name, provider, isEnabled) => {
		const get = mockGet();
		const put = mockPut();
		const card = await renderCard(provider);
		card.toggle(isEnabled);
		card.type(1, 'new-secret');
		await card.save();

		expect(get).not.toHaveBeenCalled();
		expect(card.isDialogOpen()).toBe(false);
		expect(putBody(put)).toEqual({
			isEnabled,
			clientId: 'client-id',
			clientSecret: 'new-secret',
			expectedVersion: '1'
		});
	});

	it.each([
		['fails', () => Promise.resolve({ response: new Response(null, { status: 500 }) })],
		['is missing', () => Promise.resolve({ response: new Response(), data: {} })],
		['is negative', () => counted(-1)],
		['is fractional', () => counted(0.5)],
		['has no body', () => Promise.resolve({ response: new Response(null, { status: 200 }) })],
		['throws', () => Promise.reject(new TypeError('Failed to fetch'))]
	])('does not disable when the count %s', async (_name, respond) => {
		mockGet().mockImplementation(respond as never);
		const put = mockPut();
		const card = await renderCard();
		card.toggle(false);
		await card.save();

		expect(put).not.toHaveBeenCalled();
		expect(card.isDialogOpen()).toBe(false);
		expect(toast.error).toHaveBeenCalledExactlyOnceWith(
			'Could not check which users depend on this provider, so nothing was saved. Please try again.'
		);
		expect(card.controls()).toEqual({ checked: false, disabled: [false, false, false] });
	});

	it('locks the card and ignores another save while counting', async () => {
		const { promise, resolve } = Promise.withResolvers();
		const get = mockGet().mockReturnValue(promise as never);
		const card = await renderCard();
		card.toggle(false);
		const saved = card.save();
		await card.save();

		expect(get).toHaveBeenCalledOnce();
		expect(card.controls().disabled).toEqual([true, true, true]);
		resolve(await counted(2));
		await saved;
		expect(card.isDialogOpen()).toBe(true);
	});

	it('confirms once and stays open until the save settles', async () => {
		mockGet().mockReturnValue(counted(2) as never);
		const { promise, resolve } = Promise.withResolvers();
		const put = vi.spyOn(browserClient, 'PUT').mockReturnValue(promise as never);
		const card = await renderCard();
		card.toggle(false);
		await card.save();
		const confirmed = card.confirm();
		await card.confirm();
		card.dismiss();

		expect(put).toHaveBeenCalledOnce();
		expect(card.isDialogOpen()).toBe(true);
		resolve(await ok());
		await confirmed;
		expect(card.isDialogOpen()).toBe(false);
	});

	it.each([
		['failed', () => Promise.resolve({ response: new Response(null, { status: 500 }) })],
		['thrown', () => Promise.reject(new TypeError('Failed to fetch'))]
	])('closes after a %s save so the next one counts again', async (_name, respond) => {
		const get = mockGet().mockImplementation((() => counted(2)) as never);
		vi.spyOn(browserClient, 'PUT').mockImplementation(respond as never);
		const card = await renderCard();
		card.toggle(false);
		await card.save();
		await card.confirm();

		expect(card.isDialogOpen()).toBe(false);
		expect(toast.error).toHaveBeenCalledExactlyOnceWith('Failed to save provider configuration.');
		expect(toast.success).not.toHaveBeenCalled();

		await card.save();
		expect(get).toHaveBeenCalledTimes(2);
		expect(card.isDialogOpen()).toBe(true);
	});

	it('shows the current configuration after a conflict and saves on top of it', async () => {
		const get = mockGet().mockReturnValue(counted(2) as never);
		const put = mockPut().mockImplementationOnce(conflict as never);
		const card = await renderCard({ isEnabled: false });
		vi.mocked(refreshAll).mockImplementation(() => {
			card.reload({ isEnabled: true, clientId: 'current-id', version: '2' });
			return Promise.resolve();
		});
		card.type(0, 'stale-id');
		card.type(1, 'stale-secret');
		await card.save();

		expect(putBody(put)).toMatchObject({ isEnabled: false, expectedVersion: '1' });
		expect(toast.success).not.toHaveBeenCalled();
		expect(toast.error).toHaveBeenCalledExactlyOnceWith(
			'The provider configuration changed in the meantime, so nothing was saved. Review the current settings and make your changes again.'
		);
		expect(card.controls()).toEqual({ checked: true, disabled: [false, false, false] });
		expect(card.values()).toEqual(['current-id', '']);

		card.toggle(false);
		await card.save();
		expect(get).toHaveBeenCalledOnce();
		expect(card.isDialogOpen()).toBe(true);
		expect(put).toHaveBeenCalledOnce();

		await card.confirm();
		expect(putBody(put, 1)).toMatchObject({
			isEnabled: false,
			clientId: 'current-id',
			expectedVersion: '2'
		});
	});

	it('closes the dialog and shows the current configuration when a disable conflicts', async () => {
		mockGet().mockReturnValue(counted(2) as never);
		mockPut().mockImplementationOnce(conflict as never);
		const card = await renderCard();
		vi.mocked(refreshAll).mockImplementation(() => {
			card.reload({ clientId: 'current-id', version: '2' });
			return Promise.resolve();
		});
		card.toggle(false);
		await card.save();
		await card.confirm();

		expect(card.isDialogOpen()).toBe(false);
		expect(card.controls().checked).toBe(true);
		expect(card.values()).toEqual(['current-id', '']);
	});

	it('keeps the version its values came from when the page data reloads during an edit', async () => {
		mockGet();
		const put = mockPut();
		const card = await renderCard({ isEnabled: false });
		card.type(1, 'new-secret');
		card.reload({ isEnabled: true, version: '2' });
		await card.save();

		expect(putBody(put)).toMatchObject({ isEnabled: false, expectedVersion: '1' });
	});

	it('sends the new version with the next save after a successful one', async () => {
		const put = mockPut();
		const card = await renderCard();
		vi.mocked(refreshAll).mockImplementationOnce(() => {
			card.reload({ clientId: 'second-id', version: '2' });
			return Promise.resolve();
		});
		card.type(0, 'second-id');
		await card.save();
		card.type(0, 'third-id');
		await card.save();

		expect(putBody(put, 1)).toMatchObject({ clientId: 'third-id', expectedVersion: '2' });
	});

	it('keeps typed values after a failure that is not a conflict', async () => {
		mockPut().mockImplementation((() =>
			Promise.resolve({ response: new Response(null, { status: 500 }) })) as never);
		const card = await renderCard();
		card.type(0, 'new-id');
		card.type(1, 'new-secret');
		await card.save();

		expect(refreshAll).not.toHaveBeenCalled();
		expect(card.values()).toEqual(['new-id', 'new-secret']);
	});
});
