<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, provide, reactive, ref, watch } from 'vue';
import { MessagePlugin } from 'tdesign-vue-next';
import {
  ChevronDownIcon,
  ErrorCircleIcon,
  InfoCircleIcon,
  LinkUnlinkIcon,
  RefreshIcon,
  RollbackIcon,
  ServerIcon,
  ViewListIcon,
} from 'tdesign-icons-vue-next';

import {
  getSchemaInstances,
  getSchemaInstalled,
  getSchemaPanel,
  prepareSchemaAction,
  resetSchemaPanel,
  unbindSchemaPlugin,
} from '../../../api/schema';
import type {
  SchemaActionDescriptor,
  SchemaCapabilities,
  SchemaInstalledPlugin,
  SchemaInstance,
  SchemaNode,
  SchemaPanelResponse,
  SchemaSnapshot,
} from '../../../api/model/schema';
import {
  checkKindLabel,
  collectEvidenceLabels,
  describeCheckStatus,
  formatClock,
  getSchemaErrorInfo,
  isRecord,
  resolveButtonState,
  shortDigest,
  summarizeChecks,
} from '../../../utils/schema';
import type { SchemaButtonResolution } from '../../../utils/schema';
import SchemaBindWizard from './SchemaBindWizard.vue';
import SchemaCommandDialog from './SchemaCommandDialog.vue';
import SchemaFileDialog from './SchemaFileDialog.vue';
import SchemaHostTaskDialog from './SchemaHostTaskDialog.vue';
import SchemaNodeView from './SchemaNode.vue';
import { SCHEMA_PANEL_CONTEXT, type SchemaPanelContext } from './panelContext';

const props = withDefaults(
  defineProps<{
    capabilities?: SchemaCapabilities | null;
    capabilitiesLoading?: boolean;
    capabilitiesError?: string;
  }>(),
  { capabilities: null, capabilitiesLoading: false, capabilitiesError: '' },
);

const emit = defineEmits<{ (e: 'open-center'): void }>();

const STORAGE_KEY = 'rolithax-schema:selected-instance';
const POLL_INTERVAL_MS = 1000;
const POLL_ERROR_BACKOFF_MAX_MS = 5000;

type PanelFetchMode = 'initial' | 'switch' | 'poll' | 'manual';

const instances = ref<SchemaInstance[]>([]);
const instancesLoading = ref(true);
const instancesError = ref('');
const selectedInstanceId = ref<number | null>(null);

const panel = ref<SchemaPanelResponse | null>(null);
const panelLoading = ref(false);
const panelError = ref('');
const pollError = ref('');
const lastUpdatedAt = ref<number | null>(null);
const refreshing = ref(false);

const installed = ref<SchemaInstalledPlugin[]>([]);
const installedLoading = ref(false);
const installedError = ref('');
const wizardBinding = ref(false);

const busyActionId = ref('');
const showEvidence = ref(false);
const showRunInfo = ref(false);

const resetDialogVisible = ref(false);
const resetLoading = ref(false);
const resetDialogError = ref('');
const unbindDialogVisible = ref(false);
const unbindLoading = ref(false);
const unbindDialogError = ref('');

const commandDialog = reactive({
  visible: false,
  actionId: '',
  label: '',
  description: '' as string | null,
  tone: '' as string | null,
  template: '',
  initialArguments: {} as Record<string, string>,
  expectedRevision: null as number | null,
  builtin: false,
});
const hostDialog = reactive({
  visible: false,
  actionId: '',
  label: '',
  description: '' as string | null,
  tone: '' as string | null,
  taskId: '',
  expectedRevision: null as number | null,
});
const fileDialog = reactive({
  visible: false,
  actionId: '',
  label: '',
  description: '' as string | null,
  tone: '' as string | null,
  operation: 'list',
  root: '',
  initialPath: '',
  expectedRevision: null as number | null,
});

let disposed = false;
let generation = 0;
let panelBusy = false;
let pendingJob: { id: number; mode: PanelFetchMode } | null = null;
let pollTimer: ReturnType<typeof setTimeout> | null = null;
let pollFailures = 0;

const selectedInstance = computed(() => instances.value.find((item) => item.id === selectedInstanceId.value) || null);
const instanceOptions = computed(() =>
  instances.value.map((item) => ({
    label: `${item.name || `实例 #${item.id}`} · #${item.id}${item.running ? ' · 运行中' : ''}`,
    value: item.id,
  })),
);
const instanceLabel = computed(() => {
  const current = selectedInstance.value;
  if (!current) return selectedInstanceId.value == null ? '' : `#${selectedInstanceId.value}`;
  return `${current.name || '实例'} · #${current.id}${current.running ? ' · 运行中' : ''}`;
});

const bound = computed(() => panel.value?.bound || null);
const snapshot = computed(() => panel.value?.snapshot || null);
const stale = computed(() => snapshot.value?.stale === true);
const pageRuntimeAvailable = computed(() => props.capabilities?.schemaRuntime !== false);
const panelRuntimeUnavailable = computed(() => panel.value?.runtime?.available === false);
const runtimeAvailable = computed(() => pageRuntimeAvailable.value && !panelRuntimeUnavailable.value);
const runtimeUnavailableMessage = computed(
  () => props.capabilities?.message || panel.value?.runtime?.message || '服务端未提供可用的 Schema 原生运行时，控制台面板相关接口暂不可用。',
);
const canInteract = computed(
  () =>
    runtimeAvailable.value &&
    !!panel.value &&
    !resetLoading.value &&
    !unbindLoading.value &&
    !wizardBinding.value,
);
const twoColumns = computed(() => {
  const nodes = snapshot.value?.nodes || [];
  return nodes.length > 1 && nodes.every((node) => node.kind === 'section');
});
const evidenceEntries = computed(() => {
  const evidence = snapshot.value?.evidence || {};
  const labels = collectEvidenceLabels(snapshot.value?.nodes || []);
  return Object.entries(evidence).map(([field, line]) => ({ field, label: labels[field] || field, line }));
});
const checkSummary = computed(() => summarizeChecks(panel.value?.preflight || []));

const compatibilityNotices = computed(() => {
  const notices: { theme: 'warning' | 'danger'; title: string; text: string }[] = [];
  const current = panel.value;
  if (!current) return notices;
  if (current.compatibility) {
    notices.push({ theme: 'warning', title: '兼容性提示', text: current.compatibility });
  }
  const summary = checkSummary.value;
  if (summary.incompatible > 0) {
    notices.push({
      theme: 'danger',
      title: `环境兼容性：${summary.incompatible} 项不兼容`,
      text: '当前实例环境与插件声明存在不兼容项，部分功能可能不可用；建议重新检查环境，或解绑后更换插件。',
    });
  } else if (summary.unknown > 0) {
    notices.push({
      theme: 'warning',
      title: `环境兼容性：${summary.unknown} 项无法确认`,
      text: '实际环境版本未能确认；如非你本人确认接受未知版本风险后绑定，请重新检查环境后再使用。',
    });
  }
  return notices;
});

