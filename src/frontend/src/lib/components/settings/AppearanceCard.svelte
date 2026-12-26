<script lang="ts">
	import { Check, Monitor, Moon, Sun } from '@lucide/svelte';
	import * as Card from '#lib/components/ui/card';
	import { getPalette, getTheme, palettes, setPalette, setTheme } from '#lib/state/theme.svelte.ts';
	import * as m from '#lib/paraglide/messages';

	const modes = [
		{ id: 'light', label: m.theme_light, icon: Sun },
		{ id: 'dark', label: m.theme_dark, icon: Moon },
		{ id: 'system', label: m.theme_system, icon: Monitor }
	] as const;
	const labels = {
		iris: m.settings_appearance_iris,
		pine: m.settings_appearance_pine,
		lagoon: m.settings_appearance_lagoon
	};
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

		<fieldset class="min-w-0">
			<legend class="mb-2 text-sm font-medium">{m.settings_appearance_palette()}</legend>
			<div class="grid gap-3 @xl:grid-cols-3">
				{#each palettes as id (id)}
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
							class="flex min-w-0 flex-1 items-center gap-3 rounded-xl border border-input p-2.5 peer-checked:border-primary peer-checked:ring-1 peer-checked:ring-primary peer-hover:border-primary peer-focus-visible:outline-2 peer-focus-visible:outline-offset-2 peer-focus-visible:outline-ring @xl:flex-col"
						>
							<!-- Scope only the miniature so the selection ring always uses the active palette. -->
							<span
								data-palette={id}
								aria-hidden="true"
								class="flex h-12 w-16 shrink-0 overflow-hidden rounded-md border border-border bg-background @xl:h-24 @xl:w-full"
							>
								<span
									class="flex w-1/4 flex-col gap-1 border-e border-border bg-card p-1 @xl:gap-2 @xl:p-2"
								>
									<span class="h-1.5 w-1/2 rounded-sm bg-primary @xl:h-2"></span>
									<span class="h-1.5 rounded-sm bg-accent @xl:h-3"></span>
									<span class="h-1 rounded-sm bg-muted-foreground/30"></span>
								</span>
								<span class="flex flex-1 flex-col gap-1 p-1.5 @xl:gap-2 @xl:p-3">
									<span class="flex items-center justify-between">
										<span class="h-1 w-2/5 rounded-sm bg-foreground @xl:h-1.5"></span>
										<span class="h-1.5 w-1/3 rounded-sm bg-primary @xl:h-3"></span>
									</span>
									<span
										class="flex flex-1 flex-col justify-evenly rounded-sm border border-border bg-card px-1 @xl:px-2"
									>
										{#each [1, 2] as row (row)}
											<span class="flex items-center gap-1.5">
												<span class="size-1 rounded-full bg-primary/70 @xl:size-2"></span>
												<span class="h-1 w-1/2 rounded-full bg-muted-foreground/40"></span>
											</span>
										{/each}
									</span>
								</span>
							</span>
							<span
								class="flex w-full min-w-0 items-center justify-between gap-1 text-sm font-medium"
							>
								{labels[id]()}
								{#if getPalette() === id}
									<Check class="size-4 shrink-0 text-primary" aria-hidden="true" />
								{/if}
							</span>
						</span>
					</label>
				{/each}
			</div>
		</fieldset>
	</Card.Content>
</Card.Root>
