import type { WorkspaceMember } from '#lib/types';

type Member = Pick<WorkspaceMember, 'membershipId' | 'email'>;

/**
 * Routine names for workspace members. An email names a member on its own; a repeated
 * (for example masked) or unavailable email gets the shortest membership reference that
 * is unique on the page, so rows and their accessible names never collide.
 */
export function memberNames(members: readonly Member[], unavailable: string) {
	const byEmail = Map.groupBy(members, (item) => item.email?.normalize().toLowerCase() || null);
	const suffixes = new Map<string, string>();
	const tails = new Set<string>();
	const shared = new Set<string>();
	for (const { membershipId } of members) {
		const tail = membershipId.slice(-8);
		(tails.has(tail) ? shared : tails).add(tail);
	}
	for (const [email, group] of byEmail) {
		if (email !== null && group.length < 2) continue;
		for (const { membershipId } of group) {
			const tail = membershipId.slice(-8);
			suffixes.set(membershipId, shared.has(tail) ? membershipId : tail);
		}
	}
	const byId = new Map(members.map((item) => [item.membershipId, item]));
	function nameOf(membershipId: string) {
		const member = byId.get(membershipId);
		const tail = membershipId.slice(-8);
		const suffix = member ? suffixes.get(membershipId) : tails.has(tail) ? membershipId : tail;
		const name = member?.email || unavailable;
		return suffix ? name + ' · ' + suffix : name;
	}
	return { nameOf, references: suffixes };
}
