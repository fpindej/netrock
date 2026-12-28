import { getContext, setContext } from 'svelte';

interface Assistant {
	readonly tenantId?: string;
	readonly available: boolean;
	readonly tabOpen: boolean;
	readonly open: boolean;
	show(): void;
}

const key = Symbol('assistant');
export const provideAssistant = (assistant: Assistant) => setContext(key, assistant);
export const useAssistant = () => getContext<Assistant | undefined>(key);
