import { describe, expect, it, vi } from 'vitest';
import { render } from 'svelte/server';
import type { Cooldown } from '#lib/state';
import { buttonClassesFor, MOCK_USER } from '../../../../test-utils';
import Page from './+page.svelte';

// Both ways of moving a role (drag and drop on the ladder, the Move dialog) must hold one
// rate-limit cooldown, so a limit hit by either disables both.

const received = vi.hoisted(() => ({ ladder: [] as unknown[], dialog: [] as unknown[] }));

vi.mock('#lib/components/admin', async (importOriginal) => {
	const original = await importOriginal<typeof import('#lib/components/admin')>();
	type Ladder = typeof original.RoleLadder;
	type Dialog = typeof original.RolePlacementDialog;
	const RoleLadder = ((renderer, props) => {
		received.ladder.push(props.cooldown);
		return original.RoleLadder(renderer, props);
	}) as Ladder;
	const RolePlacementDialog = ((renderer, props) => {
		received.dialog.push(props.cooldown);
		return original.RolePlacementDialog(renderer, props);
	}) as Dialog;
	return { ...original, RoleLadder, RolePlacementDialog };
});

const data = {
	user: {
		...MOCK_USER,
		roles: [...MOCK_USER.roles],
		permissions: ['platform.roles.view', 'platform.roles.manage']
	},
	roles: [],
	authority: null,
	authorityLoadFailed: false
};

describe('admin roles page', () => {
	it('warns when caller authority could not be loaded', () => {
		const { body } = render(Page, {
			props: { data: { ...data, authorityLoadFailed: true } } as never
		});
		expect(body).toContain('Could not load your level');
	});

	it('gives the ladder and the Move dialog the same cooldown', () => {
		received.ladder.length = 0;
		received.dialog.length = 0;
		// The markup renders when the body is read.
		expect(render(Page, { props: { data } as never }).body).not.toBe('');

		expect(received.ladder).toHaveLength(1);
		expect(received.dialog).toHaveLength(1);
		const [ladderCooldown] = received.ladder as (Cooldown | undefined)[];
		expect(ladderCooldown).toBeDefined();
		expect(received.dialog[0]).toBe(ladderCooldown);
	});

	it('renders Create Role at least 44px tall', () => {
		const { body } = render(Page, { props: { data } as never });
		expect(buttonClassesFor(body, 'Create Role')).toContain('min-h-11');
	});
});
