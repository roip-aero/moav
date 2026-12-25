# Simulation dataset for demo.uav-a

Invented data used by `SyntheticUavAProvider` when `Dataset` is `Simulation`. Both JSON files are embedded in the provider.

- `dataset.json` follows [`../schemas/dataset.schema.json`](../schemas/dataset.schema.json): one entity, one report and the registered scenarios.
- `catalog.json` is the provider catalog. The scenario names in its `a.sim.scenario` input schema match `dataset.json`.

The `Fixture` dataset (the default) uses `contracts/fixtures/a-overview/catalog.json` instead.
