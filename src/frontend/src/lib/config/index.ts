// Client-safe config only. For server config, import directly from '$lib/config/server'
export { LANGUAGE_METADATA } from './i18n';
export {
	routes,
	adminRoutes,
	getAdminSections,
	type AdminRouteKey,
	type AdminScope
} from './routes';
