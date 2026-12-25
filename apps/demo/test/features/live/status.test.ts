import { describe, expect, it } from 'vitest';
import { interruptionText, statusSummary } from '../../../src/features/live/status';

describe('live status texts', () => {
  it('says how much of the selection is interrupted', () => {
    expect(interruptionText([])).toBeNull();
    expect(interruptionText(['live', 'failed'])).toBeNull();
    expect(interruptionText(['live', 'interrupted', 'recovering'])).toContain('2 of 3 streams');
    expect(interruptionText(['interrupted'])).toContain('every selected stream');
  });

  it('groups the streams by state for screen readers', () => {
    expect(
      statusSummary([
        { name: 'Depth', status: 'live' },
        { name: 'Speed', status: 'waitingForCatalog' },
        { name: 'Level', status: 'live' },
      ]),
    ).toBe('Depth, Level: live. Speed: waiting for catalog.');
    expect(statusSummary([])).toBe('');
  });
});
