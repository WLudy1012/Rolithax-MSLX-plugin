<script setup lang="ts">
import { computed, reactive, ref, watch } from 'vue';
import { ErrorCircleIcon, InfoCircleIcon } from 'tdesign-icons-vue-next';

import { prepareSchemaCommand, sendSchemaCommand } from '../../../api/schema';
import {
  extractCommandParams,
  getSchemaErrorInfo,
  toneButtonTheme,
  toneKind,
  trimCommandValue,
  validateCommandValue,
} from '../../../utils/schema';
import type { SchemaPrepareCommandResponse } from '../../../api/model/schema';

const props = withDefaults(
  defineProps<{
    visible: boolean;
    instanceId: number;
    instanceLabel?: string;
    actionId: string;
    label: string;
    description?: string | null;
    tone?: string | null;
    template: string;
    initialArguments?: Record<string, string>;
    expectedRevision: number | null;
    builtin?: boolean;
  }>(),
  {
    instanceLabel: '',
    description: null,
    tone: null,
    initialArguments: () => ({}),
    builtin: false,
  },
);

const emit = defineEmits<{
  (e: 'update:visible', value: boolean): void;
  (e: 'sent', payload: { command: string }): void;
  (e: 'refresh'): void;
}>();

const params = reactive<Record<string, string>>({});
const step = ref<'edit' | 'confirm'>('edit');
const prepared = ref<SchemaPrepareCommandResponse | null>(null);
const preparing = ref(false);
const sending = ref(false);
const error = ref('');
const conflict = ref(false);
let seq = 0;

const paramList = computed(() => extractCommandParams(props.template));
const argErrors = computed<Record<string, string>>(() => {
  const result: Record<string, string> = {};
  for (const param of paramList.value) {
    const message = validateCommandValue(params[param]);
    if (message) result[param] = message;
  }
  return result;
});
const hasErrors = computed(() => Object.keys(argErrors.value).length > 0);
const trimmedArgs = computed<Record<string, string>>(() => {
  const result: Record<string, string> = {};
  for (const param of paramList.value) result[param] = trimCommandValue(params[param]);
  return result;
});
const canPrepare = computed(() => !preparing.value && !sending.value && !hasErrors.value);
const sendTheme = computed<'primary' | 'danger' | 'warning' | 'success'>(() => {
  const kind = toneKind(props.tone);
  if (kind === 'danger') return 'danger';
  if (kind === 'warning') return 'warning';
  if (kind === 'success') return 'success';
  return 'primary';
});
const dialogHeader = computed(() => (step.value === 'confirm' ? '确认发送命令' : '填写命令参数'));

function textOf(value: unknown): string {
  if (typeof value === 'string') return value;
  if (typeof value === 'number' || typeof value === 'boolean') return String(value);
  return '';
}

function paramPlaceholder(param: string): string {
  return '{' + param + '}';
}

function initialize() {
  seq += 1;
  for (const key of Object.keys(params)) delete params[key];
  for (const param of paramList.value) {
    params[param] = String(props.initialArguments?.[param] ?? '');
  }
  step.value = 'edit';
  prepared.value = null;
  preparing.value = false;
  sending.value = false;
  error.value = '';
  conflict.value = false;
}

watch(
  () => props.visible,
  (visible) => {
    if (visible) initialize();
    else {
      seq += 1;
      preparing.value = false;
      sending.value = false;
    }
  },
  { immediate: true },
);

function setParam(param: string, value: unknown) {
  params[param] = textOf(value).slice(0, 128);
}

function stillCurrent(token: number, instanceId: number): boolean {
  return token === seq && props.visible && instanceId === props.instanceId;
}

