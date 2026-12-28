import { redirect } from '@sveltejs/kit';
import { readWorkspaceAccess } from '#lib/server/workspaces.ts';
import type { PageServerLoad } from './$types';

export const load: PageServerLoad = async (event) => {
	const { assistantStatus } = await event.parent();
	const workspace = await readWorkspaceAccess(event);
	if (
		!workspace.permissions.includes('assistant.use') ||
		assistantStatus?.membershipId !== workspace.membershipId
	)
		redirect(303, '/t/' + workspace.tenantId);
	return { workspace };
};
