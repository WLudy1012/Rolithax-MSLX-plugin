<script setup lang="ts">
import { computed, inject, ref } from 'vue';
import { ChevronDownIcon } from 'tdesign-icons-vue-next';

import type { SchemaNode as SchemaNodeModel } from '../../../api/model/schema';
import {
  formatProgressNumber,
  parseProgressValue,
  resolveDisplayValue,
  splitListLines,
  toneButtonTheme,
  toneKind,
  toneTagTheme,
} from '../../../utils/schema';
import SchemaAsset from './SchemaAsset.vue';
import { SCHEMA_PANEL_CONTEXT } from './panelContext';

const props = withDefaults(defineProps<{ node: SchemaNodeModel; depth?: number }>(), { depth: 0 });
const ctx = inject(SCHEMA_PANEL_CONTEXT)!;

const fieldName = computed(() => props.node.field || '');
const valueInfo = computed(() => resolveDisplayValue(props.node, ctx.values, ctx.evidence));
const display = computed(() => valueInfo.value.display);
const hasValue = computed(() => valueInfo.value.value !== null);
const lines = computed(() => splitListLines(valueInfo.value.value));
const progress = computed(() => parseProgressValue(valueInfo.value.value));
const progressText = computed(() => {
  if (progress.value == null) return display.value;
  return `${formatProgressNumber(progress.value)}${props.node.unit || '%'}`;
});
const toneClass = computed(() => `schema-tone--${toneKind(props.node.tone)}`);
const inputDisabled = computed(() => !ctx.editable);
const expanded = ref(false);

const tabNodes = computed(() => (props.node.children || []).filter((child) => child.kind === 'tab'));
const activeTab = ref('');
const activeTabNode = computed(() => {
  const tabs = tabNodes.value;
  if (!tabs.length) return null;
  return tabs.find((tab) => tab.id === activeTab.value) || tabs[0];
});

const button = computed(() => (props.node.kind === 'button' ? ctx.buttonState(props.node) : null));
const buttonTheme = computed(() => toneButtonTheme(props.node.tone));
const buttonHint = computed(() => {
  const state = button.value;
  if (!state) return '';
  if (state.disabled) return state.reason;
  return props.node.description?.trim() || '';
});
const isBusyButton = computed(() => !!props.node.action && ctx.busyActionId === props.node.action);
const childKinds = computed(() => (props.node.children || []).map((child) => child.kind));
const isMetricRow = computed(() => childKinds.value.length > 0 && childKinds.value.every((kind) => kind === 'metric'));
const isButtonRow = computed(() => childKinds.value.length > 0 && childKinds.value.every((kind) => kind === 'button'));

const fieldValue = computed(() => {
  const field = fieldName.value;
  const draftValue = ctx.draft[field];
  return draftValue !== undefined ? draftValue : '';
});

const toggleValue = computed(() => {
  const field = fieldName.value;
  const draftValue = ctx.draft[field];
  const raw = draftValue !== undefined ? draftValue : ctx.values[field];
  return raw === 'true';
});

const selectOptions = computed(() =>
  (props.node.children || [])
    .filter((child) => child.kind === 'option')
    .map((child) => ({ label: child.label || child.value || '', value: child.value || '' })),
);

const selectValue = computed(() => {
  const field = fieldName.value;
  const draftValue = ctx.draft[field];
  const raw = draftValue !== undefined ? draftValue : ctx.values[field];
  return selectOptions.value.some((option) => option.value === raw) ? raw : '';
});

function textOf(value: unknown): string {
  if (typeof value === 'string') return value;
  if (typeof value === 'number' || typeof value === 'boolean') return String(value);
  return '';
}

function onFieldInput(value: unknown) {
  const field = fieldName.value;
  if (!field) return;
  ctx.setDraft(field, textOf(value).slice(0, 128));
}

function onToggle(value: unknown) {
  const field = fieldName.value;
  if (!field) return;
  ctx.setDraft(field, value ? 'true' : 'false');
}

