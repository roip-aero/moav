// The discovery tree, built from catalog descriptors only: source → entity → category path → report → signal.
import type { CatalogManifest, ReportDescriptor, ReportKey, SignalDescriptor, StreamKey } from '@moav/client';
import { isNumericSignal, requiresEntity, signalLabel, sourceOptions } from '../../catalog';

export interface TreeNode {
  /** Unique within the tree. */
  readonly id: string;
  readonly type: 'source' | 'entity' | 'category' | 'report' | 'signal';
  readonly label: string;
  /** Identifiers and tags the search also looks at. */
  readonly terms: string;
  readonly detail?: string;
  /** Set on a numeric signal that can be selected. */
  readonly stream?: StreamKey;
  /** Set on a report that can be subscribed. */
  readonly report?: ReportKey;
  readonly children: readonly TreeNode[];
}

interface Branch extends TreeNode {
  readonly children: Branch[];
}

function node(parent: string, type: TreeNode['type'], key: string, label: string, extra: Partial<Branch> = {}): Branch {
  return { id: `${parent}/${JSON.stringify([type, key])}`, type, label, terms: key, children: [], ...extra };
}

/** The node at `path` below `parent`, creating the categories that are missing. */
function category(parent: Branch, path: readonly string[]): Branch {
  let current = parent;
  for (const name of path) {
    let next = current.children.find((c) => c.type === 'category' && c.label === name);
    if (!next) {
      next = node(current.id, 'category', name, name);
      current.children.push(next);
    }
    current = next;
  }
  return current;
}

function startsWith(path: readonly string[], prefix: readonly string[]): boolean {
  return prefix.every((part, i) => path[i] === part);
}

function addSignal(
  parent: Branch,
  inherited: readonly string[],
  signal: SignalDescriptor,
  stream: StreamKey | undefined,
): void {
  // A signal's own categories nest below its report's; a different path is shown in full.
  const path = startsWith(signal.categoryPath, inherited)
    ? signal.categoryPath.slice(inherited.length)
    : signal.categoryPath;
  const target = category(parent, path);
  target.children.push(
    node(target.id, 'signal', signal.id, signalLabel(signal), {
      terms: [signal.id, ...signal.tags].join(' '),
      detail: signal.valueType,
      ...(stream && isNumericSignal(signal) ? { stream } : {}),
    }),
  );
}

/** Adds a report with its signals below `parent`; `entityId` is `null` when nothing can be subscribed here. */
function addReport(
  parent: Branch,
  report: ReportDescriptor,
  signals: readonly SignalDescriptor[],
  entityId: string | undefined | null,
): void {
  const { providerId } = report;
  const scope = entityId ? { providerId, entityId } : { providerId };
  const target = category(parent, report.categoryPath);
  const branch = node(target.id, 'report', report.id, report.displayName || report.id, {
    terms: [report.id, ...report.tags].join(' '),
    ...(entityId === null ? { detail: 'no entity declared' } : { report: { ...scope, reportId: report.id } }),
  });
  target.children.push(branch);
  for (const signal of signals) {
    addSignal(branch, report.categoryPath, signal, entityId === null ? undefined : { ...scope, signalId: signal.id });
  }
}

export function buildTree(catalog: CatalogManifest): TreeNode[] {
  return sourceOptions(catalog).map(({ value: providerId, title }) => {
    const source = node('', 'source', providerId, title);
    const entities = catalog.entities
      .filter((e) => e.providerId === providerId)
      .map((e) => node(source.id, 'entity', e.id, e.displayName || e.id, { terms: `${e.id} ${e.entityType ?? ''}` }));
    const entityIds = catalog.entities.filter((e) => e.providerId === providerId).map((e) => e.id);
    source.children.push(...entities);

    const reports = catalog.reports.filter((r) => r.providerId === providerId);
    const signals = catalog.signals.filter((s) => s.providerId === providerId);
    for (const report of reports) {
      const owned = signals.filter((s) => s.reportId === report.id);
      if (!report.entityScoped) {
        addReport(source, report, owned, undefined);
      } else if (entities.length === 0) {
        addReport(source, report, owned, null);
      } else {
        entities.forEach((entity, i) => addReport(entity, report, owned, entityIds[i]));
      }
    }
    // Signals whose report the catalog does not describe are still discoverable.
    for (const signal of signals.filter((s) => !reports.some((r) => r.id === s.reportId))) {
      const key = { providerId, signalId: signal.id };
      if (requiresEntity(catalog, signal)) {
        entities.forEach((entity, i) => addSignal(entity, [], signal, { ...key, entityId: entityIds[i] as string }));
      } else {
        addSignal(source, [], signal, key);
      }
    }
    return source;
  });
}

/** Keeps matching nodes with everything below them, and the ancestors of matching nodes. */
export function filterTree(nodes: readonly TreeNode[], query: string): readonly TreeNode[] {
  const needle = query.trim().toLowerCase();
  if (!needle) {
    return nodes;
  }
  return nodes.flatMap((candidate) => {
    if (`${candidate.label} ${candidate.terms} ${candidate.detail ?? ''}`.toLowerCase().includes(needle)) {
      return [candidate];
    }
    const children = filterTree(candidate.children, needle);
    return children.length ? [{ ...candidate, children }] : [];
  });
}
