<script lang="ts">
	import { Check, Monitor, Moon, Sun } from '@lucide/svelte';
	import * as Card from '#lib/components/ui/card';
	import { getPalette, getTheme, setPalette, setTheme } from '#lib/state/theme.svelte.ts';
	import { hasPaletteChoice, palettes } from '#lib/config/palettes.ts';
	import PalettePreview from './PalettePreview.svelte';
	import * as m from '#lib/paraglide/messages';

	const modes = [
		{ id: 'light', label: m.theme_light, icon: Sun },
		{ id: 'dark', label: m.theme_dark, icon: Moon },
		{ id: 'system', label: m.theme_system, icon: Monitor }
	] as const;
</script>

<Card.Root>
	<Card.Header>
		<Card.Title>{m.settings_appearance_title()}</Card.Title>
		<Card.Description>{m.settings_appearance_description()}</Card.Description>
	</Card.Header>
	<Card.Content class="@container space-y-5">
		<fieldset class="min-w-0">
			<legend class="mb-2 text-sm font-medium">{m.settings_appearance_mode()}</legend>
			<div class="inline-flex w-full flex-wrap gap-1 rounded-lg bg-muted p-1 sm:w-auto">
				{#each modes as mode (mode.id)}
					<label class="relative flex-1 cursor-pointer">
						<input
							type="radio"
							name="appearance-mode"
							class="peer absolute inset-0 z-10 size-full cursor-pointer opacity-0"
							value={mode.id}
							checked={getTheme() === mode.id}
							onchange={() => setTheme(mode.id)}
						/>
						<span
							class="flex min-h-11 flex-col items-center justify-center gap-1 rounded-md px-1 text-xs font-medium text-muted-foreground peer-checked:bg-card peer-checked:text-primary peer-checked:shadow-sm peer-hover:text-foreground peer-focus-visible:ring-2 peer-focus-visible:ring-ring sm:flex-row sm:gap-2 sm:px-5 sm:text-sm"
						>
							<mode.icon class="size-4" aria-hidden="true" />
							{mode.label()}
						</span>
					</label>
				{/each}
			</div>
		</fieldset>

		{#if hasPaletteChoice}
			<fieldset class="min-w-0">
				<legend class="mb-2 text-sm font-medium">{m.settings_appearance_palette()}</legend>
				<div class="grid gap-3 @lg:grid-cols-3">
					{#each palettes as { id, label } (id)}
						<label class="relative flex cursor-pointer">
							<input
								type="radio"
								name="appearance-palette"
								class="peer absolute inset-0 z-10 size-full cursor-pointer opacity-0"
								value={id}
								checked={getPalette() === id}
								onchange={() => setPalette(id)}
							/>
							<span
								class="flex min-w-0 flex-1 items-center gap-3 rounded-xl border border-input p-2.5 peer-checked:border-primary peer-checked:ring-1 peer-checked:ring-primary peer-hover:border-primary peer-focus-visible:outline-2 peer-focus-visible:outline-offset-2 peer-focus-visible:outline-ring @lg:flex-col"
							>
								<PalettePreview {id} />
								<span
									class="flex w-full min-w-0 items-center justify-between gap-1 text-sm font-medium"
								>
									{label()}
									{#if getPalette() === id}
										<Check class="size-4 shrink-0 text-primary" aria-hidden="true" />
									{/if}
								</span>
							</span>
						</label>
					{/each}
				</div>
			</fieldset>
		{/if}
	</Card.Content>
</Card.Root>