function onSelect(value: unknown) {
  const field = fieldName.value;
  if (!field) return;
  ctx.setDraft(field, textOf(value));
}

function onButtonClick() {
  const state = button.value;
  if (!state || state.disabled) return;
  ctx.invokeButton(props.node);
}
</script>

<template>
  <!-- section -->
  <section
    v-if="node.kind === 'section'"
    class="schema-section"
    :class="{ 'schema-section--top': depth === 0, 'schema-section--nested': depth > 0 }"
  >
    <div class="schema-section-head">
      <span
        class="schema-capsule"
        :class="depth === 0 ? 'schema-capsule--glow' : 'schema-capsule--flat'"
        aria-hidden="true"
      ></span>
      <h3 class="schema-section-title" :class="{ 'schema-section-title--nested': depth > 0 }">{{ node.label }}</h3>
    </div>
    <p v-if="node.description" class="schema-desc schema-section-desc">{{ node.description }}</p>
    <div v-if="node.children?.length" class="schema-section-body">
      <SchemaNode v-for="child in node.children" :key="child.id" :node="child" :depth="depth + 1" />
    </div>
  </section>

  <!-- tab（仅由 tabs 渲染） -->
  <div v-else-if="node.kind === 'tab'" class="schema-tab-body">
    <p v-if="node.description" class="schema-desc">{{ node.description }}</p>
    <SchemaNode v-for="child in node.children || []" :key="child.id" :node="child" :depth="depth + 1" />
  </div>

  <!-- row -->
  <div
    v-else-if="node.kind === 'row'"
    class="schema-row"
    :class="{ 'schema-row--metrics': isMetricRow, 'schema-row--buttons': isButtonRow }"
  >
    <SchemaNode v-for="child in node.children || []" :key="child.id" :node="child" :depth="depth + 1" />
  </div>

  <!-- tabs -->
  <div v-else-if="node.kind === 'tabs'" class="schema-tabs">
    <p v-if="node.description" class="schema-desc">{{ node.description }}</p>
    <div v-if="tabNodes.length" class="schema-tabs-scroll overflow-x-auto">
      <t-radio-group v-model="activeTab" variant="default-filled" size="small">
        <t-radio-button v-for="tab in tabNodes" :key="tab.id" :value="tab.id">{{ tab.label }}</t-radio-button>
      </t-radio-group>
    </div>
    <SchemaNode v-if="activeTabNode" :node="activeTabNode" :depth="depth + 1" />
  </div>

  <!-- expander -->
  <div v-else-if="node.kind === 'expander'" class="schema-expander">
    <button
      type="button"
      class="schema-expander-head"
      :aria-expanded="expanded"
      :aria-controls="`schema-expander-${node.id}`"
      @click="expanded = !expanded"
    >
      <span class="schema-expander-heading">
        <span class="schema-expander-title">{{ node.label }}</span>
        <span v-if="node.description" class="schema-desc schema-expander-desc">{{ node.description }}</span>
      </span>
      <ChevronDownIcon class="schema-chevron" :class="{ 'schema-chevron--open': expanded }" />
    </button>
    <div v-show="expanded" :id="`schema-expander-${node.id}`" class="schema-expander-body">
      <SchemaNode v-for="child in node.children || []" :key="child.id" :node="child" :depth="depth + 1" />
    </div>
  </div>

  <!-- field -->
  <div v-else-if="node.kind === 'field'" class="schema-field">
    <label class="schema-label" :for="`schema-input-${node.id}`">{{ node.label }}</label>
    <t-input
      :id="`schema-input-${node.id}`"
      :model-value="fieldValue"
      :placeholder="node.placeholder || '请输入'"
      :maxlength="128"
      :disabled="inputDisabled"
      :aria-label="node.label"
      clearable
      @update:model-value="onFieldInput"
    />
    <div v-if="node.description" class="schema-desc">{{ node.description }}</div>
    <div v-else class="schema-desc">最多 128 个字符</div>
  </div>

  <!-- toggle -->
  <div v-else-if="node.kind === 'toggle'" class="schema-toggle-row">
    <div class="schema-toggle-text">
      <div class="schema-label schema-label--inline">{{ node.label }}</div>
      <div v-if="node.description" class="schema-desc">{{ node.description }}</div>
    </div>
    <t-switch
      :model-value="toggleValue"
      :disabled="inputDisabled"
      :aria-label="node.label"
      @update:model-value="onToggle"
    />
  </div>

  <!-- select -->
  <div v-else-if="node.kind === 'select'" class="schema-field">
    <span class="schema-label">{{ node.label }}</span>
    <t-select
      :model-value="selectValue"
      :options="selectOptions"
      :placeholder="node.placeholder || '请选择'"
      :disabled="inputDisabled"
      :aria-label="node.label"
      @update:model-value="onSelect"
    />
    <div v-if="node.description" class="schema-desc">{{ node.description }}</div>
  </div>

  <!-- button -->
  <div v-else-if="node.kind === 'button'" class="schema-button-wrap">
    <t-button
      block
      class="schema-action-button"
      :theme="buttonTheme"
      variant="base"
      :loading="isBusyButton"
      :disabled="!button || button.disabled"
      @click="onButtonClick"
    >
      {{ node.label }}
    </t-button>
    <div v-if="buttonHint" class="schema-desc" :class="{ 'schema-desc--warn': button?.disabled }">{{ buttonHint }}</div>
  </div>

  <!-- metric -->
  <div v-else-if="node.kind === 'metric'" class="schema-metric" :class="toneClass">
    <div class="schema-metric-label">{{ node.label }}</div>
    <div class="schema-metric-value-row">
      <span class="schema-metric-value" :class="{ 'schema-metric-value--empty': !hasValue }">{{ display }}</span>
      <span v-if="hasValue && node.unit" class="schema-metric-unit">{{ node.unit }}</span>
    </div>
    <div v-if="node.description" class="schema-desc">{{ node.description }}</div>
  </div>

  <!-- progress -->
  <div v-else-if="node.kind === 'progress'" class="schema-progress" :class="toneClass">
    <div class="schema-progress-head">
      <span class="schema-label schema-label--inline">{{ node.label }}</span>
      <span class="schema-progress-value" :class="{ 'schema-empty-value': progress == null }">{{ progressText }}</span>
    </div>
    <div
      v-if="progress != null"
      class="schema-progress-track"
      role="progressbar"
      :aria-label="node.label"
      aria-valuemin="0"
      aria-valuemax="100"
      :aria-valuenow="progress"
    >
      <div class="schema-progress-fill" :style="{ width: `${progress}%` }"></div>
    </div>
    <div v-else class="schema-progress-track schema-progress-track--empty" aria-hidden="true"></div>
    <div v-if="node.description" class="schema-desc">{{ node.description }}</div>
  </div>

  <!-- badge / status -->
  <div v-else-if="node.kind === 'badge' || node.kind === 'status'" class="schema-status-row">
    <div class="schema-status-text">
      <div class="schema-status-label">{{ node.label }}</div>
      <div v-if="node.description" class="schema-desc">{{ node.description }}</div>
    </div>
    <t-tag
      class="schema-status-tag"
      :theme="hasValue ? toneTagTheme(node.tone) : 'default'"
      variant="light"
      size="medium"
    >
      {{ display }}
    </t-tag>
  </div>

  <!-- list -->
  <div v-else-if="node.kind === 'list'" class="schema-list">
    <div class="schema-status-label">{{ node.label }}</div>
    <div v-if="node.description" class="schema-desc">{{ node.description }}</div>
    <ul v-if="lines.length" class="schema-list-items" :class="{ 'schema-list-items--long': lines.length > 6 }">
      <li v-for="(line, index) in lines" :key="index" class="schema-list-item">
        <span class="schema-list-dot" aria-hidden="true"></span>
        <span class="schema-list-text">{{ line }}</span>
      </li>
    </ul>
    <div v-else class="schema-empty-value">{{ display }}</div>
  </div>

  <!-- text -->
  <div v-else-if="node.kind === 'text'" class="schema-text" :class="{ 'schema-text--field': !!node.field }">
    <template v-if="node.field">
      <div class="schema-text-grid">
        <span class="schema-text-label">{{ node.label }}</span>
        <span class="schema-text-value" :class="{ 'schema-empty-value': !hasValue }">
          {{ display }}<template v-if="hasValue && node.unit"> {{ node.unit }}</template>
        </span>
      </div>
      <div v-if="node.description" class="schema-desc">{{ node.description }}</div>
    </template>
    <template v-else>
      <p class="schema-text-label schema-text-label--static">{{ node.label }}</p>
      <p v-if="node.description" class="schema-desc">{{ node.description }}</p>
    </template>
  </div>

  <!-- divider -->
  <hr v-else-if="node.kind === 'divider'" class="schema-divider" />

  <!-- image / video -->
  <SchemaAsset
    v-else-if="node.kind === 'image' || node.kind === 'video'"
    :node="node"
    :digest="ctx.digest"
  />

  <!-- option：由 select 渲染 -->
  <span v-else-if="node.kind === 'option'" class="hidden" aria-hidden="true"></span>

  <div v-else class="schema-unknown">不支持的控件：{{ node.kind }}（{{ node.label }}）</div>
