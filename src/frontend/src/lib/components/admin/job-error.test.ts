import { beforeEach, describe, expect, it, vi } from 'vitest';
import { render } from 'svelte/server';
import { toast } from '#lib/components/ui/sonner';
import type { JobExecution } from '#lib/types';
import { buttonClassesFor } from '../../../test-utils';
import { copyJobError } from './job-error';
import JobExecutionHistory from './JobExecutionHistory.svelte';
import OpenJobErrorDetails from './test-fixtures/OpenJobErrorDetails.svelte';

vi.mock('#lib/components/ui/sonner', () => ({
	toast: { success: vi.fn(), error: vi.fn() }
}));

const FAILED: JobExecution = {
	jobId: '1',
	status: 'Failed',
	startedAt: '2026-01-02T03:04:05Z',
	error: 'Connection refused'
};
const SUCCEEDED: JobExecution = { jobId: '2', status: 'Succeeded', error: null };

describe('JobExecutionHistory', () => {
	it('offers a 44px button with a dated name in the mobile and the desktop layout', () => {
		const { body } = render(JobExecutionHistory, { props: { executions: [FAILED, SUCCEEDED] } });
		const [mobile = '', desktop = ''] = body.split('<table');

		for (const layout of [mobile, desktop]) {
			expect(layout.match(/aria-label="View error from [^"]*2026[^"]*"/g)).toHaveLength(1);
			expect(buttonClassesFor(layout, 'View error from')).toContain('min-h-11');
		}
	});

	it('offers no button for an execution without an error', () => {
		const { body } = render(JobExecutionHistory, { props: { executions: [SUCCEEDED] } });

		expect(body).not.toContain('View error');
	});
});

describe('JobErrorDetails', () => {
	it('shows the whole error in a named, focusable region that wraps and scrolls', () => {
		const error = `${'x'.repeat(5000)}\n  at the end`;
		const { body } = render(OpenJobErrorDetails, { props: { error } });
		const region = /<pre[^>]*>/.exec(body)?.[0];

		expect(body).toContain(`${error}</pre>`);
		expect(region).toContain('role="region"');
		expect(region).toContain('aria-label="Execution error"');
		expect(region).toContain('tabindex="0"');
		expect(region).toContain('overflow-y-auto');
		expect(region).toContain('wrap-anywhere');
		expect(region).toContain('whitespace-pre-wrap');
		expect(buttonClassesFor(body, 'Copy error')).toContain('min-h-11');
	});

	it('renders markup in the error as text', () => {
		const error = '<img src=x onerror=alert(1)>';
		const { body } = render(OpenJobErrorDetails, { props: { error } });

		expect(body).not.toContain('<img');
		expect(body).toContain('&lt;img src=x onerror=alert(1)');
	});
});

describe('copyJobError', () => {
	const writeText = vi.fn();

	beforeEach(() => {
		vi.clearAllMocks();
		vi.stubGlobal('navigator', { clipboard: { writeText } });
		return () => vi.unstubAllGlobals();
	});

	it('copies the error unchanged and confirms without repeating it', async () => {
		writeText.mockResolvedValue(undefined);

		await copyJobError('<b>line 1</b>\n  line 2');

		expect(writeText).toHaveBeenCalledExactlyOnceWith('<b>line 1</b>\n  line 2');
		expect(toast.success).toHaveBeenCalledExactlyOnceWith('Error copied to clipboard');
	});

	it('reports a refused clipboard', async () => {
		writeText.mockRejectedValue(new Error('denied'));

		await copyJobError('secret');

		expect(toast.success).not.toHaveBeenCalled();
		expect(toast.error).toHaveBeenCalledExactlyOnceWith('Failed to copy to clipboard');
	});
});
