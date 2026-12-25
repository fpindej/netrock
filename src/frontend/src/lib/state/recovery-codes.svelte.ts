const FILE_NAME = 'recovery-codes.txt';

/** Recovery codes on screen and whether the user has kept them, see {@link createRecoveryCodes}. */
export type RecoveryCodes = ReturnType<typeof createRecoveryCodes>;

/**
 * Holds freshly generated two-factor recovery codes, which the server returns only once.
 *
 * `saved` turns true after a successful copy, a download or the user's own confirmation;
 * use it to gate leaving the screen that shows the codes.
 */
export function createRecoveryCodes() {
	let codes = $state<string[]>([]);
	let copied = $state(false);
	let downloaded = $state(false);
	let confirmed = $state(false);

	function show(newCodes: string[]) {
		codes = newCodes;
		copied = false;
		downloaded = false;
		confirmed = false;
	}

	return {
		get codes() {
			return codes;
		},
		/** Whether there are codes to show. */
		get visible() {
			return codes.length > 0;
		},
		get copied() {
			return copied;
		},
		get downloaded() {
			return downloaded;
		},
		/** The user's own statement that the codes are saved. */
		get confirmed() {
			return confirmed;
		},
		set confirmed(value: boolean) {
			confirmed = value;
		},
		get saved() {
			return copied || downloaded || confirmed;
		},
		/** Shows new codes, none of them saved yet. */
		show,
		/** Forgets the codes. */
		clear() {
			show([]);
		},
		/** Copies the codes, one per line. Rejects, leaving `saved` unchanged, when the browser refuses. */
		async copy() {
			await navigator.clipboard.writeText(codes.join('\n'));
			copied = true;
		},
		/** Downloads the codes as a text file, one per line, with nothing that identifies the account. */
		download() {
			const url = URL.createObjectURL(
				new Blob([codes.join('\n') + '\n'], { type: 'text/plain;charset=utf-8' })
			);
			try {
				const link = document.createElement('a');
				link.href = url;
				link.download = FILE_NAME;
				link.click();
				downloaded = true;
			} finally {
				// Some browsers read the blob only after the click handler returns
				setTimeout(() => URL.revokeObjectURL(url), 1000);
			}
		}
	};
}
