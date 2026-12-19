<script setup lang="ts">
import { computed, onBeforeUnmount, ref, watch } from 'vue';
import {
  CheckCircleIcon,
  ChevronRightIcon,
  ErrorCircleIcon,
  FileIcon,
  FolderIcon,
  FolderOpenIcon,
  InfoCircleIcon,
  LockOnIcon,
  RefreshIcon,
  RollbackIcon,
  UploadIcon,
} from 'tdesign-icons-vue-next';

import { runSchemaFileAction } from '../../../api/schema';
import type {
  SchemaFileActionRequest,
  SchemaFileActionResponse,
  SchemaFileEntry,
  SchemaFileOperation,
} from '../../../api/model/schema';
import {
  FILE_OPERATIONS,
  SCHEMA_FILE_TRANSFER_LIMIT_BYTES,
  baseName,
  bytesToBase64,
  decodeBase64ToBytes,
  formatBytes,
  fullDisplayPath,
  getSchemaErrorInfo,
  joinRelativePath,
  operationLabel,
  parentRelativePath,
  rootLabel,
  textByteLength,
  validateSafeRelativePath,
  validateSingleName,
} from '../../../utils/schema';

type FilePayload = Omit<SchemaFileActionRequest, 'actionId' | 'expectedRevision'>;

interface FileConfirmPlan {
  op: SchemaFileOperation;
  title: string;
  pathText: string;
  details: string[];
  payload: FilePayload;
  danger?: boolean;
  requireAck?: boolean;
  confirmText?: string;
  successText?: string;
}

const props = withDefaults(
  defineProps<{
    visible: boolean;
    instanceId: number;
    instanceLabel?: string;
    actionId: string;
    label: string;
    description?: string | null;
    tone?: string | null;
    operation: string;
    root: string;
    initialPath?: string | null;
    expectedRevision: number | null;
  }>(),
  { instanceLabel: '', description: null, tone: null, initialPath: '' },
);

const emit = defineEmits<{
  (e: 'update:visible', value: boolean): void;
  (e: 'updated', payload: { snapshot?: import('../../../api/model/schema').SchemaSnapshot | null; mutated?: boolean }): void;
  (e: 'refresh'): void;
}>();

const MUTATING_OPS = new Set(['write', 'upload', 'rename', 'delete', 'mkdir']);

const busy = ref(false);
const error = ref('');
const conflict = ref(false);
const successMessage = ref('');
const confirmPlan = ref<FileConfirmPlan | null>(null);
const confirmAck = ref(false);

const listPath = ref('');
const entries = ref<SchemaFileEntry[]>([]);
const entriesLoading = ref(false);
const entriesError = ref('');

const readPath = ref('');
const readLoadedPath = ref('');
const readContent = ref('');
const hasRead = ref(false);
const readLoading = ref(false);
const readError = ref('');

const writePath = ref('');
const writeContent = ref('');

const uploadInput = ref<HTMLInputElement | null>(null);
const uploadFile = ref<File | null>(null);
const uploadDir = ref('');
const uploadName = ref('');
const uploadError = ref('');

const renameFrom = ref('');
const renameTarget = ref('');

const deletePath = ref('');
const mkdirPath = ref('');
const downloadPath = ref('');

let opSeq = 0;
let listSeq = 0;
let readSeq = 0;
let objectUrl = '';
let objectUrlTimer: ReturnType<typeof setTimeout> | null = null;

const supported = computed(() => FILE_OPERATIONS.includes(props.operation as SchemaFileOperation));
const op = computed<SchemaFileOperation>(() =>
  supported.value ? (props.operation as SchemaFileOperation) : 'list',
);
const opLabel = computed(() => operationLabel(props.operation));
const opTagTheme = computed<'primary' | 'danger' | 'warning'>(() => {
  if (op.value === 'delete') return 'danger';
  if (op.value === 'list' || op.value === 'read' || op.value === 'download') return 'primary';
  return 'warning';
});
const rootText = computed(() => rootLabel(props.root));
const dialogHeader = computed(() => (confirmPlan.value ? `确认${opLabel.value}` : `${opLabel.value}`));

const breadcrumbs = computed(() => {
  const result = [{ label: '根目录', path: '' }];
  let acc = '';
  for (const segment of listPath.value.split('/').filter(Boolean)) {
    acc = joinRelativePath(acc, segment);
    result.push({ label: segment, path: acc });
  }
  return result;
});

const currentPathDisplay = computed(() => {
  if (confirmPlan.value) return confirmPlan.value.pathText;
  const r = props.root;
  switch (op.value) {
    case 'list':
      return fullDisplayPath(r, listPath.value);
    case 'read':
      return readPath.value.trim() ? fullDisplayPath(r, readPath.value.trim()) : `${r}/（未填写路径）`;
    case 'write':
      return writePath.value.trim() ? fullDisplayPath(r, writePath.value.trim()) : `${r}/（未填写路径）`;
    case 'upload': {
      const target = joinRelativePath(uploadDir.value.trim(), uploadName.value.trim());
      return target ? fullDisplayPath(r, target) : `${r}/（未填写目标）`;
    }
    case 'rename':
      return `${fullDisplayPath(r, renameFrom.value.trim() || '（原路径）')} → ${fullDisplayPath(r, renameTarget.value.trim() || '（新路径）')}`;
    case 'delete':
      return deletePath.value.trim() ? fullDisplayPath(r, deletePath.value.trim()) : `${r}/（未填写路径）`;
    case 'mkdir':
      return mkdirPath.value.trim() ? fullDisplayPath(r, mkdirPath.value.trim()) : `${r}/（未填写路径）`;
    case 'download':
      return downloadPath.value.trim() ? fullDisplayPath(r, downloadPath.value.trim()) : `${r}/（未填写路径）`;
    default:
      return `${r}/`;
  }
});

