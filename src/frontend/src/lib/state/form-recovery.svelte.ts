/**
 * Form values that survive a backend outage.
 *
 * When the backend goes down, the error page replaces the form and its state is lost. This keeps
 * the edited fields through `#lib/utils` form recovery and puts them back once the form returns.
 *
 * Call `sync` in an `$effect` with the saved values, then `persist` in a second `$effect` declared
 * after it: persisting an unseeded form would remove the edits before they are restored.
 */
import { untrack } from 'svelte';
import { clearFormEdits, loadFormEdits, saveFormEdits } from '#lib/utils';
import type { FormEdits, RecoverableField, RecoverableForm, RecoveryScope } from '#lib/utils';

/** Creates the values of a recoverable form, starting from `initial`. */
export function createFormRecovery<F extends RecoverableForm>(
	form: F,
	initial: Record<RecoverableField<F>, string>
) {
	type Field = RecoverableField<F>;
	type Values = Record<Field, string>;

	const fields = Object.keys(initial) as Field[];
	const values: Values = $state({ ...initial });
	let baseline: Values = $state.raw({ ...initial });
	let wasRestored = $state(false);
	let previous: FormEdits<Field> | undefined;
	let scope: RecoveryScope | null = null;

	function getEdits(): FormEdits<Field> {
		const edits: FormEdits<Field> = {};
		for (const field of fields) {
			const edit = { base: baseline[field], value: values[field] };
			if (edit.base !== edit.value) edits[field] = edit;
		}
		return edits;
	}

	/**
	 * Takes over the saved values and lays the unsaved edits over them. An edit is dropped when
	 * its saved value has changed meanwhile or its field is in `readOnly`. Returns whether edits
	 * from an earlier instance of the form were restored.
	 */
	function sync(next: RecoveryScope, saved: Values, readOnly: readonly Field[] = []): boolean {
		return untrack(() => {
			const isSameScope = scope?.userId === next.userId && scope.resourceId === next.resourceId;
			const edits = isSameScope ? getEdits() : loadFormEdits(form, next);
			let hasEdits = false;
			for (const field of fields) {
				const edit = edits[field];
				const keep =
					edit !== undefined &&
					edit.base === saved[field] &&
					edit.value !== saved[field] &&
					!readOnly.includes(field);
				values[field] = keep ? edit.value : saved[field];
				hasEdits ||= keep;
			}
			scope = { ...next };
			baseline = { ...saved };
			if (isSameScope) return false;
			previous = undefined;
			wasRestored = hasEdits;
			return hasEdits;
		});
	}

	/** Keeps the current edits; does nothing until the first `sync`. */
	function persist(): void {
		const edits = getEdits();
		if (!scope) return;
		saveFormEdits(form, scope, edits, previous);
		previous = edits;
	}

	/** Marks `submitted` as saved. Anything typed since then stays an unsaved edit. */
	function commit(submitted: Values): void {
		baseline = { ...submitted };
		wasRestored = false;
		previous = undefined;
		if (scope) clearFormEdits(form, scope);
	}

	/** Drops the edits and returns to the saved values. */
	function discard(): void {
		Object.assign(values, baseline);
		wasRestored = false;
		previous = undefined;
		if (scope) clearFormEdits(form, scope);
	}

	return {
		values,
		/** Whether the form still shows edits restored from an earlier instance. */
		get restored() {
			return wasRestored && Object.keys(getEdits()).length > 0;
		},
		sync,
		persist,
		commit,
		discard
	};
}
