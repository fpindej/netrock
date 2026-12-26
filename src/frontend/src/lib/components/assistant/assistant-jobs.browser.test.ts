import { afterEach, beforeEach, expect, it, vi } from 'vitest';
import { page } from 'vitest/browser';
import { render } from 'vitest-browser-svelte';
import { AssistantHelp } from '#lib/components/assistant';
import * as m from '#lib/paraglide/messages';
import type { AssistantStatus } from '#lib/types';
import type { components } from '#lib/api/v1';
import '../../../styles/index.css';

const client = vi.hoisted(() => ({ GET: vi.fn(), POST: vi.fn() }));
vi.mock('#lib/api/client.ts', () => ({ browserClient: client }));

const status: AssistantStatus = {
	isAvailable: true,
	provider: 'Gateway',
	model: 'Atlas',
	models: { Gateway: ['Atlas'] },
	historyEnabled: true,
	toolsEnabled: true,
	actionsEnabled: true,
	usedToday: 4,
	userLimit: 20
};
const list = '/api/v1/assistant/tools/jobs';
const detail = list + '/{jobId}';
const propose = detail + '/proposals';
const cancel = '/api/v1/assistant/tools/actions/cancel';
const confirm = '/api/v1/assistant/tools/actions/confirm';
const jobId = 'customer-defined-recurring-maintenance-job-with-a-long-unbroken-identifier';
const approvalToken = 'fixture-approval';

function fixture({
	paused = false,
	expired = false,
	actionsEnabled = true,
	toolsEnabled = true
} = {}) {
	const job: components['schemas']['AssistantJobResponse'] = {
		id: jobId,
		cron: '0 4 * * *',
		isPaused: paused,
		lastRunOutcome: 'Succeeded'
	};
	const operation = paused ? 'Resume' : 'Pause';
	const ok = (data: unknown) => ({ data, response: new Response() });
	client.GET.mockImplementation(async (path: string) => {
		if (path === list) return ok({ jobs: [{ ...job }], truncated: false });
		if (path === detail) return ok({ job: { ...job }, recentRuns: [{ status: 'Failed' }] });
		throw new Error('Unexpected GET ' + path);
	});
	client.POST.mockImplementation(async (path: string) => {
		if (path === propose)
			return ok({
				jobId,
				operation,
				isPaused: paused,
				approvalToken,
				expiresAt: new Date(Date.now() + (expired ? -1000 : 60000)).toISOString()
			});
		if (path === cancel) return { response: new Response(null, { status: 204 }) };
		if (path === confirm) {
			job.isPaused = !paused;
			return ok({ jobId, operation, isPaused: job.isPaused });
		}
		throw new Error('Unexpected POST ' + path);
	});
	return render(AssistantHelp, {
		status: { ...status, actionsEnabled, toolsEnabled },
		onClose: vi.fn(),
		onExpand: vi.fn()
	});
}

const button = (name: string) => page.getByRole('button', { name, exact: true });
const inspect = () => page.getByRole('button', { name: jobId, exact: false }).click();
async function openJob() {
	await button(m.nav_adminJobs()).click();
	await inspect();
	await expect.element(page.getByText(m.admin_jobs_status_failed())).toBeVisible();
}

beforeEach(() => {
	vi.resetAllMocks();
	document.documentElement.dataset.palette = 'pine';
});
afterEach(() => {
	delete document.documentElement.dataset.palette;
	expect(client.POST).not.toHaveBeenCalledWith('/api/v1/assistant/help', expect.anything());
});

it('keeps the tool hidden without inspection access', async () => {
	await fixture({ toolsEnabled: false, actionsEnabled: false });
	await expect.element(button(m.nav_adminJobs())).not.toBeInTheDocument();
	await page.getByLabelText(m.assistant_help_questionLabel()).fill('inspect jobs');
	await button(m.assistant_help_ask()).click();
	await expect.element(page.getByText(m.assistant_jobs_unavailable())).toBeVisible();
	expect(client.POST).not.toHaveBeenCalled();
	expect(client.GET).not.toHaveBeenCalled();
});

