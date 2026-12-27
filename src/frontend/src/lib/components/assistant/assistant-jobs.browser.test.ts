import { afterEach, beforeEach, expect, it, vi } from 'vitest';
import { page } from 'vitest/browser';
import { render } from 'vitest-browser-svelte';
import { AssistantHelp } from '#lib/components/assistant';
import * as m from '#lib/paraglide/messages';
import { page as route } from '$app/state';
import { getLocale, overwriteGetLocale } from '#lib/paraglide/runtime';
import SavedChatWorkspace from '../../../routes/(app)/test-fixtures/SavedChatWorkspace.svelte';
import { jobLabel } from '#lib/utils/jobs.ts';
import type { AssistantStatus, User } from '#lib/types';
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
	sharedLimitReached: false,
	userLimit: 20
};
const list = '/api/v1/assistant/tools/jobs';
const detail = list + '/{jobId}';
const propose = detail + '/proposals';
const cancel = '/api/v1/assistant/tools/actions/cancel';
const confirm = '/api/v1/assistant/tools/actions/confirm';
const jobId = 'customer-defined-recurring-maintenance-job-with-a-long-unbroken-identifier';
const approvalToken = 'fixture-approval';

const operator: User = {
	id: '00000000-0000-0000-0000-000000000001',
	firstName: 'Ada',
	lastName: 'Example',
	email: 'ada@example.com',
	username: 'ada@example.com',
	roles: ['Member'],
	permissions: [
		'assistant.use',
		'assistant.history',
		'assistant.tools',
		'assistant.actions',
		'jobs.view',
		'jobs.manage'
	],
	hasAvatar: false,
	emailConfirmed: true,
	twoFactorEnabled: true,
	hasPassword: true,
	linkedProviders: []
};
const scheduled = 'expired-refresh-token-cleanup';
const originalLocale = getLocale;
const originalRoute = route.route;
const originalUrl = route.url;
function fixture({
	workspace = false,
	paused = false,
	expired = false,
	actionsEnabled = true,
	toolsEnabled = true
} = {}) {
	const job: components['schemas']['AssistantJobResponse'] = {
		id: workspace ? scheduled : jobId,
		nextExecution: new Date(2026, 3, 15, 4).toISOString(),
		cron: '0 4 * * *',
		isPaused: paused,
		lastRunOutcome: 'Succeeded'
	};
	const operation = paused ? 'Resume' : 'Pause';
	const ok = (data: unknown) => ({ data, response: new Response() });
	client.GET.mockImplementation(async (path: string) => {
		if (workspace) {
			const activity = ['LoginSuccess', 'Logout', 'LoginSuccess'].map((action, i) => ({
				action,
				id: String(i),
				userId: operator.id,
				createdAt: new Date(2026, 3, 14, 9 - i).toISOString()
			}));
			if (path === '/api/users/me') return ok(operator);
			if (path === '/api/users/me/sessions') return ok({ activeCount: 2 });
			if (path === '/api/users/me/audit')
				return ok({ items: activity, totalCount: activity.length });
			if (path === '/api/v1/assistant/status') return ok(status);
			if (path === '/api/v1/admin/jobs') return ok([job]);
		}
		if (path === list) return ok({ jobs: [{ ...job }], truncated: false });
		if (path === detail)
			return ok({
				job: { ...job },
				recentRuns: ['Succeeded', 'Succeeded', 'Failed', 'Succeeded'].map((status, i) => ({
					status,
					startedAt: new Date(2026, 3, 14 - i, 4).toISOString()
				}))
			});
		throw new Error('Unexpected GET ' + path);
	});
	client.POST.mockImplementation(async (path: string) => {
		if (path === propose)
			return ok({
				jobId: job.id,
				operation,
				isPaused: paused,
				approvalToken,
				expiresAt: new Date(Date.now() + (expired ? -1000 : 60000)).toISOString()
			});
		if (path === cancel) return { response: new Response(null, { status: 204 }) };
		if (path === confirm) {
			job.isPaused = !paused;
			return ok({ jobId: job.id, operation, isPaused: job.isPaused });
		}
		throw new Error('Unexpected POST ' + path);
	});
	if (workspace) return render(SavedChatWorkspace, { user: operator, status });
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
	vi.useRealTimers();
	overwriteGetLocale(originalLocale);
	route.route = originalRoute;
	route.url = originalUrl;
	document.documentElement.classList.remove('dark');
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

it('lets the user reload after a read times out without retrying automatically', async () => {
	await fixture();
	const deadline = new AbortController();
	const timeout = vi.spyOn(AbortSignal, 'timeout').mockReturnValueOnce(deadline.signal);
	try {
		client.GET.mockImplementationOnce(
			(_path: string, { signal }: { signal: AbortSignal }) =>
				new Promise((_, reject) => {
					signal.addEventListener('abort', () => reject(signal.reason), { once: true });
				})
		);
		await button(m.nav_adminJobs()).click();
		await vi.waitFor(() => expect(client.GET).toHaveBeenCalledOnce());
		expect(timeout).toHaveBeenCalledWith(10_000);
		deadline.abort(new DOMException('read timed out', 'TimeoutError'));
		await expect.element(page.getByRole('alert')).toBeVisible();
		expect(client.GET).toHaveBeenCalledOnce();
		await button(m.assistant_jobs_reload()).click();
		await expect.element(page.getByRole('button', { name: jobId, exact: false })).toBeVisible();
		expect(client.GET).toHaveBeenCalledTimes(2);
		expect(client.POST).not.toHaveBeenCalled();
	} finally {
		timeout.mockRestore();
	}
});

it('treats a schedule as plain text and never submits it to the assistant', async () => {
	await fixture();
	await button(m.nav_adminJobs()).click();
	const schedule = '<a href="/settings">Open Settings</a>';
	client.GET.mockResolvedValueOnce({
		data: {
			job: { id: jobId, cron: schedule, isPaused: false, lastRunOutcome: 'Succeeded' },
			recentRuns: []
		},
		response: new Response()
	});
	await inspect();
	await expect.element(page.getByText(schedule, { exact: false })).toBeVisible();
	await expect.element(page.getByRole('link', { name: 'Open Settings' })).not.toBeInTheDocument();
	expect(client.POST).not.toHaveBeenCalled();
});

it('rejects details for a different job before offering actions', async () => {
	await fixture();
	await button(m.nav_adminJobs()).click();
	client.GET.mockResolvedValueOnce({
		data: {
			job: { id: 'another-job', cron: '0 4 * * *', isPaused: false, lastRunOutcome: 'Succeeded' },
			recentRuns: []
		},
		response: new Response()
	});
	await inspect();
	await expect.element(page.getByRole('alert')).toBeVisible();
	await expect.element(button(m.assistant_jobs_pause())).not.toBeInTheDocument();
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

async function captureJob(name: string) {
	await document.fonts.ready;
	await Promise.allSettled(
		document
			.getAnimations()
			.filter((a) => a.effect?.getComputedTiming().endTime !== Infinity)
			.map((a) => a.finished)
	);
	const dialog = page.getByRole('dialog').element();
	const panel = page.getByRole('region', { name: m.admin_jobs_title() }).element();
	for (const node of [document.documentElement, dialog, panel])
		expect(node.scrollWidth).toBeLessThanOrEqual(node.clientWidth);
	expect(dialog.scrollHeight).toBe(dialog.clientHeight);
	expect(document.body.innerHTML).not.toContain(approvalToken);
	if (import.meta.env.VITE_WORKSPACE_SCREENSHOTS === '1') {
		await page.screenshot({ path: '../../../../test-results/workspace/' + name + '.png' });
	}
}

it.each([1440, 375, 320])(
	'keeps job inspection and approval within the workspace at %i px',
	async (width) => {
		vi.setSystemTime(new Date(2026, 3, 14, 10));
		route.route = { id: '/(app)/dashboard' };
		route.url = new URL('http://localhost/dashboard');
		if (width === 320) {
			overwriteGetLocale(() => 'cs');
			document.documentElement.classList.add('dark');
		}
		await page.viewport(width, width === 1440 ? 900 : 740);
		await fixture({ workspace: true });
		await button(m.assistant_help_open()).click();
		await button(m.nav_adminJobs()).click();
		await page.getByRole('button', { name: jobLabel(scheduled), exact: false }).click();
		await expect.element(button(m.assistant_jobs_pause())).toBeVisible();
		await captureJob('assistant-job-' + width);
		await button(m.assistant_jobs_pause()).click();
		await expect.element(button(m.assistant_jobs_confirmPause())).toBeEnabled();
		await captureJob('assistant-approval-' + width);
	}
);
