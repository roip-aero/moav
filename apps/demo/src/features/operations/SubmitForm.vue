<script setup lang="ts">
import { computed } from 'vue';
import ErrorState from '../../components/ErrorState.vue';
import LoadingState from '../../components/LoadingState.vue';
import SectionCard from '../../components/SectionCard.vue';
import SelectField from '../../components/SelectField.vue';
import { formatCount, formatDuration } from '../../format';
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
  <SectionCard v-if="operation && draft" title="New request" data-testid="submit-form">
    <template #status>
      <span class="moav-muted">{{ operation.id }}, version {{ operation.version }}</span>
    </template>
    <form class="form" novalidate @submit.prevent="submit">
      <dl class="moav-facts">
        <dt>Capabilities</dt>
        <dd data-testid="capabilities">{{ operation.capabilities.join(', ') || 'none' }}</dd>
        <dt>Target</dt>
        <dd data-testid="target-policy">
          {{ operation.target.requirement
          }}{{ operation.target.entityTypes.length ? ` (${operation.target.entityTypes.join(', ')})` : '' }}
        </dd>
        <dt>Timeout</dt>
        <dd data-testid="timeout-bounds">
          {{ formatDuration(operation.timeout.minimumMs) }} to {{ formatDuration(operation.timeout.maximumMs) }},
          default
          {{ formatDuration(operation.timeout.defaultMs) }}
        </dd>
        <dt>Cancellable</dt>
        <dd data-testid="cancellable">{{ operation.cancellable ? 'yes' : 'no' }}</dd>
        <dt>Progress</dt>
        <dd data-testid="progress-support">{{ operation.supportsProgress ? 'yes' : 'no' }}</dd>
      </dl>

      <div class="fields">
        <LoadingState v-if="!schema || schema.status === 'loading'" message="Loading the input schema…" />
        <ErrorState
          v-else-if="schema.status === 'failed'"
          :message="`Input schema unavailable: ${schema.error}`"
          @retry="store.loadSchema(operation)"
        />
        <template v-else>
          <v-alert v-if="!schema.validate" type="warning">
            This schema cannot be checked in the browser. The gateway validates the input.
          </v-alert>
          <SelectField
            v-if="operation.target.requirement !== 'none'"
            v-model="draft.entityId"
            :items="entities"
            :label="`Target entity (${operation.target.requirement})`"
            :error-messages="problems?.target ?? []"
            :clearable="operation.target.requirement === 'optional'"
            data-testid="target-entity"
            @update:model-value="draft.entityId = $event ?? ''"
          />
          <v-textarea
            :model-value="draft.text"
            label="Input (JSON)"
            class="json"
            rows="5"
            auto-grow
            max-rows="16"
            spellcheck="false"
            :error="!!problems?.syntax || !!problems?.violations.length"
            data-testid="input-editor"
            @update:model-value="store.edit(key, $event)"
          />
          <v-alert v-if="problems?.syntax || problems?.violations.length" type="error" data-testid="violations">
            <p v-if="problems.syntax" class="mb-0">Not valid JSON: {{ problems.syntax }}</p>
            <ul v-else class="violations" aria-label="Schema violations">
              <li v-for="violation in problems.violations" :key="`${violation.path} ${violation.keyword}`">
                <code>{{ violation.path || '(root)' }}</code> violates <code>{{ violation.keyword }}</code>
              </li>
            </ul>
          </v-alert>
          <v-text-field
            v-model="draft.timeout"
            :label="`Timeout in ms (${formatCount(operation.timeout.minimumMs)} to ${formatCount(operation.timeout.maximumMs)})`"
            :placeholder="`${operation.timeout.defaultMs} by default`"
            :error-messages="problems?.timeout ?? []"
            inputmode="numeric"
            persistent-placeholder
            data-testid="timeout"
          />
          <div class="d-flex flex-wrap ga-2">
            <v-btn
              type="submit"
              color="primary"
              variant="flat"
              :disabled="!problems?.prepared || !!store.submitting[key]"
              :loading="!!store.submitting[key]"
              data-testid="submit"
            >
              {{ retry ? 'Retry submission' : 'Submit request' }}
            </v-btn>
            <v-btn variant="text" data-testid="reseed" @click="store.reseed(key)">Reset input</v-btn>
          </div>
        </template>

        <div v-if="submission" role="status" data-testid="submission">
          <p v-if="submission.kind === 'accepted'" class="mb-0 moav-caption">
            {{ submission.replayed ? 'Already accepted' : 'Accepted' }} as request
            <code data-testid="accepted-id">{{ submission.requestId }}</code>. It is stored by the gateway; its result
            follows under Requests.
          </p>
          <template v-else-if="submission.kind === 'rejected'">
            <StatusChip status="rejected" />
            <p class="mt-2 mb-0">The gateway did not accept the request. {{ submission.message }}</p>
          </template>
          <v-alert v-else type="warning" data-testid="unconfirmed">
            Unconfirmed: the request may or may not have been accepted. {{ submission.message }}
            {{
              retry
                ? 'Retrying uses the same idempotency key, so it cannot run twice.'
                : 'The input changed, so submitting now creates a new request.'
            }}
          </v-alert>
        </div>
      </div>
    </form>
  </SectionCard>
</template>

<style scoped>
.form {
  display: grid;
  gap: var(--moav-space-md) var(--moav-space-lg);
  align-items: start;
}

.fields {
  display: grid;
  gap: 0.75rem;
  min-width: 0;
  padding-top: var(--moav-space-xs);
}

.fields code {
  overflow-wrap: anywhere;
}

.violations {
  margin: 0;
  padding: 0;
  list-style: none;
}

.json :deep(textarea) {
  font-family: var(--moav-font-code);
  font-size: var(--moav-text-caption);
}

@media (min-width: 768px) {
  .form {
    grid-template-columns: 17rem minmax(0, 1fr);
  }
}
</style>
