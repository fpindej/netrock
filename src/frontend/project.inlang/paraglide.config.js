import { defineConfig } from '@inlang/paraglide-js';

// Read by both compilers: the Vite plugin (dev, build, test) and `paraglide-js compile` (check).
export default defineConfig({
	// No `globalVariable` (part of the default strategy): it is module state, which on the server
	// is shared by all visitors, so one visitor's locale would leak into later requests.
	strategy: ['cookie', 'preferredLanguage', 'baseLocale']
});
