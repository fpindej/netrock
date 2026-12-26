import { hasPermission, Permissions } from '#lib/utils/permissions.ts';
import { browserClient } from '#lib/api';

/** Per authenticated layout. A denial invalidates even a later successful response from an older check. */
export class AssistantAccess {
	available = $state(false);
	private readonly lifetime = new AbortController();

	constructor(
		private readonly userId: string,
		allowed: boolean
	) {
		this.available = allowed;
	}

	deny = () => {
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
			if (
				identity.response.ok &&
				identity.data?.id === this.userId &&
				hasPermission(identity.data, Permissions.Assistant.Use) &&
				status.response.ok &&
				status.data?.isAvailable === true
			)
				return this.available;
		} catch {
			// Unreadable identity or switch fails closed.
		}
		this.deny();
		return false;
	};
}
