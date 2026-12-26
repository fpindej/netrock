import { expect, type APIRequestContext } from '@playwright/test';
import { environment } from './environment.ts';
import { readJson } from './http.ts';

interface SearchResult {
	messages: { ID: string }[];
}

interface Message {
	Text: string;
}

/** Waits for the invitation sent to `email` and returns its set-password link. */
export async function getInvitationLink(
	request: APIRequestContext,
	email: string
): Promise<string> {
	const api = `${environment.mailpitUrl}/api/v1`;
	let messageId: string | undefined;

	await expect
		.poll(
			async () => {
				const response = await request.get(`${api}/search`, {
					params: { query: `to:"${email}"` }
				});
				const { messages } = await readJson<SearchResult>(response, 'search Mailpit');
				messageId = messages[0]?.ID;
				return messageId;
			},
			{ message: `invitation email for ${email}`, timeout: 20_000 }
		)
		.toBeDefined();

	const response = await request.get(`${api}/message/${messageId}`);
	const { Text: text } = await readJson<Message>(response, 'read the invitation');
	const link = /https?:\/\/\S+\/reset-password\?\S+/.exec(text)?.[0];
	if (!link) throw new Error(`The email to ${email} has no set-password link`);
	return link;
}
