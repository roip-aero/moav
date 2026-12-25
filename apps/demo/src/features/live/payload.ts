import { isLosslessNumber } from '@moav/client';
import { exactText } from '../../format';

/** A report payload as indented JSON; numbers the parser kept exact are shown with all their digits. */
export function payloadText(data: unknown): string {
  return JSON.stringify(data, (_key, value: unknown) => (isLosslessNumber(value) ? exactText(value) : value), 2);
}
