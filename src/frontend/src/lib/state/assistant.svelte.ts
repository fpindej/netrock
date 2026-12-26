import { hasPermission, Permissions } from '#lib/utils/permissions.ts';
import { browserClient } from '#lib/api';

/** Per authenticated layout. A denial invalidates even a later successful response from an older check. */
export class AssistantAccess {
	available = $state(false);
	retryable = $state(false);
	private readonly lifetime = new AbortController();

	constructor(
		private readonly userId: string,
		allowed: boolean
	) {
		this.available = allowed;
	}

	deny = (temporary = false) => {
		if (!this.available) return;
		this.retryable = temporary;
		this.available = false;
		this.lifetime.abort();
	};

	verify = async () => {
		if (!this.available) return false;
		try {
			const signal = AbortSignal.any([this.lifetime.signal, AbortSignal.timeout(8000)]);
			// A different account in another tab can also hold assistant.use.
			const [identity, status] = await Promise.all([
				browserClient.GET('/api/users/me', { signal, cache: 'no-store' }),
				browserClient.GET('/api/v1/assistant/status', { signal, cache: 'no-store' })
			]);
			const wrongUser =
				identity.response.ok &&
				(identity.data?.id !== this.userId ||
					!hasPermission(identity.data, Permissions.Assistant.Use));
			const disabled = status.response.ok && status.data?.isAvailable !== true;
			const forbidden = [identity.response, status.response].some((r) =>
				[401, 403, 404].includes(r.status)
			);
			if (wrongUser || disabled || forbidden) this.deny();
			else if (!identity.response.ok || !status.response.ok) this.deny(true);
			else return this.available;
		} catch {
			// Hide all controls until a new check succeeds.
			this.deny(true);
		}
		return false;
	};
}
