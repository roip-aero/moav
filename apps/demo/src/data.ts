// Turns a JSON value into labelled rows, so payloads and results are read as fields rather than as source text.
import { isLosslessNumber } from '@moav/client';

export interface DataRow {
  /** Position in the value; unique. */
  readonly key: string;
  readonly depth: number;
  readonly label: string;
  /** `null` for the heading of a nested object or list. */
  readonly text: string | null;
}

/** Rows shown at most; the JSON text next to them is complete. */
export const MAX_DATA_ROWS = 100;

type Plain = Readonly<Record<string, unknown>>;

function isObject(value: unknown): value is Plain {
  return typeof value === 'object' && value !== null && !Array.isArray(value) && !isLosslessNumber(value);
}

const isScalar = (value: unknown): boolean => !isObject(value) && !Array.isArray(value);

/** A scalar as it was received; numbers the parser kept exact show all their digits. */
function scalarText(value: unknown): string {
  if (isLosslessNumber(value)) return value.value;
  if (value === '') return '(empty text)';
  return typeof value === 'string' ? value : String(value);
}

/** A value short enough for one line, or `undefined`. */
function inline(value: unknown): string | undefined {
  if (isScalar(value)) return scalarText(value);
  if (Array.isArray(value)) {
    if (!value.length) return '(empty list)';
    return value.every(isScalar) ? value.map(scalarText).join(', ') : undefined;
  }
  return Object.keys(value as Plain).length ? undefined : '(no fields)';
}

/** `name views, value 3` for an object of scalars inside a list. */
function listItem(value: unknown): string | undefined {
  const text = inline(value);
  if (text !== undefined || !isObject(value)) return text;
  const entries = Object.entries(value);
  return entries.every(([, v]) => isScalar(v))
    ? entries.map(([k, v]) => `${k} ${scalarText(v)}`).join(', ')
    : undefined;
}

export function dataRows(value: unknown): DataRow[] {
  const whole = inline(value);
  if (whole !== undefined) {
    return [{ key: '', depth: 0, label: 'Value', text: whole }];
  }
  const rows: DataRow[] = [];
  const visit = (container: unknown, parent: string, depth: number): void => {
    const list = Array.isArray(container);
    for (const [name, child] of Object.entries(container as Plain)) {
      if (rows.length >= MAX_DATA_ROWS) return;
      const key = `${parent}/${name}`;
      const text = (list ? listItem(child) : inline(child)) ?? null;
      rows.push({ key, depth, label: list ? String(Number(name) + 1) : name, text });
      if (text === null) visit(child, key, depth + 1);
    }
  };
  visit(value, '', 0);
  return rows;
}
