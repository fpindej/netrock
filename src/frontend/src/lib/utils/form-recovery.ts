/**
 * Unsaved edits of signed-in forms, kept so they survive a backend outage.
 *
 * Every form has one slot, stamped with the user and the resource it belongs to. Only names and
 * role details reach `sessionStorage`. Contact details and the bio stay in this module's memory:
 * they survive the error page's soft recovery, but not a full page reload.
 *
 * Each edit keeps the saved value it started from, so a form can tell when the saved value has
 * changed since and drop the edit instead of overwriting newer data.
 */
import { browser } from '$app/env';
import { createFormDraft } from './form-draft';
import type { DraftStorage, FormDraft } from './form-draft';

/** How long unsaved edits stay recoverable after the last change. */
export const FORM_RECOVERY_TTL_MS = 30 * 60 * 1000;

/**
 * The recoverable fields of each form. `session` fields are written to `sessionStorage`: never
 * list contact details, free-text about a person, credentials or access changes there.
 */
const RECOVERABLE_FORMS = {
	profile: { session: ['firstName', 'lastName'], memory: ['phoneNumber', 'bio'] },
	'user-invite': { session: ['firstName', 'lastName'], memory: ['email'] },
	'role-create': { session: ['name', 'description'], memory: [] },
	'role-edit': { session: ['name', 'description'], memory: [] }
} as const;

/** A form whose unsaved edits are recoverable. */
export type RecoverableForm = keyof typeof RECOVERABLE_FORMS;

/** The recoverable field names of a form. */
export type RecoverableField<F extends RecoverableForm> =
	(typeof RECOVERABLE_FORMS)[F][keyof (typeof RECOVERABLE_FORMS)[F]] extends infer List
		? List extends readonly (infer Field extends string)[]
			? Field
			: never
		: never;

/** The user and the edited resource that unsaved edits belong to. */
export interface RecoveryScope {
	userId: string;
	/** The edited resource; absent when the form has only one per user. */
	resourceId?: string;
}

/** An unsaved value and the saved value it replaces. */
export interface FieldEdit {
	base: string;
	value: string;
}

/** Unsaved edits by field; a field without an edit is absent. */
export type FormEdits<K extends string = string> = Partial<Record<K, FieldEdit>>;

const USER_KEY = '$user';
const RESOURCE_KEY = '$resource';

const memory = new Map<string, string>();
const memoryStorage: DraftStorage = {
	getItem: (key) => memory.get(key) ?? null,
	setItem: (key, value) => {
		// On the server this module is shared by every visitor.
		if (browser) memory.set(key, value);
	},
	removeItem: (key) => void memory.delete(key)
};

interface FormSlot {
	draft: FormDraft<string>;
	fields: readonly string[];
}

function createSlot(
	form: RecoverableForm,
	fields: readonly string[],
	storage?: DraftStorage
): FormSlot {
	return {
		fields,
		draft: createFormDraft<string>({
			key: `form-recovery:${form}`,
			ttlMs: FORM_RECOVERY_TTL_MS,
			fields: [USER_KEY, RESOURCE_KEY, ...fields],
			storage
		})
	};
}

function createSlots(form: RecoverableForm): FormSlot[] {
	const { session, memory: inMemory } = RECOVERABLE_FORMS[form];
	return [createSlot(form, session), createSlot(form, inMemory, memoryStorage)];
}

const slots: Record<RecoverableForm, FormSlot[]> = {
	profile: createSlots('profile'),
	'user-invite': createSlots('user-invite'),
	'role-create': createSlots('role-create'),
	'role-edit': createSlots('role-edit')
};

function belongsTo(stored: Partial<Record<string, string>>, scope: RecoveryScope): boolean {
	return (
		stored[USER_KEY] === scope.userId && (stored[RESOURCE_KEY] ?? '') === (scope.resourceId ?? '')
	);
}

function parseEdit(raw: string | undefined): FieldEdit | null {
	if (raw === undefined) return null;
	try {
		const parsed: unknown = JSON.parse(raw);
		if (!Array.isArray(parsed)) return null;
		const [base, value] = parsed as unknown[];
		return typeof base === 'string' && typeof value === 'string' ? { base, value } : null;
	} catch {
		return null;
	}
}

/** Returns the unsaved edits of a form, removing any that belong to another user or resource. */
export function loadFormEdits<F extends RecoverableForm>(
	form: F,
	scope: RecoveryScope
): FormEdits<RecoverableField<F>> {
	const edits: FormEdits = {};
	for (const { draft, fields } of slots[form]) {
		const stored = draft.load();
		if (!stored) continue;
		if (!belongsTo(stored, scope)) {
			draft.clear();
			continue;
		}
		for (const field of fields) {
			const edit = parseEdit(stored[field]);
			if (edit) edits[field] = edit;
		}
	}
	return edits as FormEdits<RecoverableField<F>>;
}

/** Keeps the unsaved edits of a form; without any, nothing is kept. */
export function saveFormEdits<F extends RecoverableForm>(
	form: F,
	scope: RecoveryScope,
	edits: FormEdits<RecoverableField<F>>,
	previous?: FormEdits
): void {
	const byField: FormEdits = edits;
	for (const { draft, fields } of slots[form]) {
		// A refresh or a change in another slot must not recreate expired edits.
		if (
			previous &&
			fields.every(
				(field) =>
					byField[field]?.value === previous[field]?.value &&
					byField[field]?.base === previous[field]?.base
			)
		)
			continue;
		const values: Record<string, string> = {};
		for (const field of fields) {
			const edit = byField[field];
			// Encoded, because a draft drops empty strings and an emptied field is an edit too.
			if (edit) values[field] = JSON.stringify([edit.base, edit.value]);
		}
		if (Object.keys(values).length === 0) {
			draft.clear();
			continue;
		}
		draft.save({ ...values, [USER_KEY]: scope.userId, [RESOURCE_KEY]: scope.resourceId });
	}
}

/** Removes the unsaved edits of a form, unless the slot now holds those of another scope. */
export function clearFormEdits(form: RecoverableForm, scope: RecoveryScope): void {
	for (const { draft } of slots[form]) {
		const stored = draft.load();
		if (stored && belongsTo(stored, scope)) draft.clear();
	}
}

/** Removes the unsaved edits of every form. Call it whenever the user signs out. */
export function clearAllFormEdits(): void {
	for (const { draft } of Object.values(slots).flat()) draft.clear();
}

/**
 * Removes expired edits and schedules the removal of live ones, so none outlives its TTL while
 * its form stays closed. With `userId` it also removes the edits of every other user.
 */
export function purgeFormEdits(userId?: string): void {
	for (const { draft } of Object.values(slots).flat()) {
		const stored = draft.load();
		if (stored && userId !== undefined && stored[USER_KEY] !== userId) draft.clear();
	}
}
