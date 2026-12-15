import prettier from 'eslint-config-prettier';
import { fileURLToPath } from 'node:url';
import { includeIgnoreFile } from '@eslint/compat';
import js from '@eslint/js';
import svelte from 'eslint-plugin-svelte';
import { defineConfig } from 'eslint/config';
import globals from 'globals';
import ts from 'typescript-eslint';
import { loadConfig } from '@sveltejs/load-config';

const loaded = await loadConfig(fileURLToPath(new URL('./', import.meta.url)), {
	traverse: false
});
if (loaded?.error) throw loaded.error;
const svelteConfig = loaded?.config;

const gitignorePath = fileURLToPath(new URL('./.gitignore', import.meta.url));

export default defineConfig(
	{
		ignores: ['src/lib/paraglide/**']
	},
	includeIgnoreFile(gitignorePath),
	js.configs.recommended,
	...ts.configs.recommended,
	...svelte.configs.recommended,
	prettier,
	...svelte.configs.prettier,
	{
		languageOptions: { globals: { ...globals.browser, ...globals.node } },

		rules: {
			// typescript-eslint strongly recommend that you do not use the no-undef lint rule on TypeScript projects.
			// see: https://typescript-eslint.io/troubleshooting/faqs/eslint/#i-get-errors-from-the-no-undef-rule-about-global-variables-not-being-defined-even-though-there-are-no-typescript-errors
			'no-undef': 'off',
			'@typescript-eslint/no-explicit-any': 'error',
			// Barrels and generated modules are imported by name through the package.json imports map.
			'no-restricted-imports': [
				'error',
				{
					patterns: [
						{
							regex: '^#lib/.*/index\\.(ts|js)$',
							message: "Import the barrel by name: '#lib/utils', '#lib/components/ui/button'."
						},
						{
							regex: '^#lib/(utils|paraglide/(messages|runtime|server)|api/v1)\\.js$',
							message: "Drop the '.js': '#lib/utils', '#lib/paraglide/messages', '#lib/api/v1'."
						}
					]
				}
			]
		}
	},
	{
		files: ['**/*.ts', '**/*.svelte', '**/*.svelte.js'],

		languageOptions: {
			parserOptions: {
				projectService: true,
				extraFileExtensions: ['.svelte'],
				parser: ts.parser,
				svelteConfig
			}
		}
	},
	{
		files: ['**/*.ts', '**/*.svelte'],
		ignores: ['src/lib/components/ui/**'],

		rules: {
			'@typescript-eslint/no-unnecessary-condition': 'error'
		}
	}
);