async function runPrepare() {
  if (!canPrepare.value) return;
  const token = ++seq;
  const instanceId = props.instanceId;
  const revision = props.expectedRevision;
  preparing.value = true;
  error.value = '';
  conflict.value = false;
  try {
    const response = await prepareSchemaCommand(instanceId, {
      actionId: props.actionId,
      arguments: trimmedArgs.value,
      expectedRevision: revision,
    });
    if (!stillCurrent(token, instanceId)) return;
    prepared.value = response;
    step.value = 'confirm';
  } catch (e) {
    if (!stillCurrent(token, instanceId)) return;
    const info = getSchemaErrorInfo(e, '生成命令预览失败');
    error.value = info.message;
    conflict.value = info.conflict;
  } finally {
    if (token === seq) preparing.value = false;
  }
}

async function runSend() {
  const current = prepared.value;
  if (!current || sending.value || preparing.value || conflict.value) return;
  const token = ++seq;
  const instanceId = props.instanceId;
  const revision = props.expectedRevision;
  sending.value = true;
  error.value = '';
  conflict.value = false;
  try {
    const response = await sendSchemaCommand(instanceId, {
      actionId: props.actionId,
      arguments: trimmedArgs.value,
      expectedRevision: revision,
      confirmedCommand: current.command,
    });
    if (!stillCurrent(token, instanceId)) return;
    emit('sent', { command: response.command || current.command });
    emit('update:visible', false);
  } catch (e) {
    if (!stillCurrent(token, instanceId)) return;
    const info = getSchemaErrorInfo(e, '发送命令失败');
    error.value = info.message;
    conflict.value = info.conflict;
  } finally {
    if (token === seq) sending.value = false;
  }
}

function backToEdit() {
  if (sending.value || preparing.value) return;
  seq += 1;
  step.value = 'edit';
  prepared.value = null;
  error.value = '';
  conflict.value = false;
}

function close() {
  if (preparing.value || sending.value) return;
  emit('update:visible', false);
}

function onVisibleUpdate(value: boolean) {
  if (!value && (preparing.value || sending.value)) return;
  emit('update:visible', value);
}

function handleRefresh() {
  emit('refresh');
}
</script>

