import type { OperationDescriptor } from '@moav/client';

/** An invented operation declaring one capability; its schemas are `<id>.input` and `<id>.output`. */
export function operation(providerId: string, id: string, capability: string): OperationDescriptor {
  return {
    providerId,
    id,
    version: 1,
    description: `Does ${id}`,
    category: 'simulation',
    capabilities: [capability],
    inputSchema: { schemaId: `${id}.input`, version: 1 },
    outputSchema: { schemaId: `${id}.output`, version: 1 },
    target: { requirement: 'none', entityTypes: [] },
    timeout: { minimumMs: 100, defaultMs: 1000, maximumMs: 2000 },
    supportsProgress: false,
    cancellable: false,
  };
}
