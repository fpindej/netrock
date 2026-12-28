import type { WorkspaceAccess } from '#lib/types';
import type { components } from '#lib/api/v1';

declare global {
	namespace App {
		interface Locals {
			user: components['schemas']['UserResponse'] | null;
			locale: string;
		}

		interface PageData {
			workspace?: WorkspaceAccess;
			view?: string;
		}

		interface PageState {
			/**
			 * Email to prefill on the login page after registering. Carried in history state, never
			 * in the URL, so it stays out of access logs, history URLs and `Referer`.
			 */
			loginEmail?: string;
		}
	}

	interface Window {
		turnstile?: {
			render: (container: HTMLElement, options: Record<string, unknown>) => string;
			reset: (widgetId: string) => void;
			remove: (widgetId: string) => void;
		};
	}
}

export {};