</template>

<style scoped>
@unocss;

.schema-section {
  display: flex;
  flex-direction: column;
  gap: 12px;
  min-width: 0;
}

.schema-section--top {
  padding: 16px;
  border: 1px solid var(--td-component-border);
  border-radius: 16px;
  background: var(--td-bg-color-secondarycontainer);
}

.schema-section--nested {
  gap: 10px;
  padding: 0;
  border: 0;
  background: transparent;
}

.schema-section-head {
  display: flex;
  align-items: center;
  gap: 10px;
  min-width: 0;
}

.schema-capsule {
  display: inline-block;
  flex: none;
  border-radius: 999px;
  background: var(--color-primary, var(--td-brand-color));
  opacity: 0.9;
}

.schema-capsule--glow {
  width: 6px;
  height: 20px;
  box-shadow: 0 0 8px var(--color-primary-light);
}

.schema-capsule--flat {
  width: 4px;
  height: 16px;
}

.schema-section-title {
  margin: 0;
  font-size: 16px;
  font-weight: 700;
  line-height: 1.35;
  color: var(--td-text-color-primary);
  min-width: 0;
  overflow-wrap: anywhere;
}

.schema-section-title--nested {
  font-size: 14px;
}

.schema-section-desc {
  margin: -4px 0 0;
}

