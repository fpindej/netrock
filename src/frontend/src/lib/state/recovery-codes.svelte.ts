const FILE_NAME = 'recovery-codes.txt';

export type RecoveryCodes = ReturnType<typeof createRecoveryCodes>;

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
		get visible() {
			return codes.length > 0;
		},
		get copied() {
			return copied;
		},
		get downloaded() {
			return downloaded;
		},
		get confirmed() {
			return confirmed;
		},
		set confirmed(value: boolean) {
			confirmed = value;
		},
		get saved() {
			return copied || downloaded || confirmed;
		},
		show,
		clear() {
			show([]);
		},
		async copy() {
			const current = codes;
			await navigator.clipboard.writeText(current.join('\n'));
			if (codes === current) copied = true;
		},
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
