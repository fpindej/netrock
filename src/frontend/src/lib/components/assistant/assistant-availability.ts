import * as m from '#lib/paraglide/messages';
import type { AssistantAvailability } from '#lib/types';

/** Localized explanation of each availability the API reports, for the admin switch. */
export function describeAvailability(availability: AssistantAvailability): string {
	switch (availability) {
		case 'Available':
			return m.admin_assistant_status_available();
		case 'TurnedOff':
			return m.admin_assistant_status_turnedOff();
		case 'NotConfigured':
			return m.admin_assistant_status_notConfigured();
		case 'DisabledByEnvironment':
			return m.admin_assistant_status_disabledByEnvironment();
	}
}

/** Whether the environment (not the switch) blocks the assistant, so turning it on is refused. */
export function isBlockedByEnvironment(availability: AssistantAvailability): boolean {
	return availability === 'NotConfigured' || availability === 'DisabledByEnvironment';
}
