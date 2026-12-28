import { adminRoutes, getAdminSections, routes } from '#lib/config';
import type { User } from '#lib/types';
import { locales } from '#lib/paraglide/runtime';
import * as m from '#lib/paraglide/messages';
import { adminPageNav } from '../layout/admin-nav';

/** Only deliberate commands from the composer can navigate. No generated URLs or model output. */
export function navigationTarget(question: string, user: User) {
	// Keep existing local commands out of provider prompts. Jobs has its own confirmation flow.
	const command = question
		.trim()
		.replace(/[.!?]$/u, '')
		.toLowerCase();
	if (
		locales.some((locale) => m.assistant_jobs_commands({}, { locale }).split('|').includes(command))
	) {
		return getAdminSections(user).some((section) => section.pages.includes('jobs'))
			? adminRoutes.jobs.path
			: null;
	}
	const match = question
		.trim()
		.match(
			/^(?:please\s+)?(?:take me to|go to|navigate to|open|show me|přejdi na|otevři|ukaž mi)\s+(?:(?:the|my)\s+)?(.+?)(?:\s+page)?[.!?]?$/iu
		);
	if (!match?.[1]) return undefined;
	const name = match[1].toLowerCase();
	const targets = [
		{
			path: routes.dashboard,
			names: [...locales.map((locale) => m.nav_dashboard({}, { locale })), 'home', 'dashboard']
		},
		{
			path: routes.settings,
			names: [...locales.map((locale) => m.nav_settings({}, { locale })), 'settings']
		},
		{
			path: routes.profile,
			names: [...locales.map((locale) => m.profile_title({}, { locale })), 'profile']
		},
		...getAdminSections(user).flatMap((section) =>
			section.pages.map((key) => ({
				path: adminRoutes[key].path,
				names: [
					adminPageNav[key].label(),
					key,
					key === 'audit'
						? 'audit log'
						: key === 'oauthProviders'
							? 'providers'
							: key === 'assistant'
								? 'assistant settings'
								: key
				]
			}))
		)
	];
	return (
		targets.find((target) => target.names.some((label) => label.toLowerCase() === name))?.path ??
		null
	);
}