const runtimeText = computed(() => {
  const r = panel.value?.runtime;
  const c = props.capabilities;
  if (r) {
    if (r.available === false) return '不可用';
    const parts = ['可用'];
    parts.push(`引擎 ${r.engineVersion || '未知'}`);
    if (r.maxLogBatch) parts.push(`单批日志 ≤ ${r.maxLogBatch}`);
    return parts.join(' · ');
  }
  if (c) {
    if (!c.schemaRuntime) return '不可用';
    const parts = ['可用'];
    parts.push(`引擎 ${c.engineVersion || '未知'}`);
    if (c.maxLogBatch) parts.push(`单批日志 ≤ ${c.maxLogBatch}`);
    return parts.join(' · ');
  }
  return '未知';
});

const runInfoRows = computed<{ label: string; value: string }[]>(() => {
  const current = panel.value;
  if (!current) return [];
  const snap = snapshot.value;
  const b = bound.value;
  const rows: { label: string; value: string }[] = [];
  rows.push({ label: '运行时', value: runtimeText.value });
  rows.push({ label: '插件标识', value: snap?.pluginId || b?.pluginId || '—' });
  if (b) {
    rows.push({ label: '插件版本', value: `v${b.version || '—'} · 摘要 ${shortDigest(b.digest)}` });
  }
  if (snap) {
    rows.push({ label: '面板版本', value: `revision ${snap.revision} · packageRevision ${snap.packageRevision}` });
  }
  if (b) {
    rows.push({
      label: '授权范围',
      value: b.grants.length ? `${b.grants.length} 项：${b.grants.join('、')}` : '未授权（只读）',
    });
    rows.push({
      label: '声明操作',
      value: `命令 ${Object.keys(b.commands).length} 项 · 动作 ${Object.keys(b.actions).length} 项`,
    });
  } else {
    rows.push({ label: '授权范围', value: '内置 Paper 面板（默认命令授权）' });
  }
  rows.push({ label: '日志依据', value: `${evidenceEntries.value.length} 项` });
  const summary = checkSummary.value;
  rows.push({
    label: '兼容性检查',
    value: summary.total ? `兼容 ${summary.compatible} · 无法确认 ${summary.unknown} · 不兼容 ${summary.incompatible}` : '未声明检查项',
  });
  if (current.compatibility) rows.push({ label: '兼容性说明', value: current.compatibility });
  if (snap?.stale) rows.push({ label: '数据状态', value: 'stale（部分日志缺失，以下结果可能不完整）' });

  const budgets = [current.budget, snap?.budget].filter(isRecord);
  for (const budget of budgets) {
    for (const [key, value] of Object.entries(budget)) {
      let text = '';
      if (typeof value === 'string' || typeof value === 'number' || typeof value === 'boolean') text = String(value);
      else {
        try {
          text = JSON.stringify(value);
        } catch {
          text = String(value);
        }
      }
      if (text.length > 200) text = `${text.slice(0, 200)}…`;
      rows.push({ label: `预算 · ${key}`, value: text });
    }
  }
  if (props.capabilities?.features?.length) {
    rows.push({ label: '引擎特性', value: props.capabilities.features.join('、') });
  }
  return rows;
});

const ctx: SchemaPanelContext = reactive<SchemaPanelContext>({
  values: {},
  evidence: {},
  commands: {},
  actions: {},
  grants: [],
  builtin: true,
  editable: false,
  revision: null,
  busyActionId: '',
  digest: '',
  draft: {},
  setDraft(field: string, value: string) {
    if (!field || !canInteract.value) return;
    ctx.draft[field] = String(value ?? '').slice(0, 128);
  },
  buttonState(node: SchemaNode) {
    return buttonState(node);
  },
  invokeButton(node: SchemaNode) {
    invokeButton(node);
  },
});
provide(SCHEMA_PANEL_CONTEXT, ctx);

watch(
  canInteract,
  (value) => {
    ctx.editable = value;
  },
  { immediate: true },
);
watch(
  busyActionId,
  (value) => {
    ctx.busyActionId = value;
  },
  { immediate: true },
);

function readStoredInstance(): number | null {
  if (typeof window === 'undefined') return null;
  try {
    const raw = window.localStorage.getItem(STORAGE_KEY);
    if (!raw) return null;
    const value = Number(raw);
    return Number.isFinite(value) ? value : null;
  } catch {
    return null;
  }
}

function writeStoredInstance(id: number) {
  if (typeof window === 'undefined') return;
  try {
    window.localStorage.setItem(STORAGE_KEY, String(id));
  } catch {
    // 隐私模式或存储已满时忽略。
  }
}

function resetDraft() {
  for (const key of Object.keys(ctx.draft)) delete ctx.draft[key];
}

function closeDialogs() {
  commandDialog.visible = false;
  hostDialog.visible = false;
  fileDialog.visible = false;
}

function syncContext(data: SchemaPanelResponse | null) {
  ctx.values = data?.snapshot?.values || {};
  ctx.evidence = data?.snapshot?.evidence || {};
  ctx.commands = data?.bound?.commands || {};
  ctx.actions = data?.bound?.actions || {};
  ctx.grants = data?.bound?.grants || [];
  ctx.builtin = data?.builtin === true || !data?.bound;
  ctx.revision = data?.snapshot?.packageRevision ?? null;
  ctx.digest = data?.bound?.digest || '';
}

function panelKey(value: SchemaPanelResponse | null): string {
  if (!value) return '';
  return [
    value.bound ? 'b' : 'u',
    value.builtin ? '1' : '0',
    value.snapshot?.pluginId || value.bound?.pluginId || '',
    value.snapshot?.packageRevision ?? '',
    value.bound?.digest || '',
  ].join('|');
}

function applyPanel(data: SchemaPanelResponse, touchTime = true) {
  const previousKey = panelKey(panel.value);
  const nextKey = panelKey(data);
  panel.value = data;
  if (previousKey && previousKey !== nextKey) {
    closeDialogs();
    resetDraft();
    busyActionId.value = '';
    showEvidence.value = false;
    pollError.value = '';
    pollFailures = 0;
  }
  if (touchTime) lastUpdatedAt.value = Date.now();
  syncContext(data);
}

function applySnapshotIfCurrent(next: SchemaSnapshot | null | undefined) {
  const current = panel.value;
  if (!current || !next) return;
  const currentPlugin = current.snapshot?.pluginId || current.bound?.pluginId || '';
  const nextPlugin = next.pluginId || currentPlugin;
  if (currentPlugin && nextPlugin && currentPlugin !== nextPlugin) return;
  applyPanel({ ...current, snapshot: next }, false);
}

function clearPollTimer() {
  if (pollTimer) {
    clearTimeout(pollTimer);
    pollTimer = null;
  }
}

