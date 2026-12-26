import { readFileSync } from 'node:fs';

interface AppHostSettings {
	Ports: { Frontend: number };
}

interface DevelopmentSettings {
	Seed: { Users: { Email: string; Password: string }[] };
}

/** Mailpit's web port, as an offset from the frontend port (see the AppHost's Program.cs). */
const MAILPIT_PORT_OFFSET = 8;

function readSettings<T>(path: string, variables: string): T {
	try {
		return JSON.parse(
			readFileSync(new URL(`../../../backend/${path}`, import.meta.url), 'utf8')
		) as T;
	} catch (cause) {
		throw new Error(`Cannot read ${path}. Set ${variables} instead.`, { cause });
	}
}

function resolveBaseUrl(): string {
	if (process.env.E2E_BASE_URL) return process.env.E2E_BASE_URL;
	const settings = readSettings<AppHostSettings>(
		'MyProject.AppHost/appsettings.json',
		'E2E_BASE_URL'
	);
	return `http://localhost:${settings.Ports.Frontend}`;
}

function resolveMailpitUrl(baseUrl: string): string {
	if (process.env.E2E_MAILPIT_URL) return process.env.E2E_MAILPIT_URL;
	const url = new URL(baseUrl);
	url.port = String(Number(url.port) + MAILPIT_PORT_OFFSET);
	return url.origin;
}

function resolveSuperuser(): { email: string; password: string } {
	const variables = 'E2E_SUPERUSER_EMAIL and E2E_SUPERUSER_PASSWORD';
	const { E2E_SUPERUSER_EMAIL: email, E2E_SUPERUSER_PASSWORD: password } = process.env;
	if (email && password) return { email, password };

	const path = 'MyProject.WebApi/appsettings.Development.json';
	const [user] = readSettings<DevelopmentSettings>(path, variables).Seed.Users;
	if (!user) throw new Error(`${path} seeds no user. Set ${variables} instead.`);
	return { email: user.Email, password: user.Password };
}

const baseUrl = resolveBaseUrl();

/** Where the running stack is and who its superuser is: environment variables, else dev settings. */
export const environment = {
	baseUrl,
	mailpitUrl: resolveMailpitUrl(baseUrl),
	superuser: resolveSuperuser()
};