<template>
  <t-dialog
    :visible="visible"
    attach="body"
    width="min(580px, 92vw)"
    :header="dialogHeader"
    :footer="false"
    :close-on-overlay-click="!preparing && !sending"
    :close-on-esc-keydown="!preparing && !sending"
    :close-btn="!preparing && !sending"
    @update:visible="onVisibleUpdate"
  >
    <div class="schema-dialog-body flex flex-col gap-4">
      <div class="schema-dialog-title-row">
        <div class="min-w-0">
          <div class="schema-dialog-title">{{ label }}</div>
          <div v-if="description" class="schema-desc">{{ description }}</div>
        </div>
        <t-tag theme="primary" variant="light" size="small">控制台命令</t-tag>
      </div>

      <div class="schema-endpoint-row">
        <span class="schema-endpoint-key">实例</span>
        <span class="schema-endpoint-value">{{ instanceLabel || `#${instanceId}` }}</span>
        <span class="schema-endpoint-sep">·</span>
        <span class="schema-endpoint-key">操作 ID</span>
        <code class="schema-inline-code">{{ actionId }}</code>
      </div>

      <div v-if="conflict" class="schema-inline-alert schema-inline-alert--danger" role="alert">
        <error-circle-icon class="schema-alert-icon" />
        <div class="min-w-0 flex-1">
          <div class="font-bold">授权或插件版本已变化（409）</div>
          <div>{{ error || '当前确认已失效，请刷新面板后重新操作。' }}</div>
          <div class="mt-2">
            <t-button size="small" theme="primary" variant="outline" @click="handleRefresh">刷新面板</t-button>
          </div>
        </div>
      </div>
      <div v-else-if="error" class="schema-inline-alert schema-inline-alert--danger" role="alert">
        <error-circle-icon class="schema-alert-icon" />
        <span class="min-w-0">{{ error }}</span>
      </div>

      <template v-if="step === 'edit'">
        <div v-if="builtin" class="schema-inline-note">
          <info-circle-icon class="schema-alert-icon" />
          <span>内置 Paper 面板由服务端解析命令；点击“生成命令预览”后核对实际命令。</span>
        </div>
        <div v-else-if="!paramList.length" class="schema-inline-note">
          <info-circle-icon class="schema-alert-icon" />
          <span>此命令无需参数，点击“生成命令预览”继续。</span>
        </div>

        <div v-if="paramList.length" class="flex flex-col gap-3">
          <div v-for="param in paramList" :key="param" class="schema-field">
            <label class="schema-label" :for="`schema-cmd-param-${param}`">
              参数 <code class="schema-inline-code">{{ paramPlaceholder(param) }}</code>
            </label>
            <t-input
              :id="`schema-cmd-param-${param}`"
              :model-value="params[param] || ''"
              :placeholder="`请输入 ${param}（非空、≤128 字符、不含空白）`"
              :maxlength="128"
              :status="argErrors[param] ? 'error' : 'default'"
              :disabled="preparing"
              :aria-label="`参数 ${param}`"
              clearable
              @update:model-value="(value: any) => setParam(param, value)"
            />
            <div v-if="argErrors[param]" class="schema-field-error">参数 {{ param }} {{ argErrors[param] }}</div>
            <div v-else class="schema-desc">已从当前草稿或日志值预填，可在此修改；发送前会由服务端再次校验。</div>
          </div>
        </div>

        <div v-if="paramList.length" class="schema-command-template">
          <div class="schema-code-label">命令模板（只读）</div>
          <pre class="schema-code-block">{{ template }}</pre>
        </div>

        <div class="schema-dialog-actions">
          <t-button variant="outline" :disabled="preparing || sending" @click="close">取消</t-button>
          <t-button theme="primary" :loading="preparing" :disabled="!canPrepare" @click="runPrepare">
            生成命令预览
          </t-button>
        </div>
      </template>

      <template v-else-if="prepared">
        <div class="schema-inline-note schema-inline-note--warning">
          <error-circle-icon class="schema-alert-icon" />
          <span>请逐字核对即将发送到实例控制台的命令。确认发送后，服务端会再次校验授权与插件版本。</span>
        </div>
        <div class="schema-command-preview">
          <div class="schema-code-label">只读确认命令</div>
          <pre class="schema-code-block schema-code-block--preview" aria-label="待确认命令">{{ prepared.command }}</pre>
        </div>
        <div v-if="paramList.length" class="schema-arg-summary">
          <div v-for="param in paramList" :key="param" class="schema-arg-item">
            <span class="schema-arg-name">{{ param }}</span>
            <span class="schema-arg-value">{{ trimmedArgs[param] || '—' }}</span>
          </div>
        </div>
        <div class="schema-dialog-actions">
          <t-button variant="outline" :disabled="sending || preparing || conflict" @click="backToEdit">返回修改</t-button>
          <t-button :theme="sendTheme" :loading="sending" :disabled="sending || preparing || conflict" @click="runSend">
            确认发送命令
          </t-button>
        </div>
      </template>
    </div>
  </t-dialog>
</template>

<style scoped>
@unocss;

.schema-dialog-body {
  min-width: 0;
}

.schema-dialog-title-row {
  display: flex;
  align-items: flex-start;
  justify-content: space-between;
  gap: 12px;
  min-width: 0;
}

.schema-dialog-title {
  font-size: 15px;
  font-weight: 700;
  line-height: 1.45;
  color: var(--td-text-color-primary);
  overflow-wrap: anywhere;
}

.schema-endpoint-row {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 6px;
  padding: 8px 10px;
  border: 1px solid var(--td-component-border);
  border-radius: 10px;
  background: var(--td-bg-color-secondarycontainer);
  font-size: 12px;
  line-height: 1.5;
  color: var(--td-text-color-secondary);
}

