# Moav

Moav is a communication gateway and SDK for engineering applications. The [live demo](apps/demo/README.md#live-demo-runbook) shows invented data from two synthetic UAV sources and one ground station in a Vue application built on the TypeScript SDK: live comparison, history, requests and recovery.

**Status** · M0 to M9 are implemented, but M9 is not fully met and V1 is not ready for release: the eight-hour endurance run failed one query latency target and was not repeated after the fix, and some release checks remain. The [M9 exit record](docs/implementation/evidence/m9/README.md) says what was verified and what was not, and the [roadmap](docs/implementation/roadmap.md) lists what remains. Nothing is published. See the [V1 specification](docs/specification/README.md) for the target scope and the [development guide](docs/development.md) to build.

All work here uses invented data. The production adapter and its validation belong exclusively in the approved internal environment.