const uploadTarget = computed(() => {
  const target = joinRelativePath(uploadDir.value.trim(), uploadName.value.trim());
  return target ? fullDisplayPath(props.root, target) : `${props.root}/`;
});
const writeBytes = computed(() => textByteLength(writeContent.value));
const writeTooLarge = computed(() => writeBytes.value > SCHEMA_FILE_TRANSFER_LIMIT_BYTES);

function beginAction() {
  error.value = '';
  conflict.value = false;
  successMessage.value = '';
}

function resetState() {
  busy.value = false;
  error.value = '';
  conflict.value = false;
  successMessage.value = '';
  confirmPlan.value = null;
  confirmAck.value = false;
  entries.value = [];
  entriesError.value = '';
  entriesLoading.value = false;
  listPath.value = '';
  readPath.value = '';
  readLoadedPath.value = '';
  readContent.value = '';
  hasRead.value = false;
  readLoading.value = false;
  readError.value = '';
  writePath.value = '';
  writeContent.value = '';
  uploadFile.value = null;
  uploadDir.value = '';
  uploadName.value = '';
  uploadError.value = '';
  if (uploadInput.value) uploadInput.value.value = '';
  renameFrom.value = '';
  renameTarget.value = '';
  deletePath.value = '';
  mkdirPath.value = '';
  downloadPath.value = '';
}

function invalidate() {
  opSeq += 1;
  listSeq += 1;
  readSeq += 1;
  busy.value = false;
  entriesLoading.value = false;
  readLoading.value = false;
  confirmPlan.value = null;
  confirmAck.value = false;
}

function initialize() {
  opSeq += 1;
  listSeq += 1;
  readSeq += 1;
  resetState();
  if (!supported.value) return;
  const initial = String(props.initialPath || '');
  switch (op.value) {
    case 'list':
      void loadList(initial);
      break;
    case 'read':
      readPath.value = initial;
      if (initial) void doRead();
      break;
    case 'write':
      writePath.value = initial;
      break;
    case 'upload': {
      if (initial) {
        if (baseName(initial).includes('.')) uploadDir.value = parentRelativePath(initial);
        else uploadDir.value = initial;
      }
      break;
    }
    case 'rename':
      renameFrom.value = initial;
      renameTarget.value = initial;
      break;
    case 'delete':
      deletePath.value = initial;
      break;
    case 'mkdir':
      mkdirPath.value = initial;
      break;
    case 'download':
      downloadPath.value = initial;
      break;
    default:
      break;
  }
}

watch(
  () => props.visible,
  (visible) => {
    if (visible) initialize();
    else invalidate();
  },
  { immediate: true },
);

watch(
  () => [props.actionId, props.instanceId, props.operation, props.root, props.initialPath] as const,
  () => {
    if (props.visible) initialize();
  },
);

function stillVisible(token: number, instanceId: number): boolean {
  return token === opSeq && props.visible && instanceId === props.instanceId;
}

function emitUpdated(response: SchemaFileActionResponse, mutated: boolean) {
  if (response.snapshot) emit('updated', { snapshot: response.snapshot, mutated });
}

async function loadList(path: string) {
  beginAction();
  entriesError.value = '';
  const target = String(path || '');
  const pathError = validateSafeRelativePath(target, { allowEmpty: true, label: '目录路径' });
  if (pathError) {
    entriesError.value = pathError;
    return;
  }
  if (props.expectedRevision == null) {
    entriesError.value = '面板版本尚未就绪，请刷新面板后重试。';
    return;
  }
  const token = ++listSeq;
  const instanceId = props.instanceId;
  entriesLoading.value = true;
  try {
    const response = await runSchemaFileAction(instanceId, {
      actionId: props.actionId,
      expectedRevision: props.expectedRevision,
      operation: 'list',
      root: props.root,
      path: target,
    });
    if (token !== listSeq || !props.visible || instanceId !== props.instanceId) return;
    emitUpdated(response, false);
    listPath.value = target;
    entries.value = (response.result?.entries || [])
      .slice()
      .sort((a, b) => (a.isDirectory === b.isDirectory ? a.name.localeCompare(b.name) : a.isDirectory ? -1 : 1));
  } catch (e) {
    if (token !== listSeq || !props.visible || instanceId !== props.instanceId) return;
    const info = getSchemaErrorInfo(e, '读取目录失败');
    entriesError.value = info.message;
    if (info.conflict) conflict.value = true;
  } finally {
    if (token === listSeq) entriesLoading.value = false;
  }
}

function openDirectory(entry: SchemaFileEntry) {
  if (!entry.isDirectory || entriesLoading.value || busy.value) return;
  const next = joinRelativePath(listPath.value, entry.name);
  void loadList(next);
}

function goUp() {
  if (!listPath.value || entriesLoading.value) return;
  void loadList(parentRelativePath(listPath.value));
}

async function doRead() {
  beginAction();
  readError.value = '';
  const target = readPath.value.trim();
  const pathError = validateSafeRelativePath(target, { allowEmpty: false, label: '文件路径' });
  if (pathError) {
    readError.value = pathError;
    return;
  }
  if (props.expectedRevision == null) {
    readError.value = '面板版本尚未就绪，请刷新面板后重试。';
    return;
  }
  const token = ++readSeq;
  const instanceId = props.instanceId;
  readLoading.value = true;
  hasRead.value = false;
  readContent.value = '';
  readLoadedPath.value = '';
  try {
    const response = await runSchemaFileAction(instanceId, {
      actionId: props.actionId,
      expectedRevision: props.expectedRevision,
      operation: 'read',
      root: props.root,
      path: target,
    });
    if (token !== readSeq || !props.visible || instanceId !== props.instanceId) return;
    emitUpdated(response, false);
    readContent.value = typeof response.result?.content === 'string' ? response.result.content : '';
    readLoadedPath.value = target;
    hasRead.value = true;
  } catch (e) {
    if (token !== readSeq || !props.visible || instanceId !== props.instanceId) return;
    const info = getSchemaErrorInfo(e, '读取文件失败');
    readError.value = info.message;
    if (info.conflict) conflict.value = true;
  } finally {
    if (token === readSeq) readLoading.value = false;
  }
}

