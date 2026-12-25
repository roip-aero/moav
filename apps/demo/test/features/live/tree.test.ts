import type { CatalogManifest } from '@moav/client';
import { describe, expect, it } from 'vitest';
import { buildTree, filterTree } from '../../../src/features/live/tree';
import type { TreeNode } from '../../../src/features/live/tree';
import { CATALOG, signal } from '../../catalog-fixture';

const NESTED: CatalogManifest = {
  ...CATALOG,
  sources: [
    ...CATALOG.sources,
    { providerId: 'p.three', displayName: 'Source three', revision: 'r1', capabilities: [] },
  ],
  reports: CATALOG.reports.map((r) => (r.id === 'p.one.report' ? { ...r, categoryPath: ['Hull', 'Sensors'] } : r)),
  signals: [
    ...CATALOG.signals.filter((s) => s.id !== 'depth'),
    signal('p.one', 'depth', 'int32', { displayName: 'Depth', unit: 'm', categoryPath: ['Hull', 'Sensors', 'Deep'] }),
  ],
};

function lines(nodes: readonly TreeNode[], depth = 0): string[] {
  return nodes.flatMap((n) => [`${'  '.repeat(depth)}${n.type}:${n.label}`, ...lines(n.children, depth + 1)]);
}

function all(nodes: readonly TreeNode[]): TreeNode[] {
  return nodes.flatMap((n) => [n, ...all(n.children)]);
}

describe('discovery tree', () => {
  it('shows every source, entity, report with its nested categories and signal', () => {
    const tree = buildTree(NESTED);
    expect(tree.map((n) => n.label)).toEqual(['Source one', 'Source two', 'Source three']);
    expect(lines(tree).slice(0, 7)).toEqual([
      'source:Source one',
      '  entity:Entity one',
      '    category:Hull',
      '      category:Sensors',
      '        report:Report one',
      '          signal:Ratio',
      '          signal:Counter (events)',
    ]);
    expect(lines(tree)).toContain('          category:Deep');
    const nodes = all(tree);
    // Both entities own the entity-scoped report and its eight signals; the other report has one signal.
    expect(nodes.filter((n) => n.type === 'signal')).toHaveLength(2 * 8 + 1);
    expect(new Set(nodes.map((n) => n.id)).size).toBe(nodes.length);
  });

  it('offers exactly the numeric streams and the reports for selection', () => {
    const nodes = all(buildTree(NESTED));
    const streams = nodes.flatMap((n) => (n.stream ? [n.stream] : []));
    expect(streams).toContainEqual({ providerId: 'p.one', entityId: 'e2', signalId: 'depth' });
    expect(streams).toContainEqual({ providerId: 'p.two', signalId: 'speed' });
    expect(streams.map((s) => s.signalId)).not.toContain('mode');
    expect(nodes.flatMap((n) => (n.report ? [n.report] : []))).toEqual([
      { providerId: 'p.one', entityId: 'e1', reportId: 'p.one.report' },
      { providerId: 'p.one', entityId: 'e2', reportId: 'p.one.report' },
      { providerId: 'p.two', reportId: 'p.two.report' },
    ]);
  });

  it('keeps matches with their ancestors and descendants when searched', () => {
    const tree = buildTree(NESTED);
    expect(filterTree(tree, '  ')).toBe(tree);
    expect(lines(filterTree(tree, 'speed'))).toEqual([
      'source:Source two',
      '  report:Report two',
      '    signal:Speed (m/s)',
    ]);
    expect(all(filterTree(tree, 'entity two')).filter((n) => n.type === 'signal')).toHaveLength(8);
    expect(filterTree(tree, 'nothing like this')).toEqual([]);
  });
});
