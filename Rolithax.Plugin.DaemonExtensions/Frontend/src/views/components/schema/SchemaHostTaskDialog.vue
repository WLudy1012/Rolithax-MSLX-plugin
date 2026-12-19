<script setup lang="ts">
import { computed, ref, watch } from 'vue';
import { CheckCircleIcon, ErrorCircleIcon, InfoCircleIcon, TimeIcon } from 'tdesign-icons-vue-next';

import { runSchemaHostTask } from '../../../api/schema';
import type { SchemaHostTaskResult } from '../../../api/model/schema';
import { getSchemaErrorInfo, toneKind } from '../../../utils/schema';

const props = withDefaults(
  defineProps<{
    visible: boolean;
    instanceId: number;
    instanceLabel?: string;
    actionId: string;
    label: string;
    description?: string | null;
    tone?: string | null;
    taskId: string;
    expectedRevision: number | null;
  }>(),
  { instanceLabel: '', description: null, tone: null },
);

const emit = defineEmits<{
  (e: 'update:visible', value: boolean): void;
  (e: 'result', payload: SchemaHostTaskResult): void;
  (e: 'refresh'): void;
}>();

const phase = ref<'confirm' | 'running' | 'result'>('confirm');
const result = ref<SchemaHostTaskResult | null>(null);
const error = ref('');
const conflict = ref(false);
let seq = 0;

const busy = computed(() => phase.value === 'running');
const dialogHeader = computed(() => (phase.value === 'result' ? '宿主机任务结果' : '确认运行宿主机任务'));
const runTheme = computed<'primary' | 'danger' | 'warning' | 'success'>(() => {
  const kind = toneKind(props.tone);
  if (kind === 'danger') return 'danger';
  if (kind === 'warning') return 'warning';
  if (kind === 'success') return 'success';
  return 'primary';
});

const statusMeta = computed(() => {
  const status = result.value?.status || '';
  if (status === 'completed') return { label: '已完成', theme: 'success' as const };
  if (status === 'failed') return { label: '失败', theme: 'danger' as const };
  if (status === 'timedOut') return { label: '超时', theme: 'warning' as const };
  if (status === 'running') return { label: '运行中', theme: 'primary' as const };
  return { label: status || '已结束', theme: 'default' as const };
});

const exitCodeText = computed(() => {
  const value = result.value?.exitCode;
  return value == null ? '' : String(value);
});

function initialize() {
  seq += 1;
  phase.value = 'confirm';
  result.value = null;
  error.value = '';
  conflict.value = false;
}

watch(
  () => props.visible,
  (visible) => {
    if (visible) initialize();
    else seq += 1;
  },
  { immediate: true },
);

async function run() {
  if (phase.value === 'running' || conflict.value) return;
  const revision = props.expectedRevision;
  if (revision == null) {
    error.value = '面板版本尚未就绪，请刷新面板后重试。';
    return;
  }
  const token = ++seq;
  const instanceId = props.instanceId;
  phase.value = 'running';
  error.value = '';
  conflict.value = false;
  try {
    const response = await runSchemaHostTask(instanceId, {
      actionId: props.actionId,
      expectedRevision: revision,
      taskId: props.taskId,
    });
    if (token !== seq || !props.visible || instanceId !== props.instanceId) return;
    result.value = response;
    phase.value = 'result';
    emit('result', response);
  } catch (e) {
    if (token !== seq || !props.visible || instanceId !== props.instanceId) return;
    const info = getSchemaErrorInfo(e, '运行宿主机任务失败');
    error.value = info.message;
    conflict.value = info.conflict;
    phase.value = 'confirm';
  }
}

function retryFromResult() {
  if (busy.value) return;
  phase.value = 'confirm';
  result.value = null;
  error.value = '';
  conflict.value = false;
}

function close() {
  if (busy.value) return;
  emit('update:visible', false);
}

