import { readFileSync } from 'node:fs';
import { parseJson } from '../src/index.js';
export const parity = parseJson(readFileSync(new URL('./validation-parity.json', import.meta.url), 'utf8')) as {
  formats: [string, unknown, unknown][];
  flags: ('duplicate' | 'outOfOrder')[];
  validity: ['latest' | 'lastValid', 'invalid' | 'unknown'][];
};
