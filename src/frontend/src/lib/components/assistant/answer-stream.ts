/** Only a terminal model frame commits the provisional text to history. */
export async function readAnswer(
	body: ReadableStream<Uint8Array>,
	signal: AbortSignal,
	append: (delta: string) => void
): Promise<{ model: string; provider?: string } | { code: string }> {
	const reader = body.getReader();
	const decoder = new TextDecoder('utf-8', { fatal: true });
	const cancel = () => void reader.cancel().catch(() => {});
	signal.addEventListener('abort', cancel, { once: true });
	let buffer = '';
	let length = 0;
	try {
		for (;;) {
			const { value, done } = await reader.read();
			signal.throwIfAborted();
			if (done) throw new Error('Incomplete assistant stream');
			const lines = (buffer + decoder.decode(value, { stream: true })).split('\n');
			buffer = lines.pop() ?? '';
			for (const line of lines) {
				const frame = JSON.parse(line);
				if (typeof frame.code === 'string') return { code: frame.code };
				if (typeof frame.model === 'string' && frame.model && length)
					return {
						model: frame.model,
						provider: typeof frame.provider === 'string' ? frame.provider : undefined
					};
				if (typeof frame.delta !== 'string' || (length += frame.delta.length) > 8000)
					throw new Error('Invalid assistant stream');
				append(frame.delta);
			}
			if (buffer.length > 65536) throw new Error('Oversized assistant frame');
		}
	} finally {
		signal.removeEventListener('abort', cancel);
		cancel();
	}
}
