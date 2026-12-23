# SDK wire subset

Each values.json entry lists raw JSON tokens to splice into a present observation after discovering its logical type. Keep the tokens as text so integer spelling and float overflow reach both REST parsers intact. The enum declares blue and green.

Coverage includes JSON type, enum membership, numeric ranges, invariant decimal syntax (no scale cap), timestamp precision and presence. Objects and arrays are checked for outer kind and content preservation. The gateway owns nested report schema validation and extraction. Full operation schemas and package conformance are outside this suite.

In quality.json, arrivals correspond to admissions in ../quality/timeline.json. Snapshots correspond to every step including clock-only evaluations. Each latest or lastValid number selects a one-based arrival, and null means the observation is omitted. This keeps late and duplicate observations separate from the current state. structured.json adds provider-scoped siblings and the remaining quality cases.
