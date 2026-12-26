import { createHmac } from 'node:crypto';

const BASE32_ALPHABET = 'ABCDEFGHIJKLMNOPQRSTUVWXYZ234567';
const PERIOD_MS = 30_000;

function decodeBase32(value: string): Buffer {
	const bits = [...value.toUpperCase().replace(/[\s=]/g, '')]
		.map((char) => BASE32_ALPHABET.indexOf(char).toString(2).padStart(5, '0'))
		.join('');
	return Buffer.from((bits.match(/.{8}/g) ?? []).map((byte) => parseInt(byte, 2)));
}

/** The current 6-digit code for an authenticator key (RFC 6238 with SHA-1 and 30 seconds). */
export function generateTotp(sharedKey: string): string {
	const counter = Buffer.alloc(8);
	counter.writeBigUInt64BE(BigInt(Math.floor(Date.now() / PERIOD_MS)));
	const hash = createHmac('sha1', decodeBase32(sharedKey)).update(counter).digest();
	const offset = hash.readUInt8(hash.length - 1) & 0xf;
	const code = (hash.readUInt32BE(offset) & 0x7fffffff) % 1_000_000;
	return String(code).padStart(6, '0');
}
