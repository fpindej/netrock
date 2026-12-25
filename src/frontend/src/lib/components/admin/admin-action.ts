import { handleMutationError, type MutationErrorOptions } from '#lib/api';
import { toast } from '#lib/components/ui/sonner';

interface AdminActionOptions extends MutationErrorOptions {
	/** Receives `true` before the request and always `false` after it. */
	setBusy: (busy: boolean) => void;
	/** The open dialog, focused on failure: disabling the focused button drops focus out of it. */
	getDialog?: () => Pick<HTMLElement, 'focus'> | null;
}

/**
 * Sends one admin mutation and reports a failed or thrown request as a toast. Resolves to whether
 * it succeeded and never rejects, so callers close dialogs and reload only on `true`.
 */
export async function runAdminAction(
	request: () => Promise<{ response: Response; error?: unknown }>,
	{ setBusy, getDialog, ...errorOptions }: AdminActionOptions
): Promise<boolean> {
	setBusy(true);
	try {
		const { response, error } = await request();
		if (response.ok) return true;
		handleMutationError(response, error, errorOptions);
	} catch {
		toast.error(errorOptions.fallback);
	} finally {
		setBusy(false);
	}
	getDialog?.()?.focus();
	return false;
}
