import { describe, expect, it } from 'vitest';
import { render } from 'svelte/server';
import type { RolePlacementOption } from '#lib/types/index.ts';
import { getPlacementDialogLayout } from './role-placement';
import RolePlacementPicker from './RolePlacementPicker.svelte';

// Layout contracts of the Move dialog on a short landscape screen (a phone on its side, such as
// 568x320): with an error shown, the dialog itself must not scroll and the preview gets a
// full-height column of its own, the buttons sitting under the places instead of under both.
// Sizes were measured in the running app; these tests guard the classes that produce them.

function classesOf(className: string): string[] {
	return className.split(/\s+/).filter(Boolean);
}

describe('getPlacementDialogLayout', () => {
	it('tightens the padding and gaps on a short landscape screen and keeps the rest', () => {
		const { content } = getPlacementDialogLayout({ error: false, picker: true });

		expect(classesOf(content)).toEqual(
			expect.arrayContaining([
				'max-h-[calc(100dvh-2rem)]',
				'overflow-y-auto',
				'sm:max-w-3xl',
				'landscape-short:p-4',
				'landscape-short:gap-3',
				'landscape-short:max-h-[calc(100dvh-1rem)]'
			])
		);
	});

	it('stacks the form everywhere but on a short landscape screen, where it is two columns', () => {
		const form = classesOf(getPlacementDialogLayout({ error: false, picker: true }).form);

		expect(form).toEqual(expect.arrayContaining(['flex', 'flex-col', 'gap-4']));
		expect(form).toEqual(
			expect.arrayContaining([
				'landscape-short:grid',
				'landscape-short:grid-cols-[minmax(0,1fr)_minmax(0,1fr)]',
				'landscape-short:grid-rows-[minmax(0,1fr)_auto]'
			])
		);
	});

	it('gives an error its own row across both columns and the description to screen readers', () => {
		const layout = getPlacementDialogLayout({ error: true, picker: true });

		expect(classesOf(layout.form)).toContain('landscape-short:grid-rows-[auto_minmax(0,1fr)_auto]');
		expect(classesOf(layout.form)).not.toContain('landscape-short:grid-rows-[minmax(0,1fr)_auto]');
		expect(classesOf(layout.alert)).toEqual(
			expect.arrayContaining(['shrink-0', 'landscape-short:col-span-2', 'landscape-short:py-2'])
		);
		expect(classesOf(layout.description)).toEqual(['landscape-short:sr-only']);
		expect(getPlacementDialogLayout({ error: false, picker: true }).description).toBe('');
	});

	it('puts the buttons under the places', () => {
		const footer = classesOf(getPlacementDialogLayout({ error: false, picker: true }).footer);

		expect(footer).toEqual(
			expect.arrayContaining(['landscape-short:flex-row', 'landscape-short:col-start-1'])
		);
	});

	it('keeps one column while the places load, failed or are empty', () => {
		const layout = getPlacementDialogLayout({ error: true, picker: false });

		expect(classesOf(layout.form)).toEqual(expect.arrayContaining(['flex', 'flex-col']));
		expect(layout.form).not.toContain('landscape-short:grid');
		expect(layout.alert).not.toContain('col-span');
		expect(layout.footer).not.toContain('col-start');
	});
});

describe('RolePlacementPicker on a short landscape screen', () => {
	const role = { id: 'id-Auditor', name: 'Auditor' };
	const options: RolePlacementOption[] = [
		{
			anchorRoleId: null,
			anchorRoleName: null,
			placement: 'NoAuthority',
			canPlace: true,
			lockReason: null,
			isCurrent: false,
			respacedRoleCount: 0
		}
	];

	it('joins the dialog grid: the list on the left, the preview in a full-height right column', () => {
		const { body } = render(RolePlacementPicker, { props: { role, roles: [], options } });
		const group = body.match(
			/<div[^>]*role="radiogroup"[^>]*class="([^"]*)"|<div[^>]*class="([^"]*)"[^>]*role="radiogroup"/
		);
		const preview = body.match(/<div class="([^"]*)" aria-live="polite"/);

		expect(body).toContain('landscape-short:contents');
		expect(classesOf(group?.[1] ?? group?.[2] ?? '')).toEqual(
			expect.arrayContaining(['overflow-y-auto', 'landscape-short:min-h-24'])
		);
		expect(classesOf(preview?.[1] ?? '')).toEqual(
			expect.arrayContaining([
				'overflow-y-auto',
				'space-y-3',
				'landscape-short:col-start-2',
				'landscape-short:row-span-2',
				'landscape-short:min-h-16',
				'landscape-short:space-y-2'
			])
		);
	});
});
