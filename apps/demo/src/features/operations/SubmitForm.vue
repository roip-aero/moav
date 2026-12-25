<script setup lang="ts">
import { computed } from 'vue';
import ErrorState from '../../components/ErrorState.vue';
import LoadingState from '../../components/LoadingState.vue';
import { useSessionStore } from '../../stores/session';
import { eligibleEntities, keyOf } from './model';
import StatusChip from './StatusChip.vue';
import { useOperationsStore } from './store';

const session = useSessionStore();
const store = useOperationsStore();

const operation = computed(() => store.selected);
const key = computed(() => (operation.value ? keyOf(operation.value) : ''));
const draft = computed(() => store.drafts[key.value]);
const schema = computed(() => store.schemas[key.value]);
const submission = computed(() => store.submissions[key.value]);
const problems = computed(() => (operation.value ? store.inspect(operation.value) : undefined));
const retry = computed(() => !!operation.value && store.isRetry(operation.value));
const entities = computed(() =>
  operation.value
    ? eligibleEntities(operation.value, session.catalog).map((e) => ({ title: e.displayName, value: e.id }))
    : [],
);

function submit(): void {
  if (operation.value) void store.submit(operation.value);
}
</script>

<template>
  <form v-if="operation && draft" data-testid="submit-form" novalidate @submit.prevent="submit">
    <h3 class="text-subtitle-1 mb-2">{{ operation.id }} v{{ operation.version }}</h3>

    <LoadingState v-if="!schema || schema.status === 'loading'" message="Loading the input schema…" />
    <ErrorState
      v-else-if="schema.status === 'failed'"
      :message="`Input schema unavailable: ${schema.error}`"
      @retry="store.loadSchema(operation)"
    />
    <template v-else>
      <v-alert v-if="!schema.validate" type="warning" variant="tonal" class="mb-3">
        This schema cannot be checked in the browser. The gateway validates the input.
      </v-alert>
      <v-select
        v-if="operation.target.requirement !== 'none'"
        v-model="draft.entityId"
        :items="entities"
        :label="`Target entity (${operation.target.requirement})`"
        :error-messages="problems?.target ?? []"
        :clearable="operation.target.requirement === 'optional'"
        data-testid="target-entity"
        @update:model-value="draft.entityId = $event ?? ''"
      />
      <v-text-field
        v-model="draft.timeout"
        :label="`timeoutMs (${operation.timeout.minimumMs}–${operation.timeout.maximumMs})`"
        :placeholder="`default ${operation.timeout.defaultMs}`"
        :error-messages="problems?.timeout ?? []"
        inputmode="numeric"
        persistent-placeholder
        data-testid="timeout"
      />
      <v-textarea
        :model-value="draft.text"
        label="Input (JSON)"
        class="moav-json"
        rows="6"
        auto-grow
        spellcheck="false"
        :error="!!problems?.syntax || !!problems?.violations.length"
        data-testid="input-editor"
        @update:model-value="store.edit(key, $event)"
      />
      <v-alert
        v-if="problems?.syntax || problems?.violations.length"
        type="error"
        variant="tonal"
        class="mb-3"
        data-testid="violations"
      >
        <p v-if="problems.syntax">Not valid JSON: {{ problems.syntax }}</p>
        <ul v-else aria-label="Schema violations">
          <li v-for="violation in problems.violations" :key="`${violation.path} ${violation.keyword}`">
            <code>{{ violation.path || '(root)' }}</code> violates <code>{{ violation.keyword }}</code>
          </li>
        </ul>
      </v-alert>
      <div class="d-flex flex-wrap ga-2">
        <v-btn
          type="submit"
          color="primary"
          :disabled="!problems?.prepared || !!store.submitting[key]"
          :loading="!!store.submitting[key]"
          data-testid="submit"
        >
          {{ retry ? 'Retry submission' : 'Submit' }}
        </v-btn>
        <v-btn variant="text" data-testid="reseed" @click="store.reseed(key)">Reset input</v-btn>
      </div>
    </template>

    <div v-if="submission" class="mt-3" role="status" data-testid="submission">
      <p v-if="submission.kind === 'accepted'">
        {{ submission.replayed ? 'Already accepted' : 'Accepted' }} (202) as request
        <code data-testid="accepted-id">{{ submission.requestId }}</code>. Acceptance is not completion.
      </p>
      <template v-else-if="submission.kind === 'rejected'">
        <StatusChip status="rejected" />
        <p>The gateway did not accept the request. {{ submission.message }}</p>
      </template>
      <v-alert v-else type="warning" variant="tonal" data-testid="unconfirmed">
        Unconfirmed: the request may or may not have been accepted. {{ submission.message }}
        {{
          retry
            ? 'Retrying uses the same idempotency key, so it cannot run twice.'
            : 'The input changed, so submitting now creates a new request.'
        }}
      </v-alert>
    </div>
  </form>
</template>

<style scoped>
.moav-json :deep(textarea) {
  font-family: monospace;
}
</style>
