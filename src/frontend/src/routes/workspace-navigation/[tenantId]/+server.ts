import { isHttpError, json } from '@sveltejs/kit';
import { getUser } from '#lib/auth';
import { isWorkspaceId, readWorkspaceAccess } from '#lib/server/workspaces.ts';
import type { RequestHandler } from './$types';

/** Authority is per account and per moment: never cache or share it. */
const HEADERS = { 'cache-control': 'private, no-store', vary: 'cookie' };

function status(code: number) {
	return new Response(null, { status: code, headers: HEADERS });
}

/**
 * Fresh, account-bound workspace access for global pages that remember a workspace in the tab.
 * Returns the signed-in account's id and the access the API checks now, so the client can
 * compare both with its saved selector. Takes no query: account and membership ids never
 * travel in the URL. Same-origin only.
 */
export const GET: RequestHandler = async ({ fetch, params, url, request }) => {
	const site = request.headers.get('sec-fetch-site');
	if ((site !== null && site !== 'same-origin') || url.search !== '') return status(400);
	if (!isWorkspaceId(params.tenantId)) return status(404);

	// Refreshes an expired access token first, so the authority read below uses the same session.
	const { user, error } = await getUser(fetch, url.origin);
	if (error) return status(503);
	if (!user) return status(401);
	if (!isWorkspaceId(user.id)) return status(502);

	try {
		const access = await readWorkspaceAccess({ fetch, params, url, request });
		return json(
			{
				userId: user.id,
				workspace: {
					tenantId: access.tenantId,
					name: access.name,
					membershipId: access.membershipId,
					isOwner: access.isOwner,
					canManageMembers: access.canManageMembers,
					permissions: access.permissions
				}
			},
			{ headers: HEADERS }
		);
	} catch (e) {
		return status(isHttpError(e) ? e.status : 502);
	}
};
