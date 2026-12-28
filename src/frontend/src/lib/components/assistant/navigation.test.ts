import { expect, it } from 'vitest';
import { navigationTarget } from './navigation';
import type { User } from '#lib/types';
const user = { permissions: ['jobs.view'] } as User;
it('resolves only the current user’s internal destinations', () => {
	expect(navigationTarget('Take me to the jobs page.', user)).toBe('admin/jobs');
	expect(navigationTarget('inspect jobs', user)).toBe('admin/jobs');
	expect(navigationTarget('ukaž stav úloh', { permissions: [] } as unknown as User)).toBeNull();
	expect(navigationTarget('otevři Nastavení', user)).toBe('settings');
	expect(navigationTarget('open my profile', user)).toBe('profile');
	expect(navigationTarget('Přejdi na jobs', user)).toBe('admin/jobs');
	expect(navigationTarget('go to Users', user)).toBeNull();
	expect(navigationTarget('open https://example.com', user)).toBeNull();
	expect(navigationTarget('How can I open settings?', user)).toBeUndefined();
});
