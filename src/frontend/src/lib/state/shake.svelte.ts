import { SvelteMap } from 'svelte/reactivity';

/** Keep error feedback active briefly, including the border for reduced motion. */
export function createShake(duration = 500) {
	let isShaking = $state(false);
	let timeoutId: ReturnType<typeof setTimeout> | undefined;

	return {
		get active() {
			return isShaking;
		},
		trigger() {
			clearTimeout(timeoutId);
			isShaking = true;
			timeoutId = setTimeout(() => {
				isShaking = false;
			}, duration);
		}
	};
}

export function createFieldShakes(duration = 500) {
	const timers = new SvelteMap<string, ReturnType<typeof setTimeout>>();

	function trigger(field: string) {
		clearTimeout(timers.get(field));
		timers.set(
			field,
			setTimeout(() => timers.delete(field), duration)
		);
	}

	return {
		class(field: string) {
			return timers.has(field) ? 'animate-shake' : '';
		},
		trigger,
		triggerFields(fields: string[]) {
			fields.forEach(trigger);
		}
	};
}