function schedulePoll() {
  clearPollTimer();
  if (disposed || selectedInstanceId.value == null || !pageRuntimeAvailable.value) return;
  if (typeof document !== 'undefined' && document.hidden) return;
  const delay =
    pollFailures > 0 ? Math.min(POLL_INTERVAL_MS * 2 ** Math.min(pollFailures, 3), POLL_ERROR_BACKOFF_MAX_MS) : POLL_INTERVAL_MS;
  pollTimer = setTimeout(() => {
    pollTimer = null;
    if (disposed || selectedInstanceId.value == null) return;
    if (typeof document !== 'undefined' && document.hidden) return;
    requestPanel(selectedInstanceId.value, 'poll');
  }, delay);
}

function requestPanel(id: number | null, mode: PanelFetchMode) {
  if (disposed || id == null) return;
  if (mode === 'initial' || mode === 'switch') {
    panelLoading.value = true;
    if (mode === 'switch') {
      panelError.value = '';
      pollError.value = '';
    }
  } else if (mode === 'manual') {
    refreshing.value = true;
  }
  if (panelBusy) {
    // 同一时刻只允许一个 panel GET；非轮询请求合并为最新一条，避免重叠与旧响应覆盖。
    if (mode === 'poll') return;
    pendingJob = { id, mode };
    return;
  }
  void runPanelFetch(id, mode);
}

async function runPanelFetch(id: number, mode: PanelFetchMode) {
  panelBusy = true;
  clearPollTimer();
  const gen = generation;
  try {
    const data = await getSchemaPanel(id);
    if (disposed || gen !== generation || selectedInstanceId.value !== id) return;
    applyPanel(data);
    pollFailures = 0;
    pollError.value = '';
    panelError.value = '';
  } catch (e) {
    if (disposed || gen !== generation || selectedInstanceId.value !== id) return;
    const info = getSchemaErrorInfo(e, '加载控制台面板失败');
    if (mode === 'poll') {
      pollFailures += 1;
      if (panel.value) pollError.value = info.message;
      else panelError.value = info.message;
    } else if (mode === 'manual' && panel.value) {
      pollError.value = info.message;
    } else {
      panelError.value = info.message;
    }
  } finally {
    panelBusy = false;
    if ((mode === 'initial' || mode === 'switch') && gen === generation) panelLoading.value = false;
    if (mode === 'manual' && gen === generation) refreshing.value = false;
    const next = pendingJob;
    pendingJob = null;
    if (next && !disposed && next.id === selectedInstanceId.value) {
      void runPanelFetch(next.id, next.mode);
      return;
    }
    if (next && !disposed) {
      if (next.mode === 'initial' || next.mode === 'switch') panelLoading.value = false;
      if (next.mode === 'manual') refreshing.value = false;
    }
    schedulePoll();
  }
}

function onVisibilityChange() {
  if (typeof document === 'undefined' || disposed) return;
  if (document.hidden) {
    clearPollTimer();
    return;
  }
  const id = selectedInstanceId.value;
  if (id != null && pageRuntimeAvailable.value && !panelBusy) {
    requestPanel(id, panel.value ? 'poll' : 'initial');
  }
}

function clearSelectionState() {
  generation += 1;
  clearPollTimer();
  pendingJob = null;
  selectedInstanceId.value = null;
  panel.value = null;
  panelError.value = '';
  pollError.value = '';
  panelLoading.value = false;
  refreshing.value = false;
  busyActionId.value = '';
  pollFailures = 0;
  showEvidence.value = false;
  showRunInfo.value = false;
  closeDialogs();
  resetDraft();
  syncContext(null);
}

function selectInstance(id: number) {
  generation += 1;
  clearPollTimer();
  pendingJob = null;
  selectedInstanceId.value = id;
  writeStoredInstance(id);
  panel.value = null;
  panelError.value = '';
  pollError.value = '';
  pollFailures = 0;
  panelLoading.value = false;
  refreshing.value = false;
  resetLoading.value = false;
  unbindLoading.value = false;
  busyActionId.value = '';
  showEvidence.value = false;
  showRunInfo.value = false;
  resetDialogVisible.value = false;
  unbindDialogVisible.value = false;
  resetDialogError.value = '';
  unbindDialogError.value = '';
  closeDialogs();
  resetDraft();
  syncContext(null);
  if (pageRuntimeAvailable.value) requestPanel(id, 'switch');
}

async function loadInstances() {
  instancesLoading.value = true;
  instancesError.value = '';
  try {
    const result = await getSchemaInstances();
    if (disposed) return;
    instances.value = result.instances;
    if (!result.instances.length) {
      clearSelectionState();
      return;
    }
    const stored = readStoredInstance();
    const preferred =
      selectedInstanceId.value != null && result.instances.some((item) => item.id === selectedInstanceId.value)
        ? selectedInstanceId.value
        : stored != null && result.instances.some((item) => item.id === stored)
          ? stored
          : result.instances[0].id;
    selectInstance(preferred);
  } catch (e) {
    if (disposed) return;
    instances.value = [];
    instancesError.value = getSchemaErrorInfo(e, '读取实例列表失败').message;
    clearSelectionState();
  } finally {
    if (!disposed) instancesLoading.value = false;
  }
}

async function loadInstalled() {
  installedLoading.value = true;
  installedError.value = '';
  try {
    const result = await getSchemaInstalled();
    if (disposed) return;
    installed.value = result.installed;
  } catch (e) {
    if (disposed) return;
    installedError.value = getSchemaErrorInfo(e, '读取已安装插件失败').message;
  } finally {
    if (!disposed) installedLoading.value = false;
  }
}

function onInstanceSelect(value: unknown) {
  const id = Number(value);
  if (!Number.isFinite(id)) return;
  if (id === selectedInstanceId.value && panel.value) return;
  if (wizardBinding.value || resetLoading.value || unbindLoading.value) return;
  if (!instances.value.some((item) => item.id === id)) return;
  selectInstance(id);
}

function manualRefresh() {
  const id = selectedInstanceId.value;
  if (id == null) {
    void loadInstances();
    return;
  }
  if (!pageRuntimeAvailable.value) {
    void loadInstances();
    return;
  }
  requestPanel(id, panel.value ? 'manual' : 'initial');
}

function retryPanel() {
  const id = selectedInstanceId.value;
  if (id == null) return;
  panelError.value = '';
  requestPanel(id, 'initial');
}

function buttonState(node: SchemaNode): SchemaButtonResolution {
  const currentBound = panel.value?.bound ?? null;
  return resolveButtonState(node, {
    bound: currentBound,
    builtin: panel.value?.builtin === true || !currentBound,
    revision: panel.value?.snapshot?.packageRevision ?? null,
    editable: canInteract.value,
    busy: !!busyActionId.value,
    values: panel.value?.snapshot?.values || {},
    draft: ctx.draft,
  });
}