function setConfirm(plan: FileConfirmPlan) {
  confirmAck.value = false;
  confirmPlan.value = plan;
}

function cancelConfirm() {
  if (busy.value) return;
  confirmPlan.value = null;
  confirmAck.value = false;
}

function prepareWrite() {
  beginAction();
  const path = writePath.value.trim();
  const pathError = validateSafeRelativePath(path, { allowEmpty: false, label: '目标文件路径' });
  if (pathError) {
    error.value = pathError;
    return;
  }
  const content = writeContent.value;
  const bytes = textByteLength(content);
  if (bytes > SCHEMA_FILE_TRANSFER_LIMIT_BYTES) {
    error.value = `文件内容 ${formatBytes(bytes)} 超过 256 KiB 上限，请精简后再保存。`;
    return;
  }
  setConfirm({
    op: 'write',
    title: '确认写入文本文件',
    pathText: fullDisplayPath(props.root, path),
    details: [
      `写入内容：${formatBytes(bytes)} UTF-8 文本`,
      '目标已存在时将被覆盖；父目录必须已存在（不会自动创建）。',
    ],
    payload: { operation: 'write', root: props.root, path, content },
    confirmText: '确认写入',
    successText: `已写入 ${fullDisplayPath(props.root, path)}（${formatBytes(bytes)}）`,
  });
}

function pickUploadFile() {
  if (busy.value) return;
  const input = uploadInput.value;
  if (!input) return;
  input.value = '';
  input.click();
}

function onUploadFileChange(event: Event) {
  const input = event.target as HTMLInputElement | null;
  const file = input?.files?.[0] || null;
  uploadError.value = '';
  if (!file) {
    uploadFile.value = null;
    return;
  }
  if (file.size > SCHEMA_FILE_TRANSFER_LIMIT_BYTES) {
    uploadFile.value = null;
    uploadError.value = `文件大小 ${formatBytes(file.size)} 超过 256 KiB 上限，请压缩或拆分后再上传。`;
    if (input) input.value = '';
    return;
  }
  uploadFile.value = file;
  if (!uploadName.value.trim()) uploadName.value = file.name;
}

function prepareUpload() {
  beginAction();
  uploadError.value = '';
  const dir = uploadDir.value.trim();
  const name = uploadName.value.trim();
  const dirError = validateSafeRelativePath(dir, { allowEmpty: true, label: '目标目录' });
  if (dirError) {
    uploadError.value = dirError;
    return;
  }
  const nameError = validateSingleName(name);
  if (nameError) {
    uploadError.value = nameError;
    return;
  }
  const file = uploadFile.value;
  if (!file) {
    uploadError.value = '请先选择要上传的本地文件';
    return;
  }
  if (file.size > SCHEMA_FILE_TRANSFER_LIMIT_BYTES) {
    uploadError.value = `文件大小 ${formatBytes(file.size)} 超过 256 KiB 上限`;
    return;
  }
  const target = joinRelativePath(dir, name);
  setConfirm({
    op: 'upload',
    title: '确认上传文件',
    pathText: fullDisplayPath(props.root, target),
    details: [
      `本地文件：${file.name}（${formatBytes(file.size)}）`,
      '目标已存在时将被覆盖；父目录必须已存在。',
      '文件以 base64 提交，服务端上限 256 KiB。',
    ],
    payload: { operation: 'upload', root: props.root, path: dir, name },
    confirmText: '确认上传',
    successText: `已上传 ${fullDisplayPath(props.root, target)}（${formatBytes(file.size)}）`,
  });
}

function prepareRename() {
  beginAction();
  const from = renameFrom.value.trim();
  const to = renameTarget.value.trim();
  const fromError = validateSafeRelativePath(from, { allowEmpty: false, label: '原路径' });
  if (fromError) {
    error.value = fromError;
    return;
  }
  const toError = validateSafeRelativePath(to, { allowEmpty: false, label: '新路径' });
  if (toError) {
    error.value = toError;
    return;
  }
  if (from === to) {
    error.value = '新路径不能与原路径相同，请填写新的文件名或目录路径。';
    return;
  }
  setConfirm({
    op: 'rename',
    title: '确认重命名 / 移动',
    pathText: `${fullDisplayPath(props.root, from)} → ${fullDisplayPath(props.root, to)}`,
    details: ['目标路径已存在时将报错，不会覆盖。', '不会自动创建父目录。'],
    payload: { operation: 'rename', root: props.root, path: from, targetPath: to },
    confirmText: '确认重命名',
    successText: `已重命名为 ${fullDisplayPath(props.root, to)}`,
  });
}

function prepareDelete() {
  beginAction();
  const path = deletePath.value.trim();
  const pathError = validateSafeRelativePath(path, { allowEmpty: false, label: '删除路径' });
  if (pathError) {
    error.value = pathError;
    return;
  }
  setConfirm({
    op: 'delete',
    title: '确认删除（不可恢复）',
    pathText: fullDisplayPath(props.root, path),
    details: ['如果是目录，将递归删除其中全部内容。', '删除后不可恢复；服务端会再次校验路径位于声明根目录内。'],
    payload: { operation: 'delete', root: props.root, path },
    danger: true,
    requireAck: true,
    confirmText: '永久删除',
    successText: `已删除 ${fullDisplayPath(props.root, path)}`,
  });
}

function prepareMkdir() {
  beginAction();
  const path = mkdirPath.value.trim();
  const pathError = validateSafeRelativePath(path, { allowEmpty: false, label: '新目录路径' });
  if (pathError) {
    error.value = pathError;
    return;
  }
  setConfirm({
    op: 'mkdir',
    title: '确认创建目录',
    pathText: fullDisplayPath(props.root, path),
    details: ['父目录必须已存在（不会自动创建）。', '目标目录已存在时将报错。'],
    payload: { operation: 'mkdir', root: props.root, path },
    confirmText: '创建目录',
    successText: `已创建目录 ${fullDisplayPath(props.root, path)}`,
  });
}

