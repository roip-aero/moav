APPROVED

### Review Summary

Task T-22 successfully reverses the prior M1 architectural deferral of OpenAPI and generated TypeScript REST types:
1. **Gateway OpenAPI**: Configured ASP.NET Core OpenAPI (`Microsoft.AspNetCore.OpenApi`) with custom transformers (`WireSchema.cs`) to correctly represent wire serialization semantics (camelCase, 64-bit integers and decimals as strings, date-time, observation flags as arrays, and dynamic `value` and problem details schemas). Published at `/openapi/v1.json`.
2. **TypeScript SDK REST Types**: Replaced hand-written REST types in `packages/client/src/types.ts` with types generated from the OpenAPI document using `openapi-typescript` (`packages/client/src/generated/rest.ts`), while preserving runtime validation.
3. **Drift Check**: Added an npm script (`node scripts/openapi.mjs --check`) integrated into root `npm test` and client test suite to ensure the checked-in generated types do not drift from the gateway's OpenAPI specification.
4. **Configuration Wiring**: Wired `Provider:CatalogPath` from standard configuration (appsettings.json and command line) into `SyntheticUavAOptions`, with robust error handling and comprehensive gateway tests (`ConfigValidationTests.cs`).
5. **Testing & Verification**: Added robust OpenAPI schema and endpoint verification tests (`RestApiTests.cs`) and configuration validation tests.

Architecture context note: The previous deferral of OpenAPI REST contracts and generated TS types in `.agents/context/architecture.md` is now fulfilled and closed by task T-22.