.schema-section-body,
.schema-tab-body {
  display: flex;
  flex-direction: column;
  gap: 14px;
  min-width: 0;
}

.schema-row {
  display: grid;
  grid-template-columns: repeat(auto-fit, minmax(min(100%, 180px), 1fr));
  gap: 12px;
  align-items: start;
  min-width: 0;
}

.schema-row--metrics {
  grid-template-columns: repeat(auto-fit, minmax(min(100%, 130px), 1fr));
  align-items: stretch;
}

.schema-row--buttons {
  grid-template-columns: repeat(auto-fit, minmax(min(100%, 200px), 1fr));
  align-items: start;
}

.schema-tabs {
  display: flex;
  flex-direction: column;
  gap: 12px;
  min-width: 0;
}

.schema-tabs-scroll {
  max-width: 100%;
  padding-bottom: 2px;
}

.schema-expander {
  border: 1px solid var(--td-component-border);
  border-radius: 12px;
  background: var(--td-bg-color-secondarycontainer);
  min-width: 0;
  overflow: hidden;
}

.schema-expander-head {
  width: 100%;
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 12px;
  padding: 11px 13px;
  border: 0;
  background: transparent;
  color: var(--td-text-color-primary);
  font: inherit;
  text-align: left;
  cursor: pointer;
  min-height: 44px;
}

