/// <reference types="vitest/config" />
import { paraglideVitePlugin } from '@inlang/paraglide-js';
import tailwindcss from '@tailwindcss/vite';
import adapter from '@sveltejs/adapter-node';
import { sveltekit } from '@sveltejs/kit/vite';
import { vitePreprocess } from '@sveltejs/vite-plugin-svelte';
import { playwright } from '@vitest/browser-playwright';
import { defineConfig } from 'vite';

export default defineConfig({
	plugins: [
		paraglideVitePlugin({ project: './project.inlang', outdir: './src/lib/paraglide' }),
		tailwindcss(),
		// SvelteKit configuration (formerly svelte.config.js). `paths.origin` is deliberately unset:
		// it is baked in at build time, while one image serves every deployment. adapter-node reads
		// the public origin at runtime from ORIGIN (or PROTOCOL_HEADER/HOST_HEADER) instead.
		sveltekit({
			preprocess: vitePreprocess(),
			adapter: adapter(),
			csp: {
				// SvelteKit adds a per-request 'nonce-...' source to script-src. style-src gets none
				// because it keeps 'unsafe-inline', which Svelte transitions need.
				mode: 'nonce',
				directives: {
					'default-src': ['self'],
					'script-src': ['self', 'https://challenges.cloudflare.com'],
					'style-src': ['self', 'unsafe-inline'],
					'img-src': ['self', 'https:', 'data:', 'blob:'],
					'font-src': ['self'],
					'connect-src': ['self'],
					'worker-src': ['self', 'blob:'],
					'frame-src': ['https://challenges.cloudflare.com'],
					'frame-ancestors': ['none'],
					'base-uri': ['self'],
					'form-action': ['self'],
					'object-src': ['none']
				}
			}
		})
	],
	server: {
		host: true,
		port: Number(process.env.PORT) || 5173
	},
	test: {
		setupFiles: ['src/test-setup.ts'],
		restoreMocks: true,
		projects: [
			{
				extends: true,
				test: {
					name: 'server',
					environment: 'node',
					include: ['src/**/*.test.ts'],
					exclude: ['src/**/*.browser.test.ts']
				}
			},
			{
				extends: true,
				// Late dependency discovery reloads Chromium in the middle of a run. Vite's own scan finds
				// nothing when the project path contains glob characters such as `[x]`, so list every
				// package the browser tests reach.
				optimizeDeps: {
					include: [
						'@lucide/svelte',
						'@lucide/svelte/icons/check',
						'@lucide/svelte/icons/chevron-down',
						'@lucide/svelte/icons/chevron-left',
						'@lucide/svelte/icons/chevron-right',
						'@lucide/svelte/icons/circle',
						'@lucide/svelte/icons/ellipsis',
						'@lucide/svelte/icons/minus',
						'@lucide/svelte/icons/panel-left',
						'@lucide/svelte/icons/search',
						'@lucide/svelte/icons/sliders-horizontal',
						'@lucide/svelte/icons/x',
						'axe-core',
						'bits-ui',
						'formsnap',
						'openapi-fetch',
						'qrcode',
						'svelte-easy-crop',
						'svelte-sonner',
						'sveltekit-superforms',
						'sveltekit-superforms/adapters/zod4',
						'tailwind-merge',
						'tailwind-variants',
						'zod'
					]
				},
				test: {
					name: 'browser',
					include: ['src/**/*.browser.test.ts'],
					api: { host: '127.0.0.1' },
					browser: {
						enabled: true,
						headless: true,
						provider: playwright(),
						instances: [{ browser: 'chromium' }],
						screenshotFailures: false
					}
				}
			}
		]
	}
});
