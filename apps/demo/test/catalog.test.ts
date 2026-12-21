import { describe, expect, it } from 'vitest';
import {
  compareSequence,
  EMPTY_SELECTION,
  entityOptions,
  isNumericSignal,
  reconcileSelection,
  resolveStream,
  signalLabel,
  signalOptions,
  sourceOptions,
  streamInCatalog,
} from '../src/catalog';
import { CATALOG, signal } from './catalog-fixture';

describe('catalog selection logic', () => {
  it('treats exactly the integer, float and decimal logical types as numeric', () => {
    const numeric = ['int32', 'int64', 'uint32', 'uint64', 'float32', 'float64', 'decimal'] as const;
    for (const type of numeric) {
      expect(isNumericSignal(signal('p', 'x', type))).toBe(true);
    }
    for (const type of ['boolean', 'string', 'enum', 'timestamp', 'array', 'object'] as const) {
      expect(isNumericSignal(signal('p', 'x', type))).toBe(false);
    }
  });

  it('labels signals from the descriptor display name and unit', () => {
    expect(signalLabel(signal('p', 'x', 'int32', { displayName: 'Depth', unit: 'm' }))).toBe('Depth (m)');
    expect(signalLabel(signal('p', 'x', 'int32', { displayName: 'Ratio' }))).toBe('Ratio');
  });

  it('lists sources, entities and numeric signals per provider', () => {
    expect(sourceOptions(CATALOG)).toEqual([
      { title: 'Source one', value: 'p.one' },
      { title: 'Source two', value: 'p.two' },
    ]);
    expect(entityOptions(CATALOG, 'p.one').map((o) => o.value)).toEqual(['e1', 'e2']);
    expect(entityOptions(CATALOG, 'p.two')).toEqual([]);
    expect(entityOptions(CATALOG, null)).toEqual([]);
    expect(signalOptions(CATALOG, 'p.one')).toEqual([
      { title: 'Depth (m)', value: 'depth' },
      { title: 'Ratio', value: 'ratio' },
      { title: 'Counter (events)', value: 'counter' },
      { title: 'Small', value: 'small' },
      { title: 'Price (credits)', value: 'price' },
    ]);
    expect(signalOptions(CATALOG, 'p.two')).toEqual([{ title: 'Speed (m/s)', value: 'speed' }]);
  });

  it('adds providers that only appear through signals', () => {
    const catalog = { ...CATALOG, signals: [...CATALOG.signals, signal('p.three', 'z', 'int64')] };
    expect(sourceOptions(catalog).map((o) => o.value)).toEqual(['p.one', 'p.two', 'p.three']);
  });

  it('auto-selects a sole source or entity on the first load only, and never a signal', () => {
    const single = { ...CATALOG, sources: CATALOG.sources.slice(0, 1), entities: CATALOG.entities.slice(0, 1) };
    const onlyOne = { ...single, signals: single.signals.filter((s) => s.providerId === 'p.one') };
    expect(reconcileSelection(onlyOne, EMPTY_SELECTION)).toEqual(EMPTY_SELECTION);
    expect(reconcileSelection(onlyOne, EMPTY_SELECTION, { autoSelect: true })).toEqual({
      providerId: 'p.one',
      entityId: 'e1',
      signalId: null,
    });
    expect(reconcileSelection(CATALOG, EMPTY_SELECTION, { autoSelect: true })).toEqual(EMPTY_SELECTION);
  });

  it('clears the signal instead of choosing a replacement when the selected entity disappears', () => {
    const onlyE2 = { ...CATALOG, entities: CATALOG.entities.filter((e) => e.id !== 'e1') };
    const selected = { providerId: 'p.one', entityId: 'e1', signalId: 'depth' };
    for (const autoSelect of [false, true]) {
      expect(reconcileSelection(onlyE2, selected, { autoSelect })).toEqual({
        providerId: 'p.one',
        entityId: null,
        signalId: null,
      });
    }
    // A provider that disappears takes everything with it, even when another single source remains.
    const onlyTwo = { ...CATALOG, sources: CATALOG.sources.filter((src) => src.providerId === 'p.two') };
    const withoutOne = { ...onlyTwo, signals: onlyTwo.signals.filter((sig) => sig.providerId === 'p.two') };
    expect(reconcileSelection(withoutOne, selected, { autoSelect: true })).toEqual(EMPTY_SELECTION);
    // An entity that disappears does not invalidate a signal that is not entity-scoped.
    expect(reconcileSelection(CATALOG, { providerId: 'p.two', entityId: 'gone', signalId: 'speed' })).toEqual({
      providerId: 'p.two',
      entityId: null,
      signalId: 'speed',
    });
  });

  it('tells whether a stream key is still in the catalog', () => {
    expect(streamInCatalog(CATALOG, { providerId: 'p.one', entityId: 'e1', signalId: 'depth' })).toBe(true);
    expect(streamInCatalog(CATALOG, { providerId: 'p.one', entityId: 'e9', signalId: 'depth' })).toBe(false);
    expect(streamInCatalog(CATALOG, { providerId: 'p.one', entityId: 'e1', signalId: 'mode' })).toBe(false);
    expect(streamInCatalog(CATALOG, { providerId: 'p.two', signalId: 'speed' })).toBe(true);
  });

  it('drops selections that the catalog does not contain or that are not numeric', () => {
    expect(reconcileSelection(CATALOG, { providerId: 'p.one', entityId: 'gone', signalId: 'mode' })).toEqual({
      providerId: 'p.one',
      entityId: null,
      signalId: null,
    });
    expect(reconcileSelection(CATALOG, { providerId: 'unknown', entityId: 'e1', signalId: 'depth' })).toEqual(
      EMPTY_SELECTION,
    );
  });

  it('resolves a stream key only when the selection is complete', () => {
    expect(resolveStream(CATALOG, { providerId: 'p.one', entityId: null, signalId: 'depth' })).toBeUndefined();
    expect(resolveStream(CATALOG, { providerId: 'p.one', entityId: 'e2', signalId: 'depth' })).toEqual({
      providerId: 'p.one',
      entityId: 'e2',
      signalId: 'depth',
    });
    expect(resolveStream(CATALOG, { providerId: 'p.one', entityId: 'e2', signalId: 'mode' })).toBeUndefined();
    // Not entity-scoped: the key has no entity.
    expect(resolveStream(CATALOG, { providerId: 'p.two', entityId: null, signalId: 'speed' })).toEqual({
      providerId: 'p.two',
      signalId: 'speed',
    });
  });

  it('compares 64-bit sequences without precision loss', () => {
    expect(compareSequence('9007199254740993', '9007199254740992')).toBe(1);
    expect(compareSequence('2', '10')).toBe(-1);
    expect(compareSequence('5', '5')).toBe(0);
  });
});
