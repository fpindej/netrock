import type { AssistantStatus } from '#lib/types';
import { browserClient } from '#lib/api';

/** Replacing a grant or provider catalog must also destroy any visible private transcript. */
export function assistantPolicy(status?: AssistantStatus) {
	return JSON.stringify([
		status?.membershipId,
		status?.historyEnabled,
		status?.models,
		status?.workspaceModels,
		status?.premiumModels,
		status?.restrictedModels,
		status?.personalModels
	]);
}

/** Per authenticated layout. A denial invalidates even a later successful response from an older check. */
export class AssistantAccess {
	available = $state(false);
	status = $state.raw<AssistantStatus>();
	policyChanged = $state(false);
	private started = 0;
	private applied = 0;
	retryable = $state(false);
	private readonly lifetime = new AbortController();

	constructor(
		private readonly userId: string,
		allowed: boolean,
		private readonly policy?: string,
		private readonly tenantId?: string,
		private readonly membershipId?: string | null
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
			const check = ++this.started;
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
						if (failed(response) || signal.aborted) return;
						if (!data?.isAvailable || data.membershipId !== this.membershipId) this.deny();
						else if (this.policy !== assistantPolicy(data)) {
							this.policyChanged = true;
							this.deny();
						}
						return data;
					})
			]);
			if (signal.aborted || !status) return false;
			// Key revisions and usage can change without revoking the grant. Publish
			// only after both checks pass, and never roll back a newer result.
			if (check > this.applied) {
				this.applied = check;
				this.status = status;
			}
			return true;
		} catch {
			// Hide all controls until a new check succeeds.
			this.deny(true);
		}
		return false;
	};
}