function prepareDownload() {
  beginAction();
  const path = downloadPath.value.trim();
  const pathError = validateSafeRelativePath(path, { allowEmpty: false, label: '文件路径' });
  if (pathError) {
    error.value = pathError;
    return;
  }
  setConfirm({
    op: 'download',
    title: '确认读取并下载文件',
    pathText: fullDisplayPath(props.root, path),
    details: ['将读取文件并以 base64 返回，再保存到浏览器下载目录。', '单文件上限 256 KiB。'],
    payload: { operation: 'download', root: props.root, path },
    confirmText: '读取并下载',
  });
}

async function executeFile(payload: FilePayload): Promise<SchemaFileActionResponse | null> {
  if (busy.value || !props.visible) return null;
  if (props.expectedRevision == null) {
    error.value = '面板版本尚未就绪，请刷新面板后重试。';
    return null;
  }
  const token = ++opSeq;
  const instanceId = props.instanceId;
  busy.value = true;
  error.value = '';
  conflict.value = false;
  successMessage.value = '';
  try {
    const response = await runSchemaFileAction(instanceId, {
      actionId: props.actionId,
      expectedRevision: props.expectedRevision,
      ...payload,
    });
    if (!stillVisible(token, instanceId)) return null;
    emitUpdated(response, MUTATING_OPS.has(payload.operation));
    return response;
  } catch (e) {
    if (!stillVisible(token, instanceId)) return null;
    const info = getSchemaErrorInfo(e, '文件操作失败');
    error.value = info.message;
    conflict.value = info.conflict;
    return null;
  } finally {
    if (token === opSeq) busy.value = false;
  }
}

function cleanupDownload() {
  if (objectUrlTimer) {
    clearTimeout(objectUrlTimer);
    objectUrlTimer = null;
  }
  if (objectUrl) {
    try {
      URL.revokeObjectURL(objectUrl);
    } catch {
      // 忽略回收失败。
    }
    objectUrl = '';
  }
}

