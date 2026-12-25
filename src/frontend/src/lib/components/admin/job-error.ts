import { toast } from '#lib/components/ui/sonner';
import * as m from '#lib/paraglide/messages';

export async function copyJobError(error: string): Promise<void> {
	try {
		await navigator.clipboard.writeText(error);
		toast.success(m.admin_jobDetail_errorCopied());
	} catch {
		toast.error(m.admin_jobDetail_errorCopyFailed());
	}
}