function onVisibleUpdate(value: boolean) {
  if (!value && busy.value) return;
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
    :close-on-overlay-click="!busy"
    :close-on-esc-keydown="!busy"
    :close-btn="!busy"
    @update:visible="onVisibleUpdate"
  >
    <div class="schema-dialog-body flex flex-col gap-4">
      <div class="schema-dialog-title-row">
        <div class="min-w-0">
          <div class="schema-dialog-title">{{ label }}</div>
          <div v-if="description" class="schema-desc">{{ description }}</div>
        </div>
        <t-tag theme="warning" variant="light" size="small">宿主机任务</t-tag>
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

      <!-- 确认 / 重试 -->
      <template v-if="phase !== 'result'">
        <div class="schema-inline-alert schema-inline-alert--warning" role="note">
          <error-circle-icon class="schema-alert-icon" />
          <div class="min-w-0">
            <div class="font-bold">宿主机任务将在 Daemon 宿主机上由 Worker 执行</div>
            <div>可能修改系统或实例状态。请确认任务 ID 与插件来源可信；运行前服务端会再次校验授权与插件版本。</div>
          </div>
        </div>

        <div class="schema-task-box">
          <div class="schema-task-row">
            <span class="schema-task-key">任务 ID</span>
            <code class="schema-inline-code">{{ taskId }}</code>
          </div>
          <div class="schema-task-row">
            <span class="schema-task-key">面板版本</span>
            <span class="schema-task-value">packageRevision {{ expectedRevision ?? '—' }}</span>
          </div>
          <div class="schema-task-row">
            <span class="schema-task-key">执行影响</span>
            <span class="schema-task-value">任务输出、退出码与摘要会显示在弹窗中，并回写面板快照（若插件支持）。</span>
          </div>
        </div>

        <div class="schema-dialog-actions">
          <t-button variant="outline" :disabled="busy" @click="close">取消</t-button>
          <t-button :theme="runTheme" :loading="busy" :disabled="busy || conflict" @click="run">
            {{ busy ? '正在运行…' : conflict ? '请先刷新面板' : '确认运行宿主机任务' }}
          </t-button>
        </div>
      </template>

      <!-- 结果 -->
      <template v-else-if="result">
        <div class="schema-result-head">
          <t-tag :theme="statusMeta.theme" variant="light" size="medium" class="schema-result-status">
            <template #icon>
              <check-circle-icon v-if="result.status === 'completed'" />
              <time-icon v-else-if="result.status === 'timedOut'" />
              <error-circle-icon v-else />
            </template>
            {{ statusMeta.label }}
          </t-tag>
          <span class="schema-result-task">任务 <code class="schema-inline-code">{{ taskId }}</code></span>
        </div>

        <div v-if="result.summary" class="schema-result-summary">{{ result.summary }}</div>

        <div class="schema-result-meta">
          <div class="schema-result-meta-item">
            <span class="schema-task-key">状态</span>
            <span class="schema-task-value">{{ result.status }}</span>
          </div>
          <div class="schema-result-meta-item">
            <span class="schema-task-key">退出码</span>
            <span class="schema-task-value">{{ exitCodeText || '—' }}</span>
          </div>
          <div class="schema-result-meta-item">
            <span class="schema-task-key">输出</span>
            <span class="schema-task-value">{{ result.truncated ? '已截断' : '完整' }}</span>
          </div>
        </div>

        <div class="schema-output-block">
          <div class="schema-code-label">任务输出</div>
          <pre class="schema-code-block schema-output-pre" aria-label="任务输出">{{ result.output || '（无输出）' }}</pre>
        </div>
        <div v-if="result.truncated" class="schema-inline-note schema-inline-note--warning">
          <info-circle-icon class="schema-alert-icon" />
          <span>输出过长已被服务端截断，当前仅展示前段内容。</span>
        </div>

        <div class="schema-dialog-actions">
          <t-button variant="outline" :disabled="busy" @click="retryFromResult">返回确认页</t-button>
          <t-button theme="primary" :disabled="busy" @click="close">完成</t-button>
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
  word-break: break-word;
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

.schema-inline-alert--warning {
  color: var(--td-warning-color);
  border-color: var(--td-warning-color);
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

.schema-task-box {
  display: flex;
  flex-direction: column;
  gap: 8px;
  padding: 10px 12px;
  border: 1px solid var(--td-component-border);
  border-radius: 10px;
  background: var(--td-bg-color-secondarycontainer);
  min-width: 0;
}

.schema-task-row {
  display: flex;
  align-items: baseline;
  gap: 10px;
  flex-wrap: wrap;
  font-size: 12px;
  line-height: 1.55;
  min-width: 0;
}

.schema-task-key {
  flex: none;
  min-width: 64px;
  color: var(--td-text-color-secondary);
}

.schema-task-value {
  min-width: 0;
  color: var(--td-text-color-primary);
  overflow-wrap: anywhere;
}

.schema-dialog-actions {
  display: flex;
  flex-wrap: wrap;
  justify-content: flex-end;
  gap: 8px;
  padding-top: 4px;
}

.schema-result-head {
  display: flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 10px;
  min-width: 0;
}

.schema-result-status {
  height: auto;
  padding: 4px 10px;
}

.schema-result-task {
  font-size: 12px;
  color: var(--td-text-color-secondary);
  overflow-wrap: anywhere;
}

.schema-result-summary {
  padding: 10px 12px;
  border-left: 3px solid var(--color-primary, var(--td-brand-color));
  border-radius: 0 10px 10px 0;
  background: var(--td-bg-color-secondarycontainer);
  font-size: 13px;
  line-height: 1.6;
  color: var(--td-text-color-primary);
  overflow-wrap: anywhere;
  white-space: pre-wrap;
}

.schema-result-meta {
  display: grid;
  grid-template-columns: repeat(3, minmax(0, 1fr));
  gap: 8px;
  min-width: 0;
}

.schema-result-meta-item {
  display: flex;
  flex-direction: column;
  gap: 2px;
  padding: 8px 10px;
  border: 1px solid var(--td-component-border);
  border-radius: 10px;
  background: var(--td-bg-color-secondarycontainer);
  font-size: 12px;
  min-width: 0;
}

.schema-result-meta-item .schema-task-key {
  min-width: 0;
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
}

.schema-output-pre {
  max-height: 280px;
  overflow: auto;
  white-space: pre;
  overflow-wrap: normal;
}

.schema-desc {
  margin: 0;
  font-size: 12px;
  line-height: 1.55;
  color: var(--td-text-color-secondary);
  overflow-wrap: anywhere;
}
</style>