.schema-expander-head:hover {
  background: var(--td-bg-color-container);
}

.schema-expander-head:focus-visible {
  outline: 2px solid var(--color-primary, var(--td-brand-color));
  outline-offset: -2px;
}

.schema-expander-heading {
  display: flex;
  flex-direction: column;
  gap: 2px;
  min-width: 0;
}

.schema-expander-title {
  font-size: 14px;
  font-weight: 600;
  line-height: 1.4;
  overflow-wrap: anywhere;
}

.schema-expander-desc {
  margin: 0;
}

.schema-chevron {
  flex: none;
  font-size: 18px;
  color: var(--td-text-color-secondary);
  transition: transform 0.2s ease;
}

.schema-chevron--open {
  transform: rotate(180deg);
}

.schema-expander-body {
  display: flex;
  flex-direction: column;
  gap: 14px;
  padding: 4px 13px 14px;
  border-top: 1px dashed var(--td-component-border);
  padding-top: 12px;
  min-width: 0;
}

.schema-field {
  display: flex;
  flex-direction: column;
  gap: 6px;
  min-width: 0;
}

.schema-label {
  font-size: 13px;
  font-weight: 600;
  line-height: 1.45;
  color: var(--td-text-color-primary);
  overflow-wrap: anywhere;
}

.schema-label--inline {
  margin: 0;
}

.schema-toggle-row {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 14px;
  min-height: 44px;
  padding: 2px 0;
}

.schema-toggle-text {
  display: flex;
  flex-direction: column;
  gap: 2px;
  min-width: 0;
}

.schema-button-wrap {
  display: flex;
  flex-direction: column;
  gap: 6px;
  min-width: 0;
}

.schema-action-button {
  min-height: 40px;
  height: auto;
  padding-top: 6px;
  padding-bottom: 6px;
  white-space: normal;
  line-height: 1.4;
}

.schema-metric {
  display: flex;
  flex-direction: column;
  gap: 4px;
  padding: 12px 14px;
  border: 1px solid var(--td-component-border);
  border-radius: 12px;
  background: var(--td-bg-color-container);
  min-width: 0;
}

.schema-metric-label {
  font-size: 12px;
  line-height: 1.45;
  color: var(--td-text-color-secondary);
  overflow-wrap: anywhere;
}

.schema-metric-value-row {
  display: flex;
  align-items: baseline;
  flex-wrap: wrap;
  gap: 5px;
  min-width: 0;
}

.schema-metric-value {
  font-size: 26px;
  font-weight: 700;
  line-height: 1.2;
  color: var(--schema-tone-color);
  overflow-wrap: anywhere;
  min-width: 0;
}

.schema-metric-value--empty {
  font-size: 14px;
  font-weight: 500;
  color: var(--td-text-color-secondary);
}

.schema-metric-unit {
  font-size: 13px;
  color: var(--td-text-color-secondary);
}

.schema-progress {
  display: flex;
  flex-direction: column;
  gap: 8px;
  min-width: 0;
}

.schema-progress-head {
  display: flex;
  align-items: baseline;
  justify-content: space-between;
  gap: 12px;
  min-width: 0;
}

.schema-progress-value {
  font-size: 13px;
  font-weight: 700;
  color: var(--schema-tone-color);
  white-space: nowrap;
}

.schema-progress-track {
  width: 100%;
  height: 8px;
  border-radius: 999px;
  background: var(--td-bg-color-secondarycontainer);
  overflow: hidden;
}

.schema-progress-track--empty {
  opacity: 0.55;
}

.schema-progress-fill {
  height: 100%;
  border-radius: 999px;
  background: var(--schema-tone-color);
  transition: width 0.3s ease;
}

.schema-status-row {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 12px;
  min-width: 0;
}

