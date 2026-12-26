<script lang="ts">
	import { Button } from '#lib/components/ui/button';
	import type { CropArea } from 'svelte-easy-crop';
	import * as Dialog from '#lib/components/ui/dialog';
	import * as m from '#lib/paraglide/messages';
	import { toast } from '#lib/components/ui/sonner';
	import { refreshAll } from '$app/navigation';
	import { createCooldown } from '#lib/state';
	import { tick } from 'svelte';
	import { browserClient, getErrorMessage, handleMutationError } from '#lib/api';
	import { getCroppedBlob } from '#lib/utils';
	import AvatarSelectStep from './AvatarSelectStep.svelte';
	import AvatarCropStep from './AvatarCropStep.svelte';

	const ALLOWED_TYPES = ['image/jpeg', 'image/png', 'image/webp', 'image/gif'];
	const MAX_SIZE = 5 * 1024 * 1024; // 5 MB

	type Step = 'select' | 'crop' | 'remove';

	interface Props {
		open: boolean;
		hasAvatar: boolean | undefined;
		avatarUrl: string | null;
		displayName: string;
		initials: string;
	}

	let { open = $bindable(), hasAvatar, avatarUrl, displayName, initials }: Props = $props();

	let content = $state<HTMLElement | null>(null);
	let step: Step = $state('select');
	let previewUrl: string | null = $state(null);
	let fileError = $state('');
	let isLoading = $state(false);
	const cooldown = createCooldown();

	// Crop state
	let crop = $state({ x: 0, y: 0 });
	let zoom = $state(1);
	let pixelCrop: CropArea | null = $state(null);

	$effect(() => {
		if (!open) {
			handleBack();
			fileError = '';
		}
	});

	// Clean up object URL when component unmounts or previewUrl changes
	$effect(() => {
		const url = previewUrl;
		return () => {
			if (url) {
				URL.revokeObjectURL(url);
			}
		};
	});

	function validateFile(file: File): string | null {
		if (file.size > MAX_SIZE) return m.profile_avatar_fileTooLarge();
		if (!ALLOWED_TYPES.includes(file.type)) return m.profile_avatar_unsupportedFormat();
		return null;
	}

	function handleFileSelect(file: File) {
		const error = validateFile(file);
		if (error) {
			fileError = error;
			previewUrl = null;
			return;
		}

		fileError = '';

		previewUrl = URL.createObjectURL(file);

		// Reset crop state and advance to crop step
		crop = { x: 0, y: 0 };
		zoom = 1;
		pixelCrop = null;
		void changeStep('crop');
	}

	async function changeStep(next: Step) {
		step = next;
		await tick();
		content?.querySelector<HTMLElement>('[data-slot="dialog-title"]')?.focus();
	}
	function handleBack() {
		if (open) void changeStep('select');
		else step = 'select';

		previewUrl = null;
		crop = { x: 0, y: 0 };
		zoom = 1;
		pixelCrop = null;
	}

	async function handleUpload() {
		if (isLoading || cooldown.active || !previewUrl || !pixelCrop) return;
		isLoading = true;

		try {
			const blob = await getCroppedBlob(previewUrl, pixelCrop);
			const fd = new FormData();
			fd.append('File', blob, 'avatar.jpg');

			const { response, error } = await browserClient.PUT('/api/users/me/avatar', {
				// @ts-expect-error openapi-fetch types IFormFile as string, but the runtime needs a Blob/File for multipart
				body: { File: blob },
				bodySerializer() {
					return fd;
				}
			});

			if (response.ok) {
				previewUrl = null;
				toast.success(m.profile_avatar_updateSuccess());
				open = false;
				await refreshAll();
			} else {
				handleMutationError(response, error, {
					cooldown,
					fallback: m.profile_avatar_updateError(),
					onError() {
						toast.error(m.profile_avatar_updateError(), {
							description: getErrorMessage(error, '') || undefined
						});
					}
				});
			}
		} catch {
			toast.error(m.profile_avatar_updateError());
		} finally {
			isLoading = false;
		}
	}

	async function handleRemove() {
		if (isLoading || cooldown.active) return;
		isLoading = true;

		try {
			const { response, error } = await browserClient.DELETE('/api/users/me/avatar');

			if (response.ok) {
				toast.success(m.profile_avatar_removeSuccess());
				open = false;
				await refreshAll();
			} else {
				handleMutationError(response, error, {
					cooldown,
					fallback: m.profile_avatar_removeError(),
					onError() {
						toast.error(m.profile_avatar_removeError(), {
							description: getErrorMessage(error, '') || undefined
						});
					}
				});
			}
		} catch {
			toast.error(m.profile_avatar_removeError());
		} finally {
			isLoading = false;
		}
	}
</script>

<Dialog.Root bind:open>
	<Dialog.Content
		bind:ref={content}
		class="max-h-[90dvh] overflow-x-hidden overflow-y-auto wrap-anywhere sm:max-w-md [&_button]:h-auto [&_button]:min-h-11 [&_button]:whitespace-normal"
		escapeKeydownBehavior={isLoading ? 'ignore' : 'close'}
		interactOutsideBehavior={isLoading ? 'ignore' : 'close'}
		showCloseButton={!isLoading}
	>
		{#if step === 'select'}
			<AvatarSelectStep
				{avatarUrl}
				{displayName}
				{initials}
				{hasAvatar}
				{isLoading}
				{fileError}
				cooldownActive={cooldown.active}
				cooldownRemaining={cooldown.remaining}
				onfileselect={handleFileSelect}
				onremove={() => changeStep('remove')}
			/>
		{:else if step === 'remove'}
			<Dialog.Header>
				<Dialog.Title tabindex={-1} class="px-6 sm:ps-0">{m.profile_avatar_remove()}</Dialog.Title>
				<Dialog.Description>{m.profile_avatar_removeDescription()}</Dialog.Description>
			</Dialog.Header>
			<Dialog.Footer>
				<Button variant="outline" onclick={handleBack} disabled={isLoading}>
					{m.common_cancel()}
				</Button>
				<Button
					variant="destructive"
					onclick={handleRemove}
					disabled={isLoading || cooldown.active}
				>
					{cooldown.active
						? m.common_waitSeconds({ seconds: cooldown.remaining })
						: m.profile_avatar_remove()}
				</Button>
			</Dialog.Footer>
		{:else if previewUrl}
			<AvatarCropStep
				{previewUrl}
				bind:crop
				bind:zoom
				{isLoading}
				cooldownActive={cooldown.active}
				cooldownRemaining={cooldown.remaining}
				{pixelCrop}
				oncropcomplete={(pixels) => (pixelCrop = pixels)}
				onback={handleBack}
				onupload={handleUpload}
			/>
		{/if}
	</Dialog.Content>
</Dialog.Root>
