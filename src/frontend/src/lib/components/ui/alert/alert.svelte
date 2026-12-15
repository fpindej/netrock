<script lang="ts">
	import type { WithElementRef } from 'bits-ui';
	import type { HTMLAttributes } from 'svelte/elements';
	import { type VariantProps, tv } from 'tailwind-variants';
	import { cn } from '#lib/utils/index.ts';

	const alertVariants = tv({
		base: 'relative w-full rounded-lg border px-4 py-3 text-sm [&>svg+div]:translate-y-[-3px] [&>svg]:absolute [&>svg]:start-4 [&>svg]:top-4 [&>svg]:text-foreground [&>svg~*]:ps-7',
		variants: {
			variant: {
				default: 'bg-background text-foreground',
				destructive:
					'border-destructive/50 text-destructive dark:border-destructive [&>svg]:text-destructive',
				// The text stays foreground (a success-colored text on the tint is below AA in the
				// light theme); the icon carries the color, lightened in the dark theme for contrast.
				success:
					'border-success/30 bg-success/10 text-foreground [&>svg]:text-success dark:border-success dark:[&>svg]:text-success-foreground'
			}
		},
		defaultVariants: {
			variant: 'default'
		}
	});

	type AlertVariant = VariantProps<typeof alertVariants>['variant'];

	let {
		class: className,
		variant = 'default',
		role = 'alert',
		ref = $bindable(null),
		children,
		...restProps
	}: WithElementRef<HTMLAttributes<HTMLDivElement>> & {
		variant?: AlertVariant;
		/**
		 * The ARIA role, `alert` by default. Pass `status` for a notice that is not urgent, or
		 * `note` for static text, so screen readers do not interrupt the user with it.
		 */
		role?: 'alert' | 'status' | 'note';
	} = $props();
</script>

<div bind:this={ref} {role} class={cn(alertVariants({ variant }), className)} {...restProps}>
	{@render children?.()}
</div>
