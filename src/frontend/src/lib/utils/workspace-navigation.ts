import { z } from 'zod';
import type { WorkspaceAccess } from '#lib/types';

export type SelectionStorage = Pick<Storage, 'getItem' | 'setItem' | 'removeItem'>;
export const WORKSPACE_SELECTION_KEY = 'workspace-navigation';

const id = z
	.string()
	.regex(/^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$/)
	.refine((value) => value !== '00000000-0000-0000-0000-000000000000');
const selector = z.strictObject({ v: z.literal(1), userId: id, tenantId: id, membershipId: id });
const result = z.strictObject({
	userId: id,
	workspace: z.strictObject({
		tenantId: id,
		membershipId: id,
		name: z.string().refine((value) => !!value.trim()),
		isOwner: z.boolean(),
		canManageMembers: z.boolean(),
		permissions: z.array(z.string())
	})
});

function tabStorage() {
	try {
		return globalThis.sessionStorage;
	} catch {
		return undefined;
	}
}

export function clearWorkspaceSelection(storage: SelectionStorage | undefined = tabStorage()) {
	try {
		storage?.removeItem(WORKSPACE_SELECTION_KEY);
	} catch {
		/* Storage can be blocked. */
	}
}

/** Persist only the selector checked on an explicit workspace page, never its grants. */
export function rememberWorkspaceSelection(
	userId: string,
	{ tenantId, membershipId }: Pick<WorkspaceAccess, 'tenantId' | 'membershipId'>,
	storage: SelectionStorage | undefined = tabStorage()
) {
	try {
		const value = selector.parse({ v: 1, userId, tenantId, membershipId });
		storage?.setItem(WORKSPACE_SELECTION_KEY, JSON.stringify(value));
	} catch {
		clearWorkspaceSelection(storage);
	}
}

export function readWorkspaceSelection(
	userId: string,
	storage: SelectionStorage | undefined = tabStorage()
) {
	try {
		const value = storage?.getItem(WORKSPACE_SELECTION_KEY);
		if (value == null) return null;
		const saved = selector.parse(JSON.parse(value));
		if (saved.userId === userId)
			return { userId, tenantId: saved.tenantId, membershipId: saved.membershipId };
	} catch {
		/* Discard malformed selectors. */
	}
	clearWorkspaceSelection(storage);
	return null;
}

type Check =
	| { status: 'valid'; workspace: WorkspaceAccess }
	| { status: 'none' | 'cleared' | 'unavailable' | 'aborted' };

/** Only a fresh response for the same account and enrollment can supply global navigation. */
export async function checkWorkspaceSelection(
	userId: string,
	options: {
		signal?: AbortSignal;
		storage?: SelectionStorage;
		fetch?: typeof globalThis.fetch;
	} = {}
): Promise<Check> {
	const { signal, storage = tabStorage(), fetch = globalThis.fetch } = options;
	if (signal?.aborted) return { status: 'aborted' };
	const saved = readWorkspaceSelection(userId, storage);
	if (!saved) return { status: 'none' };
	const sameChoice = () => {
		try {
			const raw = storage?.getItem(WORKSPACE_SELECTION_KEY);
			if (!raw) return false;
			const current = selector.parse(JSON.parse(raw));
			return (
				current.userId === userId &&
				current.tenantId === saved.tenantId &&
				current.membershipId === saved.membershipId
			);
		} catch {
			return false;
		}
	};
	const denied = (): Check => {
		if (sameChoice()) clearWorkspaceSelection(storage);
		return { status: 'cleared' };
	};
	try {
		const response = await fetch('/workspace-navigation/' + saved.tenantId, {
			method: 'GET',
			cache: 'no-store',
			credentials: 'same-origin',
			redirect: 'error',
			headers: { accept: 'application/json' },
			signal
		});
		if (signal?.aborted) return { status: 'aborted' };
		if ([400, 401, 403, 404].includes(response.status)) return denied();
		if (!response.ok) return { status: 'unavailable' };
		const body = result.parse(await response.json());
		if (signal?.aborted) return { status: 'aborted' };
		const { workspace } = body;
		if (
			body.userId !== userId ||
			workspace.tenantId !== saved.tenantId ||
			workspace.membershipId !== saved.membershipId
		)
			return denied();
		return sameChoice() ? { status: 'valid', workspace } : { status: 'aborted' };
	} catch {
		return { status: signal?.aborted ? 'aborted' : 'unavailable' };
	}
}