function invokeButton(node: SchemaNode) {
  if (!panel.value || !canInteract.value || busyActionId.value || commandDialog.visible || hostDialog.visible || fileDialog.visible) return;
  const state = buttonState(node);
  if (state.disabled) {
    if (state.reason) MessagePlugin.warning(state.reason);
    return;
  }
  const instanceId = selectedInstanceId.value;
  const currentSnapshot = panel.value.snapshot;
  if (instanceId == null || !currentSnapshot) return;
  const revision = currentSnapshot.packageRevision;

  if (state.kind === 'command') {
    commandDialog.actionId = state.actionId;
    commandDialog.label = node.label;
    commandDialog.description = node.description || null;
    commandDialog.tone = node.tone || null;
    commandDialog.template = state.template;
    commandDialog.initialArguments = { ...state.arguments };
    commandDialog.expectedRevision = revision;
    commandDialog.builtin = !panel.value.bound;
    commandDialog.visible = true;
    return;
  }
  if (state.kind === 'action') {
    void openActionDialog(node, state.actionId, revision, instanceId);
  }
}

async function openActionDialog(node: SchemaNode, actionId: string, revision: number, instanceId: number) {
  busyActionId.value = actionId;
  try {
    const descriptor = await prepareSchemaAction(instanceId, { actionId, expectedRevision: revision });
    if (disposed || selectedInstanceId.value !== instanceId) return;
    if (panel.value?.snapshot?.packageRevision !== revision) {
      MessagePlugin.warning('面板版本已变化，请重新点击操作按钮');
      return;
    }
    if (descriptor.kind === 'file') {
      const operation = String(descriptor.operation || '');
      const root = String(descriptor.root || '');
      if (!operation || !root) {
        MessagePlugin.error('文件动作声明缺少 operation 或 root，无法执行');
        return;
      }
      fileDialog.actionId = actionId;
      fileDialog.label = node.label;
      fileDialog.description = node.description || null;
      fileDialog.tone = node.tone || null;
      fileDialog.operation = operation;
      fileDialog.root = root;
      fileDialog.initialPath = String(descriptor.path || '');
      fileDialog.expectedRevision = revision;
      fileDialog.visible = true;
      return;
    }
    if (descriptor.kind === 'host-task') {
      const taskId = String(descriptor.taskId || '');
      if (!taskId) {
        MessagePlugin.error('宿主机任务声明缺少 taskId，无法运行');
        return;
      }
      hostDialog.actionId = actionId;
      hostDialog.label = node.label;
      hostDialog.description = node.description || null;
      hostDialog.tone = node.tone || null;
      hostDialog.taskId = taskId;
      hostDialog.expectedRevision = revision;
      hostDialog.visible = true;
      return;
    }
    MessagePlugin.warning(`不支持的动作类型：${descriptor.kind || '未知'}`);
  } catch (e) {
    const info = getSchemaErrorInfo(e, '准备动作失败');
    if (info.conflict) {
      MessagePlugin.error(`${info.message}（授权或面板版本可能已变化，正在刷新面板）`);
      requestPanel(instanceId, 'manual');
    } else {
      MessagePlugin.error(info.message || '准备动作失败');
    }
  } finally {
    if (busyActionId.value === actionId) busyActionId.value = '';
  }
}

function onDialogRefresh() {
  closeDialogs();
  const id = selectedInstanceId.value;
  if (id != null) requestPanel(id, 'manual');
  MessagePlugin.info('已刷新面板，请重新选择操作');
}

function onCommandSent(payload: { command: string }) {
  MessagePlugin.success(`命令已发送：${payload.command}`);
  const id = selectedInstanceId.value;
  if (id != null) requestPanel(id, 'manual');
}

function onHostTaskResult(result: { snapshot?: SchemaSnapshot | null }) {
  applySnapshotIfCurrent(result?.snapshot);
  const id = selectedInstanceId.value;
  if (id != null) requestPanel(id, 'manual');
}

function onFileUpdated(payload: { snapshot?: SchemaSnapshot | null; mutated?: boolean }) {
  applySnapshotIfCurrent(payload.snapshot);
  if (payload.mutated) {
    const id = selectedInstanceId.value;
    if (id != null) requestPanel(id, 'manual');
  }
}

function onBound(next: SchemaPanelResponse) {
  applyPanel(next);
  resetDraft();
  closeDialogs();
  busyActionId.value = '';
  showEvidence.value = false;
  pollError.value = '';
  pollFailures = 0;
  MessagePlugin.success('插件已绑定，授权已生效');
  schedulePoll();
}

function onWizardBinding(value: boolean) {
  wizardBinding.value = value;
}

function askReset() {
  if (!panel.value || resetLoading.value || unbindLoading.value || wizardBinding.value) return;
  resetDialogError.value = '';
  resetDialogVisible.value = true;
}

async function confirmReset() {
  if (resetLoading.value) return;
  const instanceId = selectedInstanceId.value;
  if (instanceId == null) return;
  const revision = panel.value?.snapshot?.packageRevision ?? null;
  resetLoading.value = true;
  resetDialogError.value = '';
  try {
    const next = await resetSchemaPanel(instanceId, revision);
    if (disposed || selectedInstanceId.value !== instanceId) return;
    applyPanel(next);
    resetDraft();
    closeDialogs();
    busyActionId.value = '';
    showEvidence.value = false;
    pollError.value = '';
    pollFailures = 0;
    resetDialogVisible.value = false;
    MessagePlugin.success('面板已重置，历史日志已清空');
    schedulePoll();
  } catch (e) {
    const info = getSchemaErrorInfo(e, '重置面板失败');
    resetDialogError.value = info.conflict
      ? `${info.message}（面板版本已变化，请关闭弹窗后刷新面板）`
      : info.message;
  } finally {
    resetLoading.value = false;
  }
}

function askUnbind() {
  if (!panel.value?.bound || unbindLoading.value || resetLoading.value || wizardBinding.value) return;
  unbindDialogError.value = '';
  unbindDialogVisible.value = true;
}

async function confirmUnbind() {
  if (unbindLoading.value) return;
  const instanceId = selectedInstanceId.value;
  if (instanceId == null) return;
  unbindLoading.value = true;
  unbindDialogError.value = '';
  try {
    const next = await unbindSchemaPlugin(instanceId);
    if (disposed || selectedInstanceId.value !== instanceId) return;
    applyPanel(next);
    resetDraft();
    closeDialogs();
    busyActionId.value = '';
    showEvidence.value = false;
    pollError.value = '';
    pollFailures = 0;
    unbindDialogVisible.value = false;
    MessagePlugin.success('已解绑，已恢复内置 Paper 面板');
    schedulePoll();
  } catch (e) {
    const info = getSchemaErrorInfo(e, '解绑失败');
    unbindDialogError.value = info.conflict
      ? `${info.message}（面板版本已变化，请关闭弹窗后刷新面板）`
      : info.message;
  } finally {
    unbindLoading.value = false;
  }
}

