APPROVED

All acceptance criteria for task T-114 have been fully met:
- **Shared Fix (`SelectField.vue`)**: Replaced raw `v-select` instances across the demo with `SelectField.vue`, ensuring that both the Vuetify `v-field` (`role="combobox"`) and the inner input receive the correct accessible name (`aria-label` matching the visible label) for single, multiple, and autocompleted select fields without altering visual design or behavior.
- **Dev Demo Playwright Suite (`apps/demo/e2e/accessibility.spec.ts`)**: Added comprehensive control naming checks (`expectNamedControls` and `expectSelectsNamedByLabel`) covering every page/workspace at both viewports (375x812 and 1440x900).
- **Deployment Safety**: `deploy/**` files were left completely untouched.
- **Test Integrity**: All unit and Playwright tests pass successfully.
