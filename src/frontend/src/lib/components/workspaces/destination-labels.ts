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

/** Only drop the exact app prefix when the remaining name identifies one workspace. */
export function headerName(name: string, brand: string, choices: readonly WorkspaceDestination[]) {
	const prefix = brand + ' · ';
	if (!name.startsWith(prefix)) return name;
	const short = name.slice(prefix.length).trim();
	if (!short) return name;
	const key = short.normalize().toLowerCase();
	const matches = choices.filter((item) => {
		const value = item.name.startsWith(prefix) ? item.name.slice(prefix.length).trim() : item.name;
		return value.normalize().toLowerCase() === key;
	});
	return matches.length === 1 && matches[0]?.name === name ? short : name;
}
