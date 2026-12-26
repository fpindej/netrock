<script lang="ts">
	import type { Snippet } from 'svelte';
	import { cn } from '#lib/utils';
	import { MAIN_CONTENT_ID } from '#lib/utils/navigation-focus.ts';
	import { ThemeToggle, LanguageSelector } from '#lib/components/layout';
	import * as m from '#lib/paraglide/messages';

	interface Props {
		children: Snippet;
		extras?: Snippet;
		cardClass?: string;
		success?: boolean;
	}

	let { children, extras, cardClass, success = false }: Props = $props();
</script>

<main
	class="relative flex min-h-svh flex-col items-center bg-background px-4 py-5 sm:py-8 landscape-short:py-3"
>
	<div
		class={cn('my-auto w-full max-w-[27rem]', success ? 'animate-auth-exit' : 'animate-auth-enter')}
	>
		<div class="mb-3 flex items-center justify-between gap-2">
			<div class="flex min-w-0 items-center gap-2 font-semibold tracking-tight">
				<span
					aria-hidden="true"
					class="grid size-8 shrink-0 place-items-center rounded-lg bg-primary text-primary-foreground"
				>
					{m.app_name().charAt(0)}
				</span><span class="truncate">{m.app_name()}</span>
			</div>
			<div class="flex"><LanguageSelector /><ThemeToggle /></div>
		</div>
		<div
			id={MAIN_CONTENT_ID}
			tabindex="-1"
			class={cn(
				'min-w-0 rounded-xl border bg-card p-5 text-card-foreground shadow-card sm:p-8',
				'[&_h1]:text-[1.75rem] [&_h1]:leading-tight [&_h1]:tracking-[-0.035em] [&_h1]:text-balance [&_h1]:wrap-anywhere',
				'[&_[data-slot=form-item]]:space-y-1.5 [&_input]:min-h-11',
				'[&_[data-slot=button]]:h-auto [&_[data-slot=button]]:min-h-11 [&_[data-slot=button]]:whitespace-normal',
				cardClass
			)}
		>
			{@render children()}
		</div>
	</div>
	{@render extras?.()}
</main>
