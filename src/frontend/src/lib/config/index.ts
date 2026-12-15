// Client-safe config only. For server config, import directly from '#lib/config/server.ts'
export { LANGUAGE_METADATA } from './i18n';
export {
	routes,
	adminRoutes,
	getAdminSections,
	getAdminSectionLanding,
	type AdminRouteKey
} from './routes';
