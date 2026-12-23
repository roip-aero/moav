### H6. Compatibility permits mutation of immutable schema references

`src/Moav.Domain/Catalog/CatalogCompatibility.cs:17–42`

The compatibility check compares reports and signals but never compares schema definitions.

**Failure scenario:** A previous manifest defines a schema with an optional field. A candidate makes it mandatory while retaining the same schema ID and version. Both catalogs compile independently, and compilation with `previous` accepts the replacement. Historical reports now refer to an immutable schema identity with two different definitions.

This violates the immutable schema requirement in `docs/specification/contracts.md:5`.

**Minimal fix:** When both manifests contain definitions, compare intersecting `(schemaId, version)` keys structurally and reject changed definitions under existing keys. Require a new schema version.

### M2. Impossible fixed indices still pass catalog compilation

`src/Moav.Application/Catalog/SchemaPathChecker.cs:427–448`

The preceding-index check detects literal `false` and direct reference chains to `false`, but misses equivalent prohibitions expressed through supported combinators.

**Failure scenario:** A schema contains:

```json
{
  "type": "array",
  "prefixItems": [
    { "allOf": [false] },
    { "type": "integer" }
  ]
}
```

A signal targeting index `1` passes the new check. No schema-valid array can contain that element because index `0` is forbidden. The published signal will always be absent.

**Minimal fix:** Extend the bounded preceding-item impossibility check to supported conjunctions and `$ref` siblings. Add the example above to the T-23 negative fixtures.

### L1. Wildcard rejection also rejects valid local schema references

`src/Moav.Domain/Extraction/JsonPointer.cs:52` · `src/Moav.Application/Catalog/SchemaPathChecker.cs:54`

The wildcard restriction was added to the shared JSON Pointer parser, which also resolves schema references.

**Failure scenario:** A schema declares a literal `$defs` member named `*` and references it through `#/$defs/*`. This is a valid local JSON Pointer reference, but catalog preparation rejects it as unresolved.

**Minimal fix:** Apply the wildcard prohibition specifically to signal value and timestamp extraction paths. Preserve ordinary JSON Pointer semantics for schema references.

