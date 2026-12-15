import { goto } from '$app/navigation';
import { resolve } from '$app/paths';
import { routes } from '#lib/config/index.ts';

/**
 * Opens the login page with `email` prefilled, as after registering. The email travels in
 * `page.state` (`App.PageState.loginEmail`), never in the URL, so it stays out of browser
 * history URLs, server and proxy access logs and `Referer`. The state is not persisted across a
 * reload, so refreshing the login page drops the prefill.
 */
export function goToLoginWithEmail(email: string): Promise<void> {
	return goto(resolve(routes.login), { state: { loginEmail: email } });
}