.schema-endpoint-key {
  color: var(--td-text-color-placeholder);
}

.schema-endpoint-value {
  color: var(--td-text-color-primary);
  font-weight: 600;
}

.schema-endpoint-sep {
  color: var(--td-text-color-placeholder);
  margin: 0 2px;
}

.schema-inline-code {
  padding: 1px 6px;
  border-radius: 6px;
  background: var(--td-bg-color-container);
  border: 1px solid var(--td-component-border);
  font-family: ui-monospace, SFMono-Regular, Menlo, Consolas, 'Liberation Mono', monospace;
  font-size: 12px;
  color: var(--td-text-color-primary);
  overflow-wrap: anywhere;
}

.schema-inline-alert {
  display: flex;
  align-items: flex-start;
  gap: 8px;
  padding: 10px 12px;
  border-radius: 10px;
  border: 1px solid var(--td-component-border);
  font-size: 13px;
  line-height: 1.55;
  overflow-wrap: anywhere;
}

.schema-inline-alert--danger {
  color: var(--td-error-color);
  border-color: var(--td-error-color);
  background: var(--td-bg-color-secondarycontainer);
}

.schema-alert-icon {
  flex: none;
  margin-top: 2px;
  font-size: 16px;
  color: currentColor;
  opacity: 0.9;
}

.schema-inline-note {
  display: flex;
  align-items: flex-start;
  gap: 8px;
  padding: 10px 12px;
  border-radius: 10px;
  border: 1px dashed var(--td-component-border);
  background: var(--td-bg-color-secondarycontainer);
  font-size: 12px;
  line-height: 1.55;
  color: var(--td-text-color-secondary);
}

.schema-inline-note--warning {
  color: var(--td-warning-color);
  border-color: var(--td-warning-color);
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

.schema-field-error {
  font-size: 12px;
  line-height: 1.5;
  color: var(--td-error-color);
}

.schema-code-label {
  font-size: 12px;
  font-weight: 600;
  color: var(--td-text-color-secondary);
  margin-bottom: 6px;
}

.schema-code-block {
  margin: 0;
  padding: 10px 12px;
  border: 1px solid var(--td-component-border);
  border-radius: 10px;
  background: var(--td-bg-color-secondarycontainer);
  color: var(--td-text-color-primary);
  font-family: ui-monospace, SFMono-Regular, Menlo, Consolas, 'Liberation Mono', monospace;
  font-size: 12px;
  line-height: 1.6;
  white-space: pre-wrap;
  overflow-wrap: anywhere;
  max-height: 220px;
  overflow-y: auto;
}

.schema-code-block--preview {
  font-size: 13px;
  border-color: var(--color-primary, var(--td-brand-color));
  max-height: 200px;
}

.schema-arg-summary {
  display: flex;
  flex-direction: column;
  gap: 4px;
  padding: 8px 10px;
  border: 1px dashed var(--td-component-border);
  border-radius: 10px;
  min-width: 0;
}

.schema-arg-item {
  display: flex;
  align-items: baseline;
  gap: 10px;
  font-size: 12px;
  line-height: 1.55;
  min-width: 0;
}

.schema-arg-name {
  flex: none;
  min-width: 72px;
  color: var(--td-text-color-secondary);
  font-family: ui-monospace, SFMono-Regular, Menlo, Consolas, monospace;
  overflow-wrap: anywhere;
}

.schema-arg-value {
  min-width: 0;
  color: var(--td-text-color-primary);
  overflow-wrap: anywhere;
  word-break: break-word;
}

.schema-dialog-actions {
  display: flex;
  flex-wrap: wrap;
  justify-content: flex-end;
  gap: 8px;
  padding-top: 4px;
}

.schema-desc {
  margin: 0;
  font-size: 12px;
  line-height: 1.55;
  color: var(--td-text-color-secondary);
  overflow-wrap: anywhere;
}
</style>
