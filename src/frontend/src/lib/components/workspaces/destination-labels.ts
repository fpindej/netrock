import type { WorkspaceDestination } from '#lib/types';

/** Disambiguate names without wrapping every menu row in a full UUID. */
export function destinationLabels(destinations: readonly WorkspaceDestination[]) {
	const byName = Map.groupBy(destinations, (w) => w.name.normalize().toLowerCase());
	const labels = new Map<string, string>();
	for (const group of byName.values()) {
		if (group.length < 2) continue;
		for (const [suffix, matches] of Map.groupBy(group, (w) => w.tenantId.slice(-8))) {
			for (const { tenantId } of matches)
				labels.set(tenantId, matches.length === 1 ? suffix : tenantId);
		}
	}
	return labels;
}
