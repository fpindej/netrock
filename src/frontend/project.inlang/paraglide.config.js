import { defineConfig } from '@inlang/paraglide-js';

export default defineConfig({
	// The default globalVariable strategy shares a locale across server requests.
	strategy: ['cookie', 'preferredLanguage', 'baseLocale']
});