watch(pageRuntimeAvailable, (available) => {
  if (disposed) return;
  if (!available) {
    clearPollTimer();
    generation += 1;
    panel.value = null;
    panelError.value = '';
    pollError.value = '';
    panelLoading.value = false;
    pollFailures = 0;
    busyActionId.value = '';
    closeDialogs();
    resetDraft();
    syncContext(null);
  } else if (selectedInstanceId.value != null && !panel.value) {
    requestPanel(selectedInstanceId.value, 'initial');
  }
});

onMounted(() => {
  disposed = false;
  if (typeof document !== 'undefined') document.addEventListener('visibilitychange', onVisibilityChange);
  void loadInstances();
  void loadInstalled();
});

onBeforeUnmount(() => {
  disposed = true;
  generation += 1;
  pendingJob = null;
  clearPollTimer();
  if (typeof document !== 'undefined') document.removeEventListener('visibilitychange', onVisibilityChange);
  closeDialogs();
  resetDraft();
});
</script>

<template>
  <section class="schema-console flex flex-col gap-4 min-w-0">
    <div class="schema-console-head">
      <div class="min-w-0">
        <div class="schema-heading-row">
          <span class="schema-capsule schema-capsule--glow" aria-hidden="true"></span>
          <h3 class="schema-heading">控制台面板</h3>
        </div>
        <p class="schema-heading-desc">
          选择实例加载 Schema 控制台；绑定插件后约每秒同步日志状态，页面不可见或离开时自动暂停轮询。
        </p>
      </div>
      <div class="schema-console-controls">
        <t-select
          class="schema-instance-select"
          :model-value="selectedInstanceId ?? ''"
          :options="instanceOptions"
          :loading="instancesLoading"
          :disabled="instancesLoading || wizardBinding || resetLoading || unbindLoading"
          placeholder="选择实例"
          aria-label="选择实例"
          @update:model-value="onInstanceSelect"
        />
        <t-button variant="outline" :loading="refreshing" :disabled="instancesLoading || selectedInstanceId == null" @click="manualRefresh">
          <template #icon><refresh-icon /></template>
          刷新
        </t-button>
      </div>
    </div>

    <div v-if="instancesLoading && !instances.length" class="schema-state-card">正在读取可访问的实例…</div>
    <div v-else-if="instancesError" class="schema-inline-alert schema-inline-alert--danger" role="alert">
      <error-circle-icon class="schema-alert-icon" />
      <div class="min-w-0 flex-1">
        <div>读取实例列表失败：{{ instancesError }}</div>
        <div class="mt-2">
          <t-button size="small" variant="outline" @click="loadInstances">重试</t-button>
        </div>
      </div>
    </div>
    <div v-else-if="!instances.length" class="schema-state-card schema-state-card--empty">
      <server-icon class="schema-empty-icon" />
      <div class="font-bold">当前账号没有可访问的实例</div>
      <div class="schema-desc">请确认账号拥有实例权限，或联系管理员分配资源权限后重试。</div>
      <t-button size="small" variant="outline" :loading="instancesLoading" @click="loadInstances">刷新实例列表</t-button>
    </div>

    <template v-else>
      <div v-if="!pageRuntimeAvailable" class="schema-inline-alert schema-inline-alert--danger" role="alert">
        <error-circle-icon class="schema-alert-icon" />
        <div class="min-w-0 flex-1">
          <div class="font-bold">Schema 运行时不可用</div>
          <div>{{ runtimeUnavailableMessage }}</div>
          <div class="schema-desc">你仍可查看插件中心与已安装插件；控制台面板的加载、绑定与操作暂不可用。</div>
        </div>
      </div>

      <div v-else-if="panelLoading && !panel" class="schema-state-card">正在加载控制台面板…</div>

      <div v-else-if="panelError && !panel" class="schema-inline-alert schema-inline-alert--danger" role="alert">
        <error-circle-icon class="schema-alert-icon" />
        <div class="min-w-0 flex-1">
          <div class="font-bold">加载控制台面板失败</div>
          <div>{{ panelError }}</div>
          <div class="mt-2 flex flex-wrap gap-2">
            <t-button size="small" variant="outline" @click="retryPanel">重试</t-button>
            <t-button size="small" variant="text" @click="loadInstances">重新读取实例列表</t-button>
          </div>
        </div>
      </div>

      <template v-else-if="panel">
        <div v-if="pollError" class="schema-inline-alert schema-inline-alert--warning" role="status">
          <error-circle-icon class="schema-alert-icon" />
          <div class="min-w-0 flex-1">
            <div>面板自动刷新失败：{{ pollError }}</div>
            <div class="schema-desc">当前显示最近一次成功快照（{{ formatClock(lastUpdatedAt) }}），将按退避间隔自动重试。</div>
          </div>
          <t-button size="small" variant="outline" :loading="refreshing" @click="manualRefresh">立即重试</t-button>
        </div>

        <div v-if="panelRuntimeUnavailable" class="schema-inline-alert schema-inline-alert--danger" role="alert">
          <error-circle-icon class="schema-alert-icon" />
          <div class="min-w-0">
            <div class="font-bold">当前面板运行时不可用</div>
            <div>{{ runtimeUnavailableMessage }}</div>
          </div>
        </div>

        <!-- 面板标题与操作条 -->
        <div class="schema-panel-bar">
          <div class="schema-panel-bar-main">
            <div class="schema-panel-title-row">
              <h4 class="schema-panel-title">{{ snapshot?.title || bound?.name || '控制台面板' }}</h4>
              <t-tag v-if="bound" size="small" variant="light" theme="primary">已绑定</t-tag>
              <t-tag v-else-if="panel.builtin" size="small" variant="light" theme="default">内置 Paper 面板</t-tag>
              <t-tag v-if="bound?.version" size="small" variant="light" theme="default">v{{ bound.version }}</t-tag>
              <t-tag v-if="bound && bound.grants.length === 0" size="small" variant="light" theme="warning">只读</t-tag>
              <t-tag v-else-if="bound" size="small" variant="light" theme="success">已授权 {{ bound.grants.length }} 项</t-tag>
              <t-tag v-if="stale" size="small" variant="light" theme="warning">数据可能过期</t-tag>
              <t-tag v-else-if="snapshot" size="small" variant="light" theme="success">实时同步</t-tag>
            </div>
            <div class="schema-panel-subline">
              <span v-if="bound">{{ bound.pluginId }}<template v-if="bound.digest"> · 摘要 {{ shortDigest(bound.digest) }}</template></span>
              <span v-else-if="panel.builtin">rolithax.paper · 未绑定插件时的默认控制台</span>
              <span v-if="lastUpdatedAt">更新于 {{ formatClock(lastUpdatedAt) }}</span>
            </div>
          </div>
          <div class="schema-panel-bar-actions">
            <t-button
              v-if="snapshot"
              size="small"
              variant="outline"
              :loading="resetLoading"
              :disabled="resetLoading || unbindLoading || wizardBinding"
              @click="askReset"
            >
              <template #icon><rollback-icon /></template>
              重置面板
            </t-button>
            <t-button
              v-if="bound"
              size="small"
              variant="outline"
              theme="danger"
              :loading="unbindLoading"
              :disabled="unbindLoading || resetLoading || wizardBinding"
              @click="askUnbind"
            >
              <template #icon><link-unlink-icon /></template>
              解绑
            </t-button>
          </div>
        </div>

        <!-- 兼容性提示 -->
        <div
          v-for="(notice, index) in compatibilityNotices"
          :key="`${notice.title}-${index}`"
          class="schema-inline-alert"
          :class="notice.theme === 'danger' ? 'schema-inline-alert--danger' : 'schema-inline-alert--warning'"
          role="note"
        >
          <error-circle-icon class="schema-alert-icon" />
          <div class="min-w-0">
            <div class="font-bold">{{ notice.title }}</div>
            <div>{{ notice.text }}</div>
          </div>
        </div>

        <!-- stale 提示 -->
        <div v-if="stale" class="schema-inline-alert schema-inline-alert--warning" role="note">
          <error-circle-icon class="schema-alert-icon" />
          <div class="min-w-0">
            <div class="font-bold">部分日志缺失，以下结果可能不完整</div>
            <div>快照已被标记为可能过期（stale）。可展开下方“日志依据”核对，或点击“重置面板”恢复初始状态。</div>
          </div>
        </div>

        <!-- 未绑定：绑定向导 -->
        <SchemaBindWizard
          v-if="!bound"
          :instance-id="selectedInstanceId ?? 0"
          :instance-label="instanceLabel"
          :installed="installed"
          :installed-loading="installedLoading"
          :installed-error="installedError"
          :runtime-available="pageRuntimeAvailable"
          @bound="onBound"
          @refresh-installed="loadInstalled"
          @binding="onWizardBinding"
          @open-center="emit('open-center')"
        />

        <!-- 内置面板标题 -->
        <div v-if="!bound && snapshot && snapshot.nodes.length" class="schema-builtin-head">
          <div class="schema-block-title-row">
            <span class="schema-capsule schema-capsule--flat" aria-hidden="true"></span>
            <h4 class="schema-builtin-title">内置 Paper 面板</h4>
            <t-tag size="small" variant="light" theme="default">默认回退</t-tag>
          </div>
          <p class="schema-desc">
            未绑定插件时展示内置面板；其中按钮按命令处理，由服务端再次校验并生成确认命令，发送前仍会弹窗确认。
          </p>
        </div>

        <!-- 快照 -->
        <template v-if="snapshot && snapshot.nodes.length">
          <div class="schema-snapshot">
            <div class="schema-node-root" :class="{ 'schema-node-root--cols': twoColumns }">
              <SchemaNodeView
                v-for="node in snapshot.nodes"
                :key="`${snapshot.pluginId}:${snapshot.packageRevision}:${node.id}`"
                :node="node"
              />
            </div>

            <div class="schema-snapshot-footer">
              <div v-if="evidenceEntries.length" class="schema-fold">
                <button
                  type="button"
                  class="schema-fold-toggle"
                  :aria-expanded="showEvidence"
                  @click="showEvidence = !showEvidence"
                >
                  <span class="schema-fold-toggle-label">
                    <view-list-icon />
                    日志依据 · {{ evidenceEntries.length }} 项
                  </span>
                  <chevron-down-icon class="schema-chevron" :class="{ 'schema-chevron--open': showEvidence }" />
                </button>
                <div v-show="showEvidence" class="schema-evidence-list">
                  <div v-for="item in evidenceEntries" :key="item.field" class="schema-evidence-item">
                    <div class="schema-evidence-head">
                      <span class="schema-evidence-label">{{ item.label }}</span>
                      <code class="schema-evidence-field">{{ item.field }}</code>
                    </div>
                    <pre class="schema-evidence-line">{{ item.line }}</pre>
                  </div>
                </div>
              </div>

              <div class="schema-fold">
                <button
                  type="button"
                  class="schema-fold-toggle"
                  :aria-expanded="showRunInfo"
                  @click="showRunInfo = !showRunInfo"
                >
                  <span class="schema-fold-toggle-label">
                    <info-circle-icon />
                    运行信息与预算
                  </span>
                  <chevron-down-icon class="schema-chevron" :class="{ 'schema-chevron--open': showRunInfo }" />
                </button>
                <div v-show="showRunInfo" class="schema-runinfo">
                  <dl class="schema-runinfo-grid">
                    <div v-for="row in runInfoRows" :key="row.label" class="schema-runinfo-row">
                      <dt>{{ row.label }}</dt>
                      <dd>{{ row.value }}</dd>
                    </div>
                  </dl>
                  <div v-if="panel.preflight?.length" class="schema-runinfo-checks">
                    <div class="schema-runinfo-checks-title">兼容性预检明细（{{ panel.preflight.length }}）</div>
                    <ul class="schema-runinfo-check-list">
                      <li
                        v-for="(check, index) in panel.preflight"
                        :key="`${check.kind}-${check.id}-${index}`"
                        class="schema-runinfo-check"
                      >
                        <t-tag size="small" variant="light" :theme="describeCheckStatus(check.status).theme">
                          {{ describeCheckStatus(check.status).label }}
                        </t-tag>
                        <span class="min-w-0">
                          {{ check.label || check.id || checkKindLabel(check.kind) }}
                          <span class="schema-runinfo-check-meta">
                            · {{ checkKindLabel(check.kind) }} · 要求 {{ check.version || '未声明' }} · 检测到
                            {{ check.detected || '未知' }}
                          </span>
                        </span>
                      </li>
                    </ul>
                  </div>
                  <div class="schema-desc">预算/限额与运行信息均来自只读快照；日志依据仅做文本展示，不作为 HTML 渲染。</div>
                </div>
              </div>
            </div>
          </div>
        </template>
        <div v-else-if="snapshot" class="schema-state-card schema-state-card--empty">
          <info-circle-icon class="schema-empty-icon" />
          <div class="font-bold">插件未声明任何控件</div>
          <div class="schema-desc">当前快照的 nodes 为空；可刷新或重置面板后再试。</div>
        </div>
        <div v-else class="schema-state-card schema-state-card--empty">
          <info-circle-icon class="schema-empty-icon" />
          <div class="font-bold">暂无可用快照</div>
          <div class="schema-desc">当前实例未返回面板快照；可尝试刷新或重置面板。</div>
          <div class="flex flex-wrap justify-center gap-2">
            <t-button size="small" variant="outline" :loading="refreshing" @click="manualRefresh">刷新</t-button>
            <t-button size="small" variant="outline" :disabled="resetLoading" @click="askReset">重置面板</t-button>
          </div>
        </div>
      </template>
    </template>

    <!-- 重置确认 -->
    <t-dialog
      v-model:visible="resetDialogVisible"
      attach="body"
      width="min(580px, 92vw)"
      header="重置面板"
      :confirm-btn="{ content: '确认重置', theme: 'primary', loading: resetLoading }"
      :cancel-btn="{ content: '取消', disabled: resetLoading }"
      :close-on-overlay-click="!resetLoading"
      :close-btn="!resetLoading"
      @confirm="confirmReset"
    >
      <div class="flex flex-col gap-3">
        <p class="schema-dialog-p">
          将清空当前会话已回放的日志历史并恢复插件初始快照，<strong>packageRevision 会递增</strong>；当前绑定与授权保持不变。
        </p>
        <p class="schema-dialog-p">重置后不会自动回放历史日志，此前打开的命令、文件与宿主机任务确认都会失效。</p>
        <div class="schema-dialog-target">
          <div>实例：{{ instanceLabel }}</div>
          <div>面板：{{ snapshot?.title || bound?.name || '内置 Paper 面板' }}<template v-if="snapshot"> · packageRevision {{ snapshot.packageRevision }}</template></div>
        </div>
        <div v-if="resetDialogError" class="schema-inline-alert schema-inline-alert--danger" role="alert">
          <error-circle-icon class="schema-alert-icon" />
          <span class="min-w-0">{{ resetDialogError }}</span>
        </div>
      </div>
    </t-dialog>

    <!-- 解绑确认 -->
    <t-dialog
      v-model:visible="unbindDialogVisible"
      attach="body"
      width="min(580px, 92vw)"
      header="解绑插件"
      theme="danger"
      :confirm-btn="{ content: '确认解绑', theme: 'danger', loading: unbindLoading }"
      :cancel-btn="{ content: '取消', disabled: unbindLoading }"
      :close-on-overlay-click="!unbindLoading"
      :close-btn="!unbindLoading"
      @confirm="confirmUnbind"
    >
      <div class="flex flex-col gap-3">
        <p class="schema-dialog-p">
          将解除当前实例上的插件绑定，并恢复内置 Paper 面板；该插件在此实例上的全部授权立即失效，需要重新绑定后才能再次授权。
        </p>
        <div class="schema-dialog-target">
          <div>实例：{{ instanceLabel }}</div>
          <div>插件：{{ bound?.name || bound?.pluginId }}<template v-if="bound?.version"> · v{{ bound.version }}</template></div>
          <div v-if="bound">已授权 {{ bound.grants.length }} 项操作</div>
        </div>
        <div v-if="unbindDialogError" class="schema-inline-alert schema-inline-alert--danger" role="alert">
          <error-circle-icon class="schema-alert-icon" />
          <span class="min-w-0">{{ unbindDialogError }}</span>
        </div>
      </div>
    </t-dialog>

    <!-- 命令确认 -->
    <SchemaCommandDialog
      :visible="commandDialog.visible"
      :instance-id="selectedInstanceId ?? 0"
      :instance-label="instanceLabel"
      :action-id="commandDialog.actionId"
      :label="commandDialog.label"
      :description="commandDialog.description"
      :tone="commandDialog.tone"
      :template="commandDialog.template"
      :initial-arguments="commandDialog.initialArguments"
      :expected-revision="commandDialog.expectedRevision"
      :builtin="commandDialog.builtin"
      @update:visible="(value: boolean) => (commandDialog.visible = value)"
      @sent="onCommandSent"
      @refresh="onDialogRefresh"
    />

    <!-- 宿主机任务确认与结果 -->
    <SchemaHostTaskDialog
      :visible="hostDialog.visible"
      :instance-id="selectedInstanceId ?? 0"
      :instance-label="instanceLabel"
      :action-id="hostDialog.actionId"
      :label="hostDialog.label"
      :description="hostDialog.description"
      :tone="hostDialog.tone"
      :task-id="hostDialog.taskId"
      :expected-revision="hostDialog.expectedRevision"
      @update:visible="(value: boolean) => (hostDialog.visible = value)"
      @result="onHostTaskResult"
      @refresh="onDialogRefresh"
    />

    <!-- 文件动作 -->
    <SchemaFileDialog
      :visible="fileDialog.visible"
      :instance-id="selectedInstanceId ?? 0"
      :instance-label="instanceLabel"
      :action-id="fileDialog.actionId"
      :label="fileDialog.label"
      :description="fileDialog.description"
      :tone="fileDialog.tone"
      :operation="fileDialog.operation"
      :root="fileDialog.root"
      :initial-path="fileDialog.initialPath"
      :expected-revision="fileDialog.expectedRevision"
      @update:visible="(value: boolean) => (fileDialog.visible = value)"
      @updated="onFileUpdated"
      @refresh="onDialogRefresh"
    />
  </section>
