import type { Path } from '$app/types';

/**
 * Whether the navigation entry for `path` is the current page. Compares the URL pathname with the
 * absolute route path (`/${path}`, the same form server redirects use), never with `resolve()`
 * output: while a request is rendered on the server `resolve()` returns a path relative to the
 * page (such as `../dashboard`), which never equals the pathname. An `exact` entry matches only its
 * own path; any other entry also matches the pages below it (`/admin/users/123`), on a segment
 * boundary so `/admin/users` does not claim `/admin/users-archive`.
 */
export function isNavPathActive(pathname: string, path: Path, exact = false): boolean {
	const target = `/${path}`;
	return pathname === target || (!exact && pathname.startsWith(`${target}/`));
}
