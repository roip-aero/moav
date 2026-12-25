# Health fixtures

Invented wire bodies that both SDKs parse, so their tolerance and their rejections stay equal.

- `health.json`, `provider.json` and `diagnostics.json`: the `GET /api/v1/system/health`, `/provider` and `/diagnostics` bodies.
- `health-changed.json`: the `HealthChanged` hub envelope. Tests replace `subscriptionId`.
- `invalid.json`: bodies both SDKs reject, each with the `kind` of read it belongs to.

Fields named `example*`, including the `exampleCache` component, stand for additions by a later gateway.