</template>

<style scoped>
@unocss;

.schema-console-head {
  display: flex;
  flex-direction: column;
  gap: 12px;
  min-width: 0;
}

@media (min-width: 1024px) {
  .schema-console-head {
    flex-direction: row;
    align-items: flex-start;
    justify-content: space-between;
    gap: 20px;
  }
}

.schema-heading-row {
  display: flex;
  align-items: center;
  gap: 10px;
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

.schema-heading {
  margin: 0;
  font-size: 16px;
  font-weight: 700;
  line-height: 1.4;
  color: var(--td-text-color-primary);
}

.schema-heading-desc {
  margin: 8px 0 0;
  font-size: 13px;
  line-height: 1.6;
  color: var(--td-text-color-secondary);
  overflow-wrap: anywhere;
}

.schema-console-controls {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 8px;
  width: 100%;
  min-width: 0;
}

@media (min-width: 1024px) {
  .schema-console-controls {
    width: auto;
    flex-wrap: nowrap;
    justify-content: flex-end;
  }
}

.schema-instance-select {
  flex: 1 1 220px;
  min-width: 0;
  max-width: 100%;
}

@media (min-width: 1024px) {
  .schema-instance-select {
    flex: 0 0 300px;
    width: 300px;
  }
}

.schema-state-card {
  display: flex;
  flex-direction: column;
  align-items: center;
  justify-content: center;
  gap: 8px;
  padding: 28px 16px;
  border: 1px dashed var(--td-component-border);
  border-radius: 14px;
  background: var(--td-bg-color-secondarycontainer);
  color: var(--td-text-color-secondary);
  font-size: 13px;
  text-align: center;
  min-width: 0;
}

.schema-empty-icon {
  font-size: 28px;
  opacity: 0.7;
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
  background: var(--td-bg-color-secondarycontainer);
  min-width: 0;
}

.schema-inline-alert--danger {
  color: var(--td-error-color);
  border-color: var(--td-error-color);
}

.schema-inline-alert--warning {
  color: var(--td-warning-color);
  border-color: var(--td-warning-color);
}

.schema-alert-icon {
  flex: none;
  margin-top: 2px;
  font-size: 16px;
  color: currentColor;
  opacity: 0.9;
}

.schema-panel-bar {
  display: flex;
  flex-direction: column;
  gap: 10px;
  padding: 12px 14px;
  border: 1px solid var(--td-component-border);
  border-radius: 14px;
  background: var(--td-bg-color-secondarycontainer);
  min-width: 0;
}

@media (min-width: 768px) {
  .schema-panel-bar {
    flex-direction: row;
    align-items: center;
    justify-content: space-between;
  }
}

.schema-panel-bar-main {
  display: flex;
  flex-direction: column;
  gap: 4px;
  min-width: 0;
}

.schema-panel-title-row {
  display: flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 8px;
  min-width: 0;
}

.schema-panel-title {
  margin: 0;
  font-size: 15px;
  font-weight: 700;
  line-height: 1.4;
  color: var(--td-text-color-primary);
  overflow-wrap: anywhere;
}

.schema-panel-subline {
  display: flex;
  flex-wrap: wrap;
  gap: 2px 12px;
  font-size: 12px;
  line-height: 1.55;
  color: var(--td-text-color-secondary);
  overflow-wrap: anywhere;
}

.schema-panel-bar-actions {
  display: flex;
  flex-wrap: wrap;
  gap: 8px;
  flex: none;
}

.schema-builtin-head {
  display: flex;
  flex-direction: column;
  gap: 6px;
  padding-top: 2px;
  min-width: 0;
}

.schema-block-title-row {
  display: flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 8px;
  min-width: 0;
}

.schema-builtin-title {
  margin: 0;
  font-size: 14px;
  font-weight: 700;
  line-height: 1.4;
  color: var(--td-text-color-primary);
}

.schema-snapshot {
  display: flex;
  flex-direction: column;
  gap: 14px;
  min-width: 0;
}

.schema-node-root {
  display: flex;
  flex-direction: column;
  gap: 14px;
  min-width: 0;
}

@media (min-width: 960px) {
  .schema-node-root--cols {
    display: grid;
    grid-template-columns: repeat(2, minmax(0, 1fr));
    gap: 14px 16px;
    align-items: start;
  }
}

.schema-snapshot-footer {
  display: flex;
  flex-direction: column;
  gap: 8px;
  padding-top: 10px;
  border-top: 1px dashed var(--td-component-border);
  min-width: 0;
}

.schema-fold {
  border: 1px solid var(--td-component-border);
  border-radius: 12px;
  background: var(--td-bg-color-secondarycontainer);
  overflow: hidden;
  min-width: 0;
}

.schema-fold-toggle {
  width: 100%;
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 10px;
  min-height: 44px;
  padding: 9px 12px;
  border: 0;
  background: transparent;
  color: var(--td-text-color-primary);
  font: inherit;
  font-size: 13px;
  font-weight: 600;
  text-align: left;
  cursor: pointer;
}

.schema-fold-toggle:hover {
  background: var(--td-bg-color-container);
}

.schema-fold-toggle:focus-visible {
  outline: 2px solid var(--color-primary, var(--td-brand-color));
  outline-offset: -2px;
}

.schema-fold-toggle-label {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  min-width: 0;
  overflow-wrap: anywhere;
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

.schema-evidence-list {
  display: flex;
  flex-direction: column;
  gap: 10px;
  padding: 4px 12px 12px;
  border-top: 1px dashed var(--td-component-border);
  min-width: 0;
}

.schema-evidence-item {
  display: flex;
  flex-direction: column;
  gap: 4px;
  min-width: 0;
}

.schema-evidence-head {
  display: flex;
  align-items: baseline;
  flex-wrap: wrap;
  gap: 8px;
  min-width: 0;
}

.schema-evidence-label {
  font-size: 12px;
  font-weight: 600;
  color: var(--td-text-color-primary);
  overflow-wrap: anywhere;
}

.schema-evidence-field {
  font-family: ui-monospace, SFMono-Regular, Menlo, Consolas, 'Liberation Mono', monospace;
  font-size: 11px;
  color: var(--td-text-color-placeholder);
  overflow-wrap: anywhere;
}

.schema-evidence-line {
  margin: 0;
  padding: 8px 10px;
  border: 1px solid var(--td-component-border);
  border-radius: 8px;
  background: var(--td-bg-color-container);
  color: var(--td-text-color-primary);
  font-family: ui-monospace, SFMono-Regular, Menlo, Consolas, 'Liberation Mono', monospace;
  font-size: 12px;
  line-height: 1.6;
  white-space: pre-wrap;
  overflow-wrap: anywhere;
  word-break: break-word;
  max-height: 180px;
  overflow-y: auto;
}

.schema-runinfo {
  display: flex;
  flex-direction: column;
  gap: 10px;
  padding: 10px 12px 12px;
  border-top: 1px dashed var(--td-component-border);
  min-width: 0;
}

.schema-runinfo-grid {
  margin: 0;
  display: grid;
  grid-template-columns: minmax(0, 1fr);
  gap: 6px 16px;
  min-width: 0;
}

@media (min-width: 640px) {
  .schema-runinfo-grid {
    grid-template-columns: repeat(2, minmax(0, 1fr));
  }
}

.schema-runinfo-row {
  display: flex;
  flex-direction: column;
  gap: 1px;
  min-width: 0;
}

.schema-runinfo-row dt {
  font-size: 11px;
  line-height: 1.5;
  color: var(--td-text-color-placeholder);
}

.schema-runinfo-row dd {
  margin: 0;
  font-size: 12px;
  line-height: 1.55;
  color: var(--td-text-color-primary);
  overflow-wrap: anywhere;
  word-break: break-word;
}

.schema-runinfo-checks {
  display: flex;
  flex-direction: column;
  gap: 6px;
  min-width: 0;
}

.schema-runinfo-checks-title {
  font-size: 12px;
  font-weight: 600;
  color: var(--td-text-color-secondary);
}

.schema-runinfo-check-list {
  list-style: none;
  margin: 0;
  padding: 0;
  display: flex;
  flex-direction: column;
  gap: 6px;
}

.schema-runinfo-check {
  display: flex;
  align-items: flex-start;
  flex-wrap: wrap;
  gap: 6px;
  font-size: 12px;
  line-height: 1.55;
  color: var(--td-text-color-primary);
  overflow-wrap: anywhere;
  min-width: 0;
}

.schema-runinfo-check-meta {
  color: var(--td-text-color-secondary);
}

.schema-dialog-p {
  margin: 0;
  font-size: 13px;
  line-height: 1.65;
  color: var(--td-text-color-primary);
  overflow-wrap: anywhere;
}

.schema-dialog-target {
  display: flex;
  flex-direction: column;
  gap: 4px;
  padding: 10px 12px;
  border: 1px solid var(--td-component-border);
  border-radius: 10px;
  background: var(--td-bg-color-secondarycontainer);
  font-size: 12px;
  line-height: 1.55;
  color: var(--td-text-color-primary);
  overflow-wrap: anywhere;
}

.schema-desc {
  margin: 0;
  font-size: 12px;
  line-height: 1.55;
  color: var(--td-text-color-secondary);
  overflow-wrap: anywhere;
}
</style>