it('handles inspect jobs locally and shows no mutations for read-only access', async () => {
	await fixture({ actionsEnabled: false });
	await page.getByLabelText(m.assistant_help_questionLabel()).fill('inspect jobs');
	await button(m.assistant_help_ask()).click();
	await inspect();
	await expect.element(page.getByText(m.admin_jobs_status_failed())).toBeVisible();
	expect(client.GET).toHaveBeenCalledWith(
		detail,
		expect.objectContaining({ params: { path: { jobId } }, cache: 'no-store' })
	);
	await expect.element(button(m.assistant_jobs_pause())).not.toBeInTheDocument();
	await expect.element(button(m.assistant_jobs_resume())).not.toBeInTheDocument();
	expect(client.POST).not.toHaveBeenCalled();
});

it('cancels the proposal and keeps its token out of the visible review', async () => {
	await fixture();
	await openJob();
	await button(m.assistant_jobs_pause()).click();
	await expect.element(page.getByText(m.assistant_jobs_pauseImpact())).toBeVisible();
	expect(document.body.textContent).not.toContain(approvalToken);
	expect(client.POST).toHaveBeenCalledOnce();
	await button(m.assistant_chat_cancel()).click();
	await expect.element(button(m.assistant_jobs_pause())).toBeEnabled();
	expect(client.POST).toHaveBeenCalledTimes(2);
	expect(client.POST).toHaveBeenLastCalledWith(
		cancel,
		expect.objectContaining({ body: { approvalToken } })
	);
});

it('submits only the reviewed change and refreshes the list on confirmation', async () => {
	await fixture({ paused: true });
	await openJob();
	await button(m.assistant_jobs_resume()).click();
	await expect.element(page.getByText(m.assistant_jobs_resumeImpact())).toBeVisible();
	expect(client.POST).toHaveBeenCalledOnce();
	expect(client.POST).toHaveBeenCalledWith(
		propose,
		expect.objectContaining({ params: { path: { jobId } }, body: { operation: 'Resume' } })
	);
	await button(m.assistant_jobs_confirmResume()).click();
	await expect.element(page.getByText(m.admin_jobDetail_resumeSuccess())).toBeVisible();
	expect(client.POST).toHaveBeenCalledTimes(2);
	expect(client.POST).toHaveBeenLastCalledWith(
		confirm,
		expect.objectContaining({ body: { jobId, operation: 'Resume', approvalToken } })
	);
	expect(client.GET).toHaveBeenLastCalledWith(list, expect.objectContaining({ cache: 'no-store' }));
	await expect.element(button(jobId + ' ' + m.admin_jobs_status_succeeded())).toBeVisible();
});

it('refuses to review a proposal for a different job', async () => {
	await fixture();
	await openJob();
	client.POST.mockResolvedValueOnce({
		data: {
			jobId: 'another-job',
			operation: 'Pause',
			isPaused: false,
			approvalToken,
			expiresAt: new Date(Date.now() + 60000).toISOString()
		},
		response: new Response()
	});
	await button(m.assistant_jobs_pause()).click();
	await expect.element(page.getByRole('alert')).toBeVisible();
	await expect.element(button(m.assistant_jobs_confirmPause())).not.toBeInTheDocument();
	expect(client.POST).toHaveBeenCalledOnce();
});

it('blocks an expired approval while allowing cancellation', async () => {
	await fixture({ expired: true });
	await openJob();
	await button(m.assistant_jobs_pause()).click();
	await expect.element(page.getByText(m.assistant_jobs_expired())).toBeVisible();
	await expect.element(button(m.assistant_jobs_confirmPause())).toBeDisabled();
	await expect.element(button(m.assistant_chat_cancel())).toBeEnabled();
	expect(client.POST).toHaveBeenCalledOnce();
});

it('fits long job IDs on narrow screens and cancels outstanding approval on close', async () => {
	await page.viewport(320, 740);
	const screen = await fixture();
	await button(m.nav_adminJobs()).click();
	const area = page.getByRole('region', { name: m.admin_jobs_title() });
	function fits() {
		const panel = area.element();
		expect(panel.scrollWidth).toBeLessThanOrEqual(panel.clientWidth);
		expect(document.documentElement.scrollWidth).toBeLessThanOrEqual(window.innerWidth);
	}
	await expect.element(page.getByRole('button', { name: jobId, exact: false })).toBeVisible();
	fits();
	await inspect();
	await expect.element(button(m.assistant_jobs_pause())).toBeVisible();
	fits();
	await button(m.assistant_jobs_pause()).click();
	await expect.element(button(m.assistant_jobs_confirmPause())).toBeEnabled();
	fits();
	await screen.unmount();
	expect(client.POST).toHaveBeenLastCalledWith(
		cancel,
		expect.objectContaining({ body: { approvalToken }, keepalive: true })
	);
});