function saveDownload(response: SchemaFileActionResponse, fallbackPath: string): { ok: boolean; message: string } {
  const result = response.result || {};
  const base64 = typeof result.contentBase64 === 'string' ? result.contentBase64 : '';
  if (!base64) return { ok: false, message: '服务端未返回下载内容（缺少 contentBase64），无法保存文件。' };
  let bytes: Uint8Array;
  try {
    bytes = decodeBase64ToBytes(base64);
  } catch {
    return { ok: false, message: '服务端返回的下载内容不是有效的 base64，无法保存文件。' };
  }
  const rawName = String(result.name || baseName(fallbackPath) || 'download.bin');
  const filename =
    rawName
      .replace(/[\\/:*?"<>|\u0000-\u001f]/g, '_')
      .replace(/^\.+/, '')
      .slice(0, 120) || 'download.bin';
  try {
    cleanupDownload();
    const blob = new Blob([bytes as unknown as BlobPart], { type: 'application/octet-stream' });
    objectUrl = URL.createObjectURL(blob);
    const anchor = document.createElement('a');
    anchor.href = objectUrl;
    anchor.download = filename;
    anchor.rel = 'noopener';
    anchor.style.display = 'none';
    document.body.appendChild(anchor);
    anchor.click();
    anchor.remove();
    objectUrlTimer = setTimeout(() => {
      cleanupDownload();
    }, 2000);
    const size = typeof result.size === 'number' && Number.isFinite(result.size) ? result.size : bytes.length;
    return { ok: true, message: `已开始保存 ${filename}（${formatBytes(size)}）。如浏览器未自动下载，请检查下载权限后重试。` };
  } catch {
    return { ok: false, message: '浏览器未能创建下载文件，请检查下载权限后重试。' };
  }
}

function afterSuccess(operation: SchemaFileOperation) {
  if (operation === 'upload') {
    uploadFile.value = null;
    uploadName.value = '';
    if (uploadInput.value) uploadInput.value.value = '';
  } else if (operation === 'rename') {
    renameFrom.value = renameTarget.value.trim();
  } else if (operation === 'delete') {
    deletePath.value = '';
  } else if (operation === 'mkdir') {
    mkdirPath.value = '';
  }
}

async function confirmCurrent() {
  const plan = confirmPlan.value;
  if (!plan || busy.value) return;
  if (plan.requireAck && !confirmAck.value) return;
  beginAction();
  let payload = plan.payload;
  if (plan.op === 'upload') {
    const file = uploadFile.value;
    if (!file) {
      error.value = '请选择要上传的本地文件';
      confirmPlan.value = null;
      return;
    }
    if (file.size > SCHEMA_FILE_TRANSFER_LIMIT_BYTES) {
      error.value = `文件大小 ${formatBytes(file.size)} 超过 256 KiB 上限`;
      confirmPlan.value = null;
      return;
    }
    try {
      const buffer = await file.arrayBuffer();
      payload = { ...payload, contentBase64: bytesToBase64(new Uint8Array(buffer)) };
    } catch {
      error.value = '读取本地文件失败，请重新选择文件后再试。';
      confirmPlan.value = null;
      return;
    }
    if (!props.visible || !confirmPlan.value) return;
  }
  const response = await executeFile(payload);
  if (!response) {
    confirmPlan.value = null;
    confirmAck.value = false;
    return;
  }
  if (plan.op === 'download') {
    const saved = saveDownload(response, String(payload.path || ''));
    confirmPlan.value = null;
    confirmAck.value = false;
    successMessage.value = saved.ok ? saved.message : '';
    if (!saved.ok) error.value = saved.message;
    return;
  }
  afterSuccess(plan.op);
  successMessage.value = plan.successText || '操作已完成';
  confirmPlan.value = null;
  confirmAck.value = false;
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

onBeforeUnmount(() => {
  invalidate();
  cleanupDownload();
});
</script>

<template>
  <t-dialog
    :visible="visible"
    attach="body"
    width="min(580px, 92vw)"
    :close-on-overlay-click="!busy"
    :close-on-esc-keydown="!busy"
    :close-btn="!busy"
    @update:visible="onVisibleUpdate"
  >
    <template #header>
      <div class="schema-dialog-header">
        <span class="schema-dialog-header-title">{{ label }}</span>
        <t-tag size="small" :theme="opTagTheme" variant="light">{{ opLabel }}</t-tag>
      </div>
    </template>

    <div class="schema-file-dialog flex flex-col gap-3">
      <p v-if="description" class="schema-desc">{{ description }}</p>

      <!-- 路径与边界：所有操作都常驻展示当前路径 -->
      <div class="schema-path-panel">
        <div class="schema-path-row">
          <span class="schema-path-key">操作类型</span>
          <span class="schema-path-val">{{ opLabel }}</span>
        </div>
        <div class="schema-path-row">
          <span class="schema-path-key">根目录</span>
          <span class="schema-path-val">{{ rootText }}</span>
        </div>
        <div class="schema-path-row schema-path-row--path">
          <span class="schema-path-key">当前路径</span>
          <code class="schema-path-code">{{ currentPathDisplay }}</code>
        </div>
        <div class="schema-path-note">
          <lock-on-icon class="schema-alert-icon" />
          <span>仅限该根目录内操作；相对路径禁止 ..、绝对路径、反斜杠与控制字符；每次调用均由服务端再次校验授权与版本。</span>
        </div>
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
      <div v-if="successMessage" class="schema-inline-alert schema-inline-alert--success" role="status">
        <check-circle-icon class="schema-alert-icon" />
        <span class="min-w-0">{{ successMessage }}</span>
      </div>

      <!-- 不支持的 operation -->
      <div v-if="!supported" class="schema-inline-alert schema-inline-alert--danger" role="alert">
        <error-circle-icon class="schema-alert-icon" />
        <span>插件声明了当前前端不支持的文件操作：{{ operation }}。请更新插件前端或联系插件作者。</span>
      </div>

      <!-- 确认步骤：先展示目标路径与影响 -->
      <template v-else-if="confirmPlan">
        <div class="schema-confirm-card" :class="{ 'schema-confirm-card--danger': confirmPlan.danger }">
          <div class="schema-confirm-title">
            <error-circle-icon v-if="confirmPlan.danger" class="schema-alert-icon" />
            <info-circle-icon v-else class="schema-alert-icon" />
            <span>{{ confirmPlan.title }}</span>
          </div>
          <div class="schema-confirm-path">
            <span class="schema-confirm-path-key">目标路径</span>
            <code class="schema-path-code schema-path-code--strong">{{ confirmPlan.pathText }}</code>
          </div>
          <ul class="schema-confirm-details">
            <li v-for="(detail, index) in confirmPlan.details" :key="index">{{ detail }}</li>
          </ul>
          <t-checkbox v-if="confirmPlan.requireAck" v-model="confirmAck" :disabled="busy">
            我已核对上方路径，确认执行该高风险操作
          </t-checkbox>
        </div>
        <div class="schema-desc">确认前可随时点击“返回修改”调整路径或内容；执行期间请勿关闭弹窗。</div>
      </template>

      <!-- 各操作表单 -->
      <template v-else>
        <!-- list -->
        <template v-if="op === 'list'">
          <div class="schema-list-toolbar">
            <div class="schema-breadcrumb" aria-label="当前目录">
              <template v-for="(crumb, index) in breadcrumbs" :key="`${index}-${crumb.path}`">
                <span v-if="index > 0" class="schema-breadcrumb-sep" aria-hidden="true">/</span>
                <button
                  type="button"
                  class="schema-breadcrumb-btn"
                  :class="{ 'schema-breadcrumb-btn--current': index === breadcrumbs.length - 1 }"
                  :disabled="entriesLoading || busy"
                  @click="loadList(crumb.path)"
                >
                  {{ crumb.label }}
                </button>
              </template>
            </div>
            <div class="schema-list-toolbar-actions">
              <t-button size="small" variant="outline" :disabled="!listPath || entriesLoading || busy" @click="goUp">
                上级目录
              </t-button>
              <t-button size="small" variant="outline" :loading="entriesLoading" :disabled="busy" @click="loadList(listPath)">
                <template #icon><refresh-icon /></template>
                刷新
              </t-button>
            </div>
          </div>

          <div v-if="entriesError" class="schema-inline-alert schema-inline-alert--danger" role="alert">
            <error-circle-icon class="schema-alert-icon" />
            <div class="min-w-0 flex-1">
              <div>{{ entriesError }}</div>
              <div class="mt-2">
                <t-button size="small" variant="outline" @click="loadList(listPath)">重试</t-button>
              </div>
            </div>
          </div>
          <div v-else-if="entriesLoading && !entries.length" class="schema-list-state">正在读取目录…</div>
          <div v-else-if="!entries.length" class="schema-list-state">
            <folder-open-icon class="schema-empty-icon" />
            <span>此目录为空</span>
          </div>
          <div v-else class="schema-file-list">
            <button
              v-for="entry in entries"
              :key="entry.name"
              type="button"
              class="schema-file-row"
              :class="{ 'schema-file-row--dir': entry.isDirectory }"
              :disabled="!entry.isDirectory || busy"
              @click="openDirectory(entry)"
            >
              <folder-icon v-if="entry.isDirectory" class="schema-file-icon schema-file-icon--dir" />
              <file-icon v-else class="schema-file-icon" />
              <span class="schema-file-name">{{ entry.name }}</span>
              <span v-if="entry.isDirectory" class="schema-file-kind">目录</span>
              <span v-else class="schema-file-kind">文件</span>
              <chevron-right-icon v-if="entry.isDirectory" class="schema-file-arrow" />
            </button>
          </div>
          <div class="schema-desc">仅列出当前目录一层内容；目录最多显示 512 项。</div>
        </template>

        <!-- read -->
        <template v-else-if="op === 'read'">
          <div class="schema-field">
            <label class="schema-label" for="schema-file-read-path">文件路径（相对根目录）</label>
            <div class="schema-inline-form">
              <t-input
                id="schema-file-read-path"
                v-model="readPath"
                placeholder="例如 server.properties 或 plugins/foo.yml"
                :disabled="readLoading || busy"
                clearable
              />
              <t-button theme="primary" :loading="readLoading" :disabled="busy || !readPath.trim()" @click="doRead">
                读取文件
              </t-button>
            </div>
            <div class="schema-desc">只读操作；单文件上限 256 KiB，超限时服务端会返回可读错误。</div>
          </div>
          <div v-if="readError" class="schema-inline-alert schema-inline-alert--danger" role="alert">
            <error-circle-icon class="schema-alert-icon" />
            <span class="min-w-0">{{ readError }}</span>
          </div>
          <div v-if="hasRead" class="schema-file-preview">
            <div class="schema-file-preview-head">
              <span class="schema-file-preview-title">已读取：<code class="schema-inline-code">{{ readLoadedPath }}</code></span>
              <span class="schema-desc">{{ formatBytes(textByteLength(readContent)) }}</span>
            </div>
            <pre class="schema-code-block schema-read-pre" aria-label="文件内容">{{ readContent || '（空文件）' }}</pre>
          </div>
        </template>

        <!-- write -->
        <template v-else-if="op === 'write'">
          <div class="schema-field">
            <label class="schema-label" for="schema-file-write-path">目标文件路径（相对根目录）</label>
            <t-input
              id="schema-file-write-path"
              v-model="writePath"
              placeholder="例如 config.yml 或 sub/config.yml"
              :disabled="busy"
              clearable
            />
          </div>
          <div class="schema-field">
            <label class="schema-label" for="schema-file-write-content">文件内容（UTF-8 文本）</label>
            <t-textarea
              id="schema-file-write-content"
              v-model="writeContent"
              :autosize="{ minRows: 8, maxRows: 16 }"
              placeholder="输入要写入的文本内容"
              :disabled="busy"
            />
          </div>
          <div class="schema-form-foot">
            <span class="schema-desc" :class="{ 'schema-field-error': writeTooLarge }">
              父目录需已存在；目标已存在时将被覆盖。当前内容 {{ formatBytes(writeBytes) }} / 256 KiB。
            </span>
            <t-button theme="primary" :disabled="busy || !writePath.trim() || writeTooLarge" @click="prepareWrite">保存文件…</t-button>
          </div>
        </template>

        <!-- upload -->
        <template v-else-if="op === 'upload'">
          <div class="schema-field">
            <label class="schema-label" for="schema-file-upload-file">选择本地文件（≤ 256 KiB）</label>
            <input
              id="schema-file-upload-file"
              ref="uploadInput"
              type="file"
              class="schema-hidden-input"
              @change="onUploadFileChange"
            />
            <div class="schema-upload-row">
              <t-button variant="outline" :disabled="busy" @click="pickUploadFile">
                <template #icon><folder-open-icon /></template>
                选择文件
              </t-button>
              <span v-if="uploadFile" class="schema-upload-file">{{ uploadFile.name }} · {{ formatBytes(uploadFile.size) }}</span>
              <span v-else class="schema-desc">尚未选择文件</span>
            </div>
            <div v-if="uploadError" class="schema-field-error">{{ uploadError }}</div>
          </div>
          <div class="schema-row">
            <div class="schema-field">
              <label class="schema-label" for="schema-file-upload-dir">目标目录（留空表示根目录）</label>
              <t-input
                id="schema-file-upload-dir"
                v-model="uploadDir"
                placeholder="例如 plugins 或 config/sub"
                :disabled="busy"
                clearable
              />
            </div>
            <div class="schema-field">
              <label class="schema-label" for="schema-file-upload-name">文件名</label>
              <t-input
                id="schema-file-upload-name"
                v-model="uploadName"
                placeholder="例如 config.yml"
                :disabled="busy"
                clearable
              />
            </div>
          </div>
          <div class="schema-form-foot">
            <span class="schema-desc">目标：<code class="schema-inline-code">{{ uploadTarget }}</code>；目标已存在时将被覆盖，父目录需已存在。</span>
            <t-button theme="primary" :disabled="busy || !uploadFile" @click="prepareUpload">
              <template #icon><upload-icon /></template>
              上传文件…
            </t-button>
          </div>
        </template>

        <!-- rename -->
        <template v-else-if="op === 'rename'">
          <div class="schema-field">
            <label class="schema-label" for="schema-file-rename-from">原路径（相对根目录）</label>
            <t-input
              id="schema-file-rename-from"
              v-model="renameFrom"
              placeholder="例如 plugins/old.yml"
              :disabled="busy"
              clearable
            />
          </div>
          <div class="schema-field">
            <label class="schema-label" for="schema-file-rename-to">新路径（相对根目录，含新文件名）</label>
            <t-input
              id="schema-file-rename-to"
              v-model="renameTarget"
              placeholder="例如 plugins/new.yml"
              :disabled="busy"
              clearable
            />
          </div>
          <div class="schema-form-foot">
            <span class="schema-desc">目标已存在时会报错且不会覆盖；父目录需已存在。</span>
            <t-button theme="primary" :disabled="busy || !renameFrom.trim() || !renameTarget.trim()" @click="prepareRename">
              重命名…
            </t-button>
          </div>
        </template>

        <!-- delete -->
        <template v-else-if="op === 'delete'">
          <div class="schema-inline-alert schema-inline-alert--danger" role="note">
            <error-circle-icon class="schema-alert-icon" />
            <div class="min-w-0">
              <div class="font-bold">危险操作：删除后不可恢复</div>
              <div>目录会被递归删除；请务必核对下方路径后再继续。</div>
            </div>
          </div>
          <div class="schema-field">
            <label class="schema-label" for="schema-file-delete-path">要删除的路径（相对根目录）</label>
            <t-input
              id="schema-file-delete-path"
              v-model="deletePath"
              placeholder="例如 plugins/old-plugin"
              :disabled="busy"
              clearable
            />
          </div>
          <div class="schema-form-foot">
            <span class="schema-desc">点击后将先展示目标路径并要求确认，两次核对后才会调用服务端删除。</span>
            <t-button theme="danger" :disabled="busy || !deletePath.trim()" @click="prepareDelete">删除…</t-button>
          </div>
        </template>

        <!-- mkdir -->
        <template v-else-if="op === 'mkdir'">
          <div class="schema-field">
            <label class="schema-label" for="schema-file-mkdir-path">新目录路径（相对根目录）</label>
            <t-input
              id="schema-file-mkdir-path"
              v-model="mkdirPath"
              placeholder="例如 plugins/my-plugin"
              :disabled="busy"
              clearable
            />
            <div class="schema-desc">父目录必须已存在；目标目录已存在时服务端会报错。</div>
          </div>
          <div class="schema-form-foot">
            <span class="schema-desc">只创建一层新目录，不会递归创建父目录。</span>
            <t-button theme="primary" :disabled="busy || !mkdirPath.trim()" @click="prepareMkdir">创建目录…</t-button>
          </div>
        </template>

        <!-- download -->
        <template v-else-if="op === 'download'">
          <div class="schema-field">
            <label class="schema-label" for="schema-file-download-path">文件路径（相对根目录）</label>
            <t-input
              id="schema-file-download-path"
              v-model="downloadPath"
              placeholder="例如 config.yml"
              :disabled="busy"
              clearable
            />
            <div class="schema-desc">服务端读取后以 base64 返回（≤256 KiB），前端解码并保存到浏览器下载目录。</div>
          </div>
          <div class="schema-form-foot">
            <span class="schema-desc">点击后将先确认路径，再读取并下载；不会修改服务端文件。</span>
            <t-button theme="primary" :disabled="busy || !downloadPath.trim()" @click="prepareDownload">下载文件…</t-button>
          </div>
        </template>
      </template>
    </div>

    <template #footer>
      <div class="schema-dialog-footer">
        <t-button v-if="confirmPlan" variant="outline" :disabled="busy" @click="cancelConfirm">
          <template #icon><rollback-icon /></template>
          返回修改
        </t-button>
        <t-button v-else variant="outline" :disabled="busy" @click="close">关闭</t-button>
        <t-button
          v-if="confirmPlan"
          :theme="confirmPlan.danger ? 'danger' : 'primary'"
          :loading="busy"
          :disabled="busy || (confirmPlan.requireAck && !confirmAck)"
          @click="confirmCurrent"
        >
          {{ confirmPlan.confirmText || '确认执行' }}
        </t-button>
      </div>
    </template>
  </t-dialog>
</template>

<style scoped>
@unocss;

.schema-file-dialog {
  min-width: 0;
  max-height: min(60vh, 500px);
  overflow-y: auto;
  padding-right: 2px;
}

.schema-dialog-header {
  display: flex;
  align-items: center;
  gap: 8px;
  min-width: 0;
}

.schema-dialog-header-title {
  min-width: 0;
  overflow-wrap: anywhere;
}

.schema-path-panel {
  display: flex;
  flex-direction: column;
  gap: 5px;
  padding: 10px 12px;
  border: 1px solid var(--td-component-border);
  border-radius: 12px;
  background: var(--td-bg-color-secondarycontainer);
  min-width: 0;
}

.schema-path-row {
  display: flex;
  align-items: baseline;
  gap: 10px;
  font-size: 12px;
  line-height: 1.55;
  min-width: 0;
}

.schema-path-row--path {
  align-items: flex-start;
}

.schema-path-key {
  flex: none;
  width: 60px;
  color: var(--td-text-color-placeholder);
}

.schema-path-val {
  min-width: 0;
  color: var(--td-text-color-primary);
  overflow-wrap: anywhere;
}

.schema-path-code {
  min-width: 0;
  flex: 1;
  font-family: ui-monospace, SFMono-Regular, Menlo, Consolas, 'Liberation Mono', monospace;
  font-size: 12px;
  line-height: 1.55;
  color: var(--td-text-color-primary);
  overflow-wrap: anywhere;
  word-break: break-word;
}

.schema-path-code--strong {
  display: block;
  padding: 6px 8px;
  border-radius: 8px;
  border: 1px solid var(--td-component-border);
  background: var(--td-bg-color-container);
  font-weight: 600;
}

.schema-path-note {
  display: flex;
  align-items: flex-start;
  gap: 6px;
  margin-top: 2px;
  padding-top: 6px;
  border-top: 1px dashed var(--td-component-border);
  font-size: 11px;
  line-height: 1.55;
  color: var(--td-text-color-secondary);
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

.schema-inline-alert--success {
  color: var(--td-success-color);
  border-color: var(--td-success-color);
  background: var(--td-bg-color-secondarycontainer);
}

.schema-alert-icon {
  flex: none;
  margin-top: 2px;
  font-size: 16px;
  color: currentColor;
  opacity: 0.9;
}

.schema-confirm-card {
  display: flex;
  flex-direction: column;
  gap: 10px;
  padding: 12px;
  border: 1px solid var(--td-component-border);
  border-radius: 12px;
  background: var(--td-bg-color-secondarycontainer);
  min-width: 0;
}

.schema-confirm-card--danger {
  border-color: var(--td-error-color);
}

.schema-confirm-title {
  display: flex;
  align-items: center;
  gap: 6px;
  font-size: 14px;
  font-weight: 700;
  color: var(--td-text-color-primary);
}

.schema-confirm-card--danger .schema-confirm-title {
  color: var(--td-error-color);
}

.schema-confirm-path {
  display: flex;
  flex-direction: column;
  gap: 4px;
  min-width: 0;
}

.schema-confirm-path-key {
  font-size: 12px;
  color: var(--td-text-color-secondary);
}

.schema-confirm-details {
  margin: 0;
  padding-left: 18px;
  display: flex;
  flex-direction: column;
  gap: 3px;
  font-size: 12px;
  line-height: 1.55;
  color: var(--td-text-color-secondary);
  overflow-wrap: anywhere;
}

.schema-list-toolbar {
  display: flex;
  flex-direction: column;
  gap: 8px;
  min-width: 0;
}

.schema-breadcrumb {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 2px;
  min-width: 0;
}

.schema-breadcrumb-btn {
  padding: 3px 7px;
  border: 0;
  border-radius: 6px;
  background: transparent;
  color: var(--color-primary, var(--td-brand-color));
  font: inherit;
  font-size: 12px;
  line-height: 1.5;
  cursor: pointer;
  max-width: 100%;
  overflow-wrap: anywhere;
  text-align: left;
}

.schema-breadcrumb-btn:hover:not(:disabled) {
  background: var(--td-bg-color-secondarycontainer);
}

.schema-breadcrumb-btn:focus-visible {
  outline: 2px solid var(--color-primary, var(--td-brand-color));
  outline-offset: 1px;
}

.schema-breadcrumb-btn:disabled {
  cursor: default;
  opacity: 0.6;
}

.schema-breadcrumb-btn--current {
  color: var(--td-text-color-primary);
  font-weight: 600;
}

.schema-breadcrumb-sep {
  color: var(--td-text-color-placeholder);
  font-size: 12px;
}

.schema-list-toolbar-actions {
  display: flex;
  flex-wrap: wrap;
  gap: 8px;
}

.schema-list-state {
  display: flex;
  flex-direction: column;
  align-items: center;
  justify-content: center;
  gap: 8px;
  padding: 26px 14px;
  border: 1px dashed var(--td-component-border);
  border-radius: 12px;
  background: var(--td-bg-color-secondarycontainer);
  color: var(--td-text-color-secondary);
  font-size: 13px;
  text-align: center;
}

.schema-empty-icon {
  font-size: 24px;
  opacity: 0.7;
}

.schema-file-list {
  display: flex;
  flex-direction: column;
  border: 1px solid var(--td-component-border);
  border-radius: 12px;
  overflow: hidden;
  max-height: 300px;
  overflow-y: auto;
  min-width: 0;
}

.schema-file-row {
  display: flex;
  align-items: center;
  gap: 8px;
  width: 100%;
  min-height: 42px;
  padding: 8px 10px;
  border: 0;
  border-bottom: 1px solid var(--td-component-border);
  background: transparent;
  color: var(--td-text-color-primary);
  font: inherit;
  font-size: 13px;
  text-align: left;
  cursor: default;
  min-width: 0;
}

.schema-file-row:last-child {
  border-bottom: 0;
}

.schema-file-row--dir {
  cursor: pointer;
}

.schema-file-row--dir:hover:not(:disabled) {
  background: var(--td-bg-color-secondarycontainer);
}

.schema-file-row:focus-visible {
  outline: 2px solid var(--color-primary, var(--td-brand-color));
  outline-offset: -2px;
}

.schema-file-row:disabled {
  opacity: 1;
}

.schema-file-icon {
  flex: none;
  font-size: 16px;
  color: var(--td-text-color-secondary);
}

.schema-file-icon--dir {
  color: var(--color-primary, var(--td-brand-color));
}

.schema-file-name {
  min-width: 0;
  flex: 1;
  overflow-wrap: anywhere;
  word-break: break-word;
}

.schema-file-kind {
  flex: none;
  font-size: 11px;
  color: var(--td-text-color-placeholder);
}

.schema-file-arrow {
  flex: none;
  font-size: 15px;
  color: var(--td-text-color-placeholder);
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

.schema-inline-form {
  display: flex;
  flex-direction: column;
  gap: 8px;
  min-width: 0;
}

@media (min-width: 520px) {
  .schema-inline-form {
    flex-direction: row;
    align-items: center;
  }
}

.schema-upload-row {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 8px;
  min-width: 0;
}

.schema-upload-file {
  font-size: 12px;
  color: var(--td-text-color-primary);
  overflow-wrap: anywhere;
}

.schema-hidden-input {
  position: absolute;
  width: 1px;
  height: 1px;
  padding: 0;
  margin: -1px;
  overflow: hidden;
  clip: rect(0, 0, 0, 0);
  white-space: nowrap;
  border: 0;
}

.schema-form-foot {
  display: flex;
  flex-direction: column;
  gap: 8px;
  align-items: stretch;
  min-width: 0;
}

@media (min-width: 520px) {
  .schema-form-foot {
    flex-direction: row;
    align-items: center;
    justify-content: space-between;
  }
}

.schema-file-preview {
  display: flex;
  flex-direction: column;
  gap: 6px;
  min-width: 0;
}

.schema-file-preview-head {
  display: flex;
  flex-wrap: wrap;
  align-items: baseline;
  justify-content: space-between;
  gap: 8px;
  min-width: 0;
}

.schema-file-preview-title {
  font-size: 12px;
  font-weight: 600;
  color: var(--td-text-color-primary);
  overflow-wrap: anywhere;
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

.schema-read-pre {
  max-height: 280px;
  overflow: auto;
  white-space: pre-wrap;
  word-break: break-word;
}

.schema-field-error {
  font-size: 12px;
  line-height: 1.5;
  color: var(--td-error-color);
}

.schema-desc {
  margin: 0;
  font-size: 12px;
  line-height: 1.55;
  color: var(--td-text-color-secondary);
  overflow-wrap: anywhere;
}

.schema-dialog-footer {
  display: flex;
  flex-wrap: wrap;
  justify-content: flex-end;
  gap: 8px;
}
</style>
