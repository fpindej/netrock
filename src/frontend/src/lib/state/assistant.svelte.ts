import type { AssistantStatus } from '#lib/types';
import { browserClient } from '#lib/api';

/** Replacing a grant or provider catalog must also destroy any visible private transcript. */
export function assistantPolicy(status?: AssistantStatus) {
	return JSON.stringify([
		status?.membershipId,
		status?.historyEnabled,
		status?.models,
		status?.platformKeyRevisions,
		status?.workspaceModels,
		status?.workspaceKeyRevisions,
		status?.premiumModels,
		status?.restrictedModels,
		status?.personalModels
	]);
}

/** Per authenticated layout. A denial invalidates even a later successful response from an older check. */
export class AssistantAccess {
	available = $state(false);
	usedToday = $state<number>();
	sharedLimitReached = $state<boolean>();
	userLimit = $state<number>();
	retryable = $state(false);
	private readonly lifetime = new AbortController();

	constructor(
		private readonly userId: string,
		allowed: boolean,
		private readonly policy?: string,
		private readonly tenantId?: string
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
		if (!this.available || !this.tenantId) return false;
		try {
			const signal = AbortSignal.any([this.lifetime.signal, AbortSignal.timeout(8000)]);
			// A different account in another tab can also hold assistant.use.
			// Act on either denial immediately, even when the other request is still in flight.
			const failed = (response: Response) => {
				if (!response.ok) this.deny(![401, 403, 404].includes(response.status));
				return !response.ok;
			};
			const [, status] = await Promise.all([
				browserClient
					.GET('/api/users/me', { signal, cache: 'no-store' })
					.then(({ data, response }) => {
						if (!failed(response) && data?.id !== this.userId) this.deny();
					}),
				browserClient
					.GET('/api/v1/t/{tenantId}/assistant/status', {
						params: { path: { tenantId: this.tenantId } },
						signal,
						cache: 'no-store'
					})
					.then(({ data, response }) => {
						if (
							!failed(response) &&
							(data?.isAvailable !== true || this.policy !== assistantPolicy(data))
						)
							this.deny();
						return data;
					})
			]);
			if (signal.aborted || !status) return false;
			this.usedToday = status.usedToday;
			this.sharedLimitReached = status.sharedLimitReached;
			this.userLimit = status.userLimit;
			return true;
		} catch {
			// Hide all controls until a new check succeeds.
			this.deny(true);
		}
		return false;
	};
}
