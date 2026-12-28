<script lang="ts">
	import { PermissionGroupGrid } from '#lib/components/common';
	import type { PermissionGroup } from '#lib/types';
	import * as m from '#lib/paraglide/messages';

	interface Props {
		permissionGroups: PermissionGroup[];
		selected: string[];
		disabled?: boolean;
		/**
		 * The permissions the caller may grant (`grantablePermissions`): any other one is locked
		 * with a "You do not hold this" reason. `null` when the editor is read-only as a whole, so
		 * no row claims a reason the caller cannot act on. Required, so every consumer decides.
		 */
		grantable: ReadonlySet<string> | null;
		onchange: (permissions: string[]) => void;
	}

	let { permissionGroups, selected, disabled = false, grantable, onchange }: Props = $props();
</script>

<!-- Platform roles show the raw permission ids under the `perm-` id prefix. -->
<PermissionGroupGrid
	groups={permissionGroups}
	{selected}
	{disabled}
	{grantable}
	unheldReason={m.admin_roles_youDoNotHold()}
	{onchange}
/>
