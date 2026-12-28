import * as m from '#lib/paraglide/messages';

export function workspacePermissionLabel(code: string) {
	if (code === 'workspace.members.manage') return m.workspace_roles_manageMembers();
	if (code === 'roles.view') return m.workspace_roles_view();
	if (code === 'assistant.use') return m.workspace_roles_assistant();
	if (code === 'assistant.history') return m.workspace_roles_history();
	if (code === 'assistant.workspace_keys') return m.workspace_roles_workspace_keys();
	if (code === 'assistant.personal_keys') return m.workspace_roles_personal_keys();
	if (code === 'assistant.premium') return m.workspace_roles_premium();
	if (code === 'assistant.restricted') return m.workspace_roles_restricted();
	return code;
}