.schema-status-text {
  display: flex;
  flex-direction: column;
  gap: 2px;
  min-width: 0;
  flex: 1;
}

.schema-status-label {
  font-size: 13px;
  font-weight: 600;
  line-height: 1.45;
  color: var(--td-text-color-primary);
  overflow-wrap: anywhere;
}

.schema-status-tag {
  max-width: 60%;
  height: auto;
  min-height: 26px;
  padding: 4px 10px;
  white-space: normal;
  line-height: 1.4;
  overflow-wrap: anywhere;
  word-break: break-word;
  text-align: left;
}

.schema-status-tag :deep(.t-tag__text) {
  white-space: normal;
  overflow-wrap: anywhere;
  word-break: break-word;
}

.schema-list {
  display: flex;
  flex-direction: column;
  gap: 6px;
  min-width: 0;
}

.schema-list-items {
  list-style: none;
  margin: 4px 0 0;
  padding: 0;
  display: flex;
  flex-direction: column;
  gap: 2px;
  min-width: 0;
}

.schema-list-items--long {
  max-height: 280px;
  overflow-y: auto;
  padding-right: 4px;
}

.schema-list-item {
  display: flex;
  align-items: flex-start;
  gap: 8px;
  padding: 7px 0;
  border-bottom: 1px solid var(--td-component-border);
  min-width: 0;
}

.schema-list-item:last-child {
  border-bottom: 0;
}

.schema-list-dot {
  flex: none;
  width: 5px;
  height: 5px;
  margin-top: 8px;
  border-radius: 999px;
  background: var(--color-primary, var(--td-brand-color));
  opacity: 0.8;
}

.schema-list-text {
  min-width: 0;
  font-size: 13px;
  line-height: 1.55;
  color: var(--td-text-color-primary);
  overflow-wrap: anywhere;
  white-space: pre-wrap;
}

.schema-text {
  display: flex;
  flex-direction: column;
  gap: 4px;
  min-width: 0;
}

.schema-text-grid {
  display: grid;
  grid-template-columns: minmax(0, 1fr);
  gap: 4px;
  min-width: 0;
}

@media (min-width: 640px) {
  .schema-text-grid {
    grid-template-columns: minmax(0, 1fr) minmax(0, 1.2fr);
    gap: 14px;
    align-items: baseline;
  }
}

.schema-text-label {
  font-size: 13px;
  font-weight: 600;
  line-height: 1.5;
  color: var(--td-text-color-primary);
  overflow-wrap: anywhere;
}

.schema-text-label--static {
  margin: 0;
  font-weight: 500;
}

.schema-text-value {
  font-size: 14px;
  line-height: 1.55;
  color: var(--td-text-color-primary);
  overflow-wrap: anywhere;
  white-space: pre-wrap;
  min-width: 0;
}

.schema-empty-value {
  font-size: 13px;
  line-height: 1.5;
  color: var(--td-text-color-placeholder);
}

.schema-divider {
  width: 100%;
  height: 1px;
  margin: 2px 0;
  border: 0;
  background: var(--td-component-border);
}

.schema-desc {
  margin: 0;
  font-size: 12px;
  line-height: 1.55;
  color: var(--td-text-color-secondary);
  overflow-wrap: anywhere;
  white-space: pre-wrap;
}

.schema-desc--warn {
  color: var(--td-warning-color);
}

.schema-unknown {
  padding: 10px 12px;
  border: 1px dashed var(--td-component-border);
  border-radius: 10px;
  font-size: 12px;
  color: var(--td-text-color-secondary);
}

.schema-tone--primary {
  --schema-tone-color: var(--color-primary, var(--td-brand-color));
}

.schema-tone--success {
  --schema-tone-color: var(--td-success-color);
}

.schema-tone--warning {
  --schema-tone-color: var(--td-warning-color);
}

.schema-tone--danger {
  --schema-tone-color: var(--td-error-color);
}

.schema-tone--neutral {
  --schema-tone-color: var(--td-text-color-secondary);
}
</style>
