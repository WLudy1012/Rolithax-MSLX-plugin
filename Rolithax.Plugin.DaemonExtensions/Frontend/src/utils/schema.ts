// Rolithax Schema Web 纯函数：规范化、按钮状态、命令参数、文件路径与展示辅助。
// 不依赖 Vue / DOM，可用 Node 原生 TS 支持直接单测。

import type {
  SchemaActionDescriptor,
  SchemaBoundInfo,
  SchemaCapabilities,
  SchemaCatalog,
  SchemaCatalogEntry,
  SchemaCheck,
  SchemaFileActionResponse,
  SchemaFileEntry,
  SchemaFileOperation,
  SchemaFileResult,
  SchemaHostTaskResult,
  SchemaInstalledPlugin,
  SchemaInstalledResponse,
  SchemaInstance,
  SchemaInstancesResponse,
  SchemaNode,
  SchemaPanelResponse,
  SchemaPreflightResponse,
  SchemaRuntimeInfo,
  SchemaSnapshot,
  SchemaSourceList,
} from '../api/model/schema';

export const SCHEMA_WEB_BASE = '/api/plugin/mslx-plugin-rolithax/schema/web';
export const SCHEMA_MEDIA_BASE = `${SCHEMA_WEB_BASE}/media`;
export const SCHEMA_COMMAND_PARAM_MAX = 128;
export const SCHEMA_IMPORT_LIMIT_BYTES = 128 * 1024 * 1024;
export const SCHEMA_FILE_TRANSFER_LIMIT_BYTES = 256 * 1024;
export const SCHEMA_COMMAND_PARAM_RE = /\{([a-z][a-z0-9-]{0,63})\}/g;

export const FILE_OPERATIONS: SchemaFileOperation[] = [
  'list',
  'read',
  'write',
  'upload',
  'download',
  'rename',
  'delete',
  'mkdir',
];

export const FILE_OPERATION_LABELS: Record<string, string> = {
  list: '浏览目录',
  read: '读取文件',
  write: '写入文本',
  upload: '上传文件',
  download: '下载文件',
  rename: '重命名',
  delete: '删除',
  mkdir: '新建目录',
};

export const FILE_ROOT_LABELS: Record<string, string> = {
  instance: '实例目录',
  minecraft: '服务端目录',
  mods: 'mods 目录',
  plugins: 'plugins 目录',
  'mcdr-config': 'MCDR 配置目录',
  'mcdr-plugins': 'MCDR 插件目录',
};

export const FILE_ROOT_OPTIONS = ['instance', 'minecraft', 'mods', 'plugins', 'mcdr-config', 'mcdr-plugins'];

export const DEFAULT_PLUGIN_SOURCE = 'https://github.com/WLudy1012/rolithax-schema-plugins';

// ---------------------------------------------------------------------------
// 基础判断与规范化
// ---------------------------------------------------------------------------

export function isRecord(value: unknown): value is Record<string, any> {
  return typeof value === 'object' && value !== null && !Array.isArray(value);
}

export function own(obj: object | null | undefined, key: string): boolean {
  return !!obj && Object.prototype.hasOwnProperty.call(obj, key);
}

export function asString(value: unknown, fallback = ''): string {
  if (typeof value === 'string') return value;
  if (typeof value === 'number' || typeof value === 'boolean') return String(value);
  return fallback;
}

export function asNullableString(value: unknown): string | null {
  if (value == null) return null;
  if (typeof value === 'string') return value;
  if (typeof value === 'number' || typeof value === 'boolean') return String(value);
  return null;
}

export function asStringArray(value: unknown): string[] {
  return Array.isArray(value) ? value.filter((item): item is string => typeof item === 'string') : [];
}

export function asFiniteNumber(value: unknown, fallback = 0): number {
  if (typeof value === 'number' && Number.isFinite(value)) return value;
  if (typeof value === 'string' && value.trim() !== '' && Number.isFinite(Number(value))) return Number(value);
  return fallback;
}

export function normalizeNodes(raw: unknown): SchemaNode[] {
  if (!Array.isArray(raw)) return [];
  const result: SchemaNode[] = [];
  raw.forEach((item, index) => {
    if (!isRecord(item) || typeof item.kind !== 'string' || !item.kind) return;
    const kind = item.kind;
    const id = typeof item.id === 'string' && item.id ? item.id : `${kind}-${index}`;
    result.push({
      id,
      kind,
      label: asString(item.label) || kind,
      children: normalizeNodes(item.children),
      field: typeof item.field === 'string' && item.field ? item.field : null,
      action: typeof item.action === 'string' && item.action ? item.action : null,
      description: typeof item.description === 'string' ? item.description : null,
      tone: typeof item.tone === 'string' && item.tone ? item.tone : null,
      unit: typeof item.unit === 'string' ? item.unit : null,
      placeholder: typeof item.placeholder === 'string' ? item.placeholder : null,
      asset: typeof item.asset === 'string' && item.asset ? item.asset : null,
      value: item.value == null ? null : asString(item.value),
    });
  });
  return result;
}

export function normalizeSnapshot(raw: unknown): SchemaSnapshot | null {
  if (!isRecord(raw) || !Array.isArray(raw.nodes)) return null;
  const values: Record<string, string> = {};
  if (isRecord(raw.values)) {
    for (const [key, value] of Object.entries(raw.values)) {
      if (typeof value === 'string') values[key] = value;
      else if (typeof value === 'number' || typeof value === 'boolean') values[key] = String(value);
    }
  }
  const evidence: Record<string, string> = {};
  if (isRecord(raw.evidence)) {
    for (const [key, value] of Object.entries(raw.evidence)) {
      if (typeof value === 'string') evidence[key] = value;
      else if (value != null) evidence[key] = asString(value);
    }
  }
  return {
    revision: asFiniteNumber(raw.revision, 0),
    packageRevision: asFiniteNumber(raw.packageRevision, 0),
    pluginId: asString(raw.pluginId),
    title: asString(raw.title) || '控制台面板',
    stale: raw.stale === true,
    nodes: normalizeNodes(raw.nodes),
    values,
    evidence,
    budget: isRecord(raw.budget) ? raw.budget : null,
  };
}

export function normalizeCommandMap(raw: unknown): Record<string, string> {
  const result: Record<string, string> = {};
  if (!isRecord(raw)) return result;
  for (const [key, value] of Object.entries(raw)) {
    if (typeof value === 'string') result[key] = value;
    else if (isRecord(value) && typeof value.text === 'string') result[key] = value.text;
  }
  return result;
}

export function normalizeActionMap(raw: unknown): Record<string, SchemaActionDescriptor> {
  const result: Record<string, SchemaActionDescriptor> = {};
  if (!isRecord(raw)) return result;
  for (const [key, value] of Object.entries(raw)) {
    if (isRecord(value) && typeof value.kind === 'string') {
      result[key] = { ...value, kind: value.kind };
    }
  }
  return result;
}

export function normalizeBound(raw: unknown): SchemaBoundInfo | null {
  if (!isRecord(raw)) return null;
  const pluginId = asString(raw.pluginId) || asString(raw.id);
  if (!pluginId) return null;
  return {
    pluginId,
    name: asNullableString(raw.name),
    version: asNullableString(raw.version),
    digest: asNullableString(raw.digest),
    grants: asStringArray(raw.grants),
    commands: normalizeCommandMap(raw.commands),
    actions: normalizeActionMap(raw.actions),
  };
}

export function normalizeChecks(raw: unknown): SchemaCheck[] {
  if (!Array.isArray(raw)) return [];
  const result: SchemaCheck[] = [];
  for (const item of raw) {
    if (!isRecord(item)) continue;
    const id = asString(item.id);
    const label = asNullableString(item.label);
    const kind = asString(item.kind);
    if (!id && !label && !kind) continue;
    result.push({
      kind,
      id,
      version: asNullableString(item.version),
      status: asString(item.status) || 'unknown',
      detected: asNullableString(item.detected),
      label,
    });
  }
  return result;
}

export function normalizeRuntime(raw: unknown): SchemaRuntimeInfo | null {
  if (!isRecord(raw)) return null;
  return {
    ...raw,
    available: raw.available !== false,
    engineVersion: asNullableString(raw.engineVersion),
    maxLogBatch: typeof raw.maxLogBatch === 'number' ? raw.maxLogBatch : null,
  };
}

export function normalizePanel(raw: unknown): SchemaPanelResponse {
  const data = isRecord(raw) ? raw : {};
  return {
    bound: normalizeBound(data.bound),
    builtin: data.builtin === true,
    snapshot: normalizeSnapshot(data.snapshot),
    preflight: normalizeChecks(data.preflight),
    compatibility: typeof data.compatibility === 'string' && data.compatibility.trim() ? data.compatibility : null,
    runtime: normalizeRuntime(data.runtime),
    budget: isRecord(data.budget) ? data.budget : null,
  };
}

export function normalizePreflight(raw: unknown): SchemaPreflightResponse {
  const data = isRecord(raw) ? raw : {};
  const pluginRaw = isRecord(data.plugin) ? data.plugin : {};
  return {
    plugin: {
      id: asString(pluginRaw.id),
      name: asNullableString(pluginRaw.name),
      version: asNullableString(pluginRaw.version),
      digest: asNullableString(pluginRaw.digest),
    },
    commands: normalizeCommandMap(data.commands),
    actions: normalizeActionMap(data.actions),
    checks: normalizeChecks(data.checks),
  };
}

export function normalizeCapabilities(raw: unknown): SchemaCapabilities {
  const data = isRecord(raw) ? raw : {};
  return {
    schemaRuntime: data.schemaRuntime === true,
    engineVersion: asNullableString(data.engineVersion),
    platform: asNullableString(data.platform),
    maxLogBatch: typeof data.maxLogBatch === 'number' ? data.maxLogBatch : null,
    features: asStringArray(data.features),
    nativeAvailable: typeof data.nativeAvailable === 'boolean' ? data.nativeAvailable : null,
    message: asNullableString(data.message),
  };
}

export function normalizeSources(raw: unknown): SchemaSourceList {
  const data = isRecord(raw) ? raw : {};
  const sources = asStringArray(data.sources).map((item) => item.trim()).filter(Boolean);
  return { sources };
}

function normalizeInstalledItem(raw: unknown): SchemaInstalledPlugin | null {
  if (!isRecord(raw)) return null;
  const id = asString(raw.id);
  if (!id) return null;
  return {
    id,
    name: asNullableString(raw.name),
    version: asNullableString(raw.version),
    description: asNullableString(raw.description),
    engine: asNullableString(raw.engine),
    sdkVersion: raw.sdkVersion == null ? null : (raw.sdkVersion as number | string),
    authors: asStringArray(raw.authors),
    license: asNullableString(raw.license),
    homepage: asNullableString(raw.homepage),
    digest: asString(raw.digest),
    source: asNullableString(raw.source),
    revision: asNullableString(raw.revision),
    iconAssetId: asNullableString(raw.iconAssetId),
    iconUrl: asNullableString(raw.iconUrl),
  };
}

export function normalizeInstalled(raw: unknown): SchemaInstalledResponse {
  const data = isRecord(raw) ? raw : {};
  const list = Array.isArray(data.installed) ? data.installed : [];
  const installed: SchemaInstalledPlugin[] = [];
  for (const item of list) {
    const normalized = normalizeInstalledItem(item);
    if (normalized) installed.push(normalized);
  }
  return { installed };
}

function normalizeCatalogEntry(raw: unknown): SchemaCatalogEntry | null {
  if (!isRecord(raw)) return null;
  const id = asString(raw.id);
  if (!id) return null;
  return {
    id,
    name: asNullableString(raw.name),
    version: asNullableString(raw.version),
    description: asNullableString(raw.description),
    engine: asNullableString(raw.engine),
    sdkVersion: raw.sdkVersion == null ? null : (raw.sdkVersion as number | string),
    authors: asStringArray(raw.authors),
    license: asNullableString(raw.license),
    homepage: asNullableString(raw.homepage),
    compatibility: raw.compatibility ?? null,
    installed: raw.installed === true,
    installedDigest: asNullableString(raw.installedDigest),
    iconAssetId: asNullableString(raw.iconAssetId),
    iconUrl: asNullableString(raw.iconUrl),
  };
}

export function normalizeCatalog(raw: unknown): SchemaCatalog {
  const data = isRecord(raw) ? raw : {};
  const entries: SchemaCatalogEntry[] = [];
  if (Array.isArray(data.entries)) {
    for (const item of data.entries) {
      const normalized = normalizeCatalogEntry(item);
      if (normalized) entries.push(normalized);
    }
  }
  return {
    source: asString(data.source),
    revision: asNullableString(data.revision),
    name: asNullableString(data.name),
    description: asNullableString(data.description),
    entries,
  };
}

export function normalizeInstances(raw: unknown): SchemaInstancesResponse {
  const data = isRecord(raw) ? raw : {};
  const list = Array.isArray(data.instances) ? data.instances : [];
  const instances: SchemaInstance[] = [];
  for (const item of list) {
    if (!isRecord(item)) continue;
    const id = asFiniteNumber(item.id, NaN);
    if (!Number.isFinite(id)) continue;
    instances.push({
      id,
      name: asNullableString(item.name) || `实例 #${id}`,
      core: asNullableString(item.core) || '',
      running: item.running === true,
    });
  }
  return { instances };
}

export function normalizeHostTaskResult(raw: unknown): SchemaHostTaskResult {
  const data = isRecord(raw) ? raw : {};
  return {
    status: asString(data.status) || 'failed',
    summary: asNullableString(data.summary),
    exitCode: data.exitCode == null ? '' : asString(data.exitCode),
    output: data.output == null ? '' : asString(data.output),
    truncated: data.truncated === true,
    snapshot: normalizeSnapshot(data.snapshot),
  };
}

function normalizeFileEntries(raw: unknown): SchemaFileEntry[] {
  if (!Array.isArray(raw)) return [];
  const result: SchemaFileEntry[] = [];
  for (const item of raw) {
    if (!isRecord(item)) continue;
    const name = asString(item.name);
    if (!name) continue;
    result.push({ name, isDirectory: item.isDirectory === true });
  }
  return result;
}

export function normalizeFileResult(raw: unknown): SchemaFileResult {
  if (typeof raw === 'string') return { content: raw };
  if (!isRecord(raw)) return {};
  const result: SchemaFileResult = {};
  if (Array.isArray(raw.entries)) result.entries = normalizeFileEntries(raw.entries);
  if (typeof raw.content === 'string') result.content = raw.content;
  if (typeof raw.contentBase64 === 'string') result.contentBase64 = raw.contentBase64;
  if (typeof raw.name === 'string') result.name = raw.name;
  if (typeof raw.size === 'number' && Number.isFinite(raw.size)) result.size = raw.size;
  return result;
}

export function normalizeFileActionResponse(raw: unknown): SchemaFileActionResponse {
  const data = isRecord(raw) ? raw : {};
  return {
    snapshot: normalizeSnapshot(data.snapshot),
    result: data.result === undefined || data.result === null ? null : normalizeFileResult(data.result),
  };
}

// ---------------------------------------------------------------------------
// 错误信息
// ---------------------------------------------------------------------------

export interface SchemaErrorInfo {
  message: string;
  status: number;
  conflict: boolean;
}

const STATUS_MESSAGES: Record<number, string> = {
  400: '请求参数无效',
  401: '登录状态已失效，请重新登录',
  403: '没有权限执行此操作',
  404: '请求的资源不存在',
  409: '操作冲突，请刷新后重试',
  413: '内容超出大小限制',
  429: '操作过于频繁，请稍后重试',
  500: '服务端内部错误',
  501: 'Schema 运行时不可用',
  502: '上游服务暂时不可用',
  503: '服务暂时不可用',
};

export function httpStatusMessage(status: number): string {
  return STATUS_MESSAGES[status] || (status > 0 ? `请求失败（HTTP ${status}）` : '网络异常，请检查连接后重试');
}

export function getSchemaErrorInfo(error: unknown, fallback = '操作失败'): SchemaErrorInfo {
  if (isRecord(error) || error instanceof Error) {
    const e = error as any;
    const status =
      typeof e.status === 'number' && e.status > 0
        ? e.status
        : typeof e.response?.status === 'number' && e.response.status > 0
          ? e.response.status
          : typeof e.code === 'number' && e.code >= 400
            ? e.code
            : 0;
    let message = '';
    if (typeof e.message === 'string' && e.message.trim()) message = e.message.trim();
    if ((!message || message === '[object Object]') && typeof e.response?.data?.message === 'string') {
      message = e.response.data.message.trim();
    }
    if ((!message || message === '[object Object]') && typeof e.msg === 'string') message = e.msg.trim();
    if (!message) message = fallback;
    return { message, status, conflict: status === 409 };
  }
  if (typeof error === 'string' && error.trim()) return { message: error.trim(), status: 0, conflict: false };
  return { message: fallback, status: 0, conflict: false };
}

export function errorMessage(error: unknown, fallback = '操作失败'): string {
  return getSchemaErrorInfo(error, fallback).message;
}

// ---------------------------------------------------------------------------
// 展示辅助
// ---------------------------------------------------------------------------

export type SchemaToneKind = 'primary' | 'success' | 'warning' | 'danger' | 'neutral';

export function toneKind(tone?: string | null): SchemaToneKind {
  switch ((tone || '').toLowerCase()) {
    case 'danger':
    case 'error':
      return 'danger';
    case 'warning':
      return 'warning';
    case 'success':
    case 'ok':
      return 'success';
    case 'neutral':
      return 'neutral';
    default:
      return 'primary';
  }
}

export function toneTagTheme(tone?: string | null): 'primary' | 'success' | 'warning' | 'danger' | 'default' {
  const kind = toneKind(tone);
  return kind === 'neutral' ? 'default' : kind;
}

export function toneButtonTheme(tone?: string | null): 'primary' | 'success' | 'warning' | 'danger' | 'default' {
  const kind = toneKind(tone);
  return kind === 'neutral' ? 'default' : kind;
}

export function resolveDisplayValue(
  node: SchemaNode,
  values: Record<string, string> | null | undefined,
  evidence: Record<string, string> | null | undefined,
): { value: string | null; display: string } {
  const field = node.field || '';
  const raw = field ? values?.[field] : undefined;
  const value = typeof raw === 'string' && raw.trim() !== '' ? raw : null;
  if (value !== null) return { value, display: value };
  if (field && own(evidence, field)) return { value: null, display: '无' };
  return { value: null, display: '等待日志' };
}

export function splitListLines(value: string | null | undefined): string[] {
  if (!value) return [];
  return value
    .split(/\r?\n/)
    .map((line) => line.trim())
    .filter(Boolean);
}

export function parseProgressValue(raw: string | null | undefined): number | null {
  if (typeof raw !== 'string') return null;
  const cleaned = raw.trim().replace(/%$/, '').trim();
  if (!cleaned) return null;
  const parsed = Number(cleaned);
  if (!Number.isFinite(parsed)) return null;
  return Math.min(100, Math.max(0, parsed));
}

export function formatProgressNumber(progress: number): string {
  if (!Number.isFinite(progress)) return '0';
  return String(Math.round(progress * 10) / 10);
}

export function collectEvidenceLabels(nodes: SchemaNode[], labels: Record<string, string> = {}): Record<string, string> {
  for (const node of nodes || []) {
    if (node.kind !== 'field' && node.field) labels[node.field] = node.label;
    if (node.children?.length) collectEvidenceLabels(node.children, labels);
  }
  return labels;
}

export function describeCheckStatus(status?: string | null): {
  label: string;
  theme: 'success' | 'danger' | 'warning';
  hint: string;
} {
  if (status === 'compatible') {
    return { label: '兼容', theme: 'success', hint: '版本与环境检查通过，可以绑定。' };
  }
  if (status === 'incompatible') {
    return { label: '不兼容', theme: 'danger', hint: '存在不兼容项，禁止绑定该插件。' };
  }
  return { label: '无法确认', theme: 'warning', hint: '无法确认实际环境版本，需要明确确认风险后才能绑定。' };
}

export function checkKindLabel(kind?: string | null): string {
  switch (kind) {
    case 'mod':
      return '模组';
    case 'minecraftPlugin':
      return '服务端插件';
    case 'mcdrPlugin':
      return 'MCDR 插件';
    default:
      return kind || '兼容性检查';
  }
}

export function summarizeChecks(checks: SchemaCheck[] | null | undefined): {
  compatible: number;
  incompatible: number;
  unknown: number;
  total: number;
} {
  const result = { compatible: 0, incompatible: 0, unknown: 0, total: 0 };
  for (const check of checks || []) {
    result.total += 1;
    if (check.status === 'compatible') result.compatible += 1;
    else if (check.status === 'incompatible') result.incompatible += 1;
    else result.unknown += 1;
  }
  return result;
}

export function shortDigest(digest?: string | null, length = 12): string {
  const value = String(digest || '');
  if (!value) return '—';
  return value.length > length ? `${value.slice(0, length)}…` : value;
}

export function shortRevision(revision?: string | null, length = 10): string {
  const value = String(revision || '');
  if (!value) return '—';
  return value.length > length ? `${value.slice(0, length)}…` : value;
}

export function prettySource(source?: string | null): string {
  const value = String(source || '').trim();
  if (!value) return '未知来源';
  return value.replace(/^https?:\/\//i, '').replace(/\/+$/, '').replace(/\.git$/i, '');
}

export function formatBytes(bytes: number): string {
  if (!Number.isFinite(bytes) || bytes < 0) return '0 B';
  if (bytes < 1024) return `${bytes} B`;
  if (bytes < 1024 * 1024) return `${(bytes / 1024).toFixed(bytes < 10 * 1024 ? 1 : 0)} KiB`;
  return `${(bytes / (1024 * 1024)).toFixed(2)} MiB`;
}

export function formatClock(timestamp: number | null | undefined): string {
  if (!timestamp || !Number.isFinite(timestamp)) return '—';
  try {
    return new Date(timestamp).toLocaleTimeString('zh-CN', { hour12: false });
  } catch {
    return '—';
  }
}

export function authorsText(authors?: string[] | null): string {
  return (authors || []).filter(Boolean).join('、');
}

export function filterCatalogEntries(entries: SchemaCatalogEntry[], keyword: string): SchemaCatalogEntry[] {
  const terms = String(keyword || '')
    .trim()
    .toLowerCase()
    .split(/\s+/)
    .filter(Boolean);
  if (!terms.length) return entries.slice();
  return entries.filter((entry) => {
    const haystack = [
      entry.id,
      entry.name || '',
      entry.description || '',
      entry.version || '',
      entry.license || '',
      ...(entry.authors || []),
    ]
      .join('\n')
      .toLowerCase();
    return terms.every((term) => haystack.includes(term));
  });
}

export function buildMediaPath(digest?: string | null, asset?: string | null): string {
  const d = String(digest || '').trim();
  const a = String(asset || '').trim();
  if (!d || !a) return '';
  return `${SCHEMA_MEDIA_BASE}/${encodeURIComponent(d)}/${encodeURIComponent(a)}`;
}

export function rootLabel(root?: string | null): string {
  const key = String(root || '');
  const label = FILE_ROOT_LABELS[key];
  return label ? `${label}（${key}）` : key || '未声明根目录';
}

export function operationLabel(operation?: string | null): string {
  const key = String(operation || '');
  return FILE_OPERATION_LABELS[key] || key || '未知操作';
}

export function fullDisplayPath(root?: string | null, path?: string | null): string {
  const r = String(root || '');
  const p = String(path || '').replace(/^\/+|\/+$/g, '');
  if (!r && !p) return '/';
  if (!p) return `${r}/`;
  return `${r}/${p}`;
}

// ---------------------------------------------------------------------------
// 命令参数
// ---------------------------------------------------------------------------

export function extractCommandParams(template: string | null | undefined): string[] {
  const result: string[] = [];
  if (!template) return result;
  const re = new RegExp(SCHEMA_COMMAND_PARAM_RE.source, 'g');
  let match: RegExpExecArray | null = re.exec(template);
  while (match) {
    const param = match[1];
    if (param && !result.includes(param)) result.push(param);
    match = re.exec(template);
  }
  return result;
}

/** 返回空字符串表示合法；规则与原生客户端一致：trim 后非空、≤128、不含空白。 */
export function validateCommandValue(value: string | null | undefined): string {
  const trimmed = String(value ?? '').trim();
  if (!trimmed) return '不能为空';
  if (trimmed.length > SCHEMA_COMMAND_PARAM_MAX) return `不能超过 ${SCHEMA_COMMAND_PARAM_MAX} 个字符`;
  if (/\s/.test(trimmed)) return '不能包含空白字符';
  return '';
}

export function trimCommandValue(value: string | null | undefined): string {
  return String(value ?? '').trim();
}

export interface CommandArgumentBuild {
  params: string[];
  arguments: Record<string, string>;
  errors: Record<string, string>;
}

export function buildCommandArguments(
  template: string | null | undefined,
  values: Record<string, string> | null | undefined,
  draft: Record<string, string> | null | undefined,
): CommandArgumentBuild {
  const params = extractCommandParams(template);
  const args: Record<string, string> = {};
  const errors: Record<string, string> = {};
  for (const param of params) {
    // 必须先读取 draft[param]（即使 key 尚不存在）才能让 Vue 追踪新键；用 hasOwnProperty 短路会漏掉响应依赖。
    const draftValue = draft ? draft[param] : undefined;
    const raw = draftValue !== undefined ? draftValue : values ? (values[param] ?? '') : '';
    const message = validateCommandValue(raw);
    if (message) errors[param] = message;
    args[param] = trimCommandValue(raw);
  }
  return { params, arguments: args, errors };
}

export function prefillCommandArguments(
  template: string | null | undefined,
  values: Record<string, string> | null | undefined,
  draft: Record<string, string> | null | undefined,
): Record<string, string> {
  const params = extractCommandParams(template);
  const result: Record<string, string> = {};
  for (const param of params) {
    const draftValue = draft ? draft[param] : undefined;
    const raw = draftValue !== undefined ? draftValue : values ? (values[param] ?? '') : '';
    result[param] = trimCommandValue(raw);
  }
  return result;
}

// ---------------------------------------------------------------------------
// 按钮状态（授权 / 输入有效性 / revision）
// ---------------------------------------------------------------------------

export interface SchemaButtonInput {
  bound: SchemaBoundInfo | null;
  builtin: boolean;
  revision: number | null;
  editable: boolean;
  busy: boolean;
  values: Record<string, string>;
  draft: Record<string, string>;
}

export interface SchemaButtonResolution {
  actionId: string;
  kind: 'action' | 'command' | 'unknown';
  granted: boolean;
  disabled: boolean;
  reason: string;
  template: string;
  params: string[];
  arguments: Record<string, string>;
  errors: Record<string, string>;
  descriptor: SchemaActionDescriptor | null;
}

export function resolveButtonState(node: SchemaNode, input: SchemaButtonInput): SchemaButtonResolution {
  const actionId = node.action || '';
  const base: SchemaButtonResolution = {
    actionId,
    kind: 'unknown',
    granted: false,
    disabled: true,
    reason: '',
    template: '',
    params: [],
    arguments: {},
    errors: {},
    descriptor: null,
  };
  if (!actionId) return { ...base, reason: '按钮缺少动作标识' };

  const runtimeReason = (): string => {
    if (!input.editable) return 'Schema 运行时不可用，暂时无法操作';
    if (input.revision == null) return '面板版本尚未就绪，请刷新后重试';
    if (input.busy) return '正在执行操作，请稍候';
    return '';
  };

  // 内置 Paper 面板 bound 为 null：所有按钮按命令处理且默认已授权（原生 restore 授予全部命令）。
  if (input.builtin || !input.bound) {
    const reason = runtimeReason();
    return { ...base, kind: 'command', granted: true, disabled: !!reason, reason };
  }

  const bound = input.bound;
  const grants = bound.grants || [];
  if (own(bound.actions, actionId)) {
    const granted = grants.includes(actionId);
    let reason = '';
    if (!granted) reason = '未授权，可重新绑定并勾选授权';
    else reason = runtimeReason();
    return {
      ...base,
      kind: 'action',
      granted,
      descriptor: bound.actions[actionId] || null,
      disabled: !!reason,
      reason,
    };
  }

  if (own(bound.commands, actionId)) {
    const template = bound.commands[actionId] || '';
    const built = buildCommandArguments(template, input.values, input.draft);
    const granted = grants.includes(actionId);
    let reason = '';
    if (!granted) {
      reason = '未授权，可重新绑定并勾选授权';
    } else {
      reason = runtimeReason();
      if (!reason) {
        const invalidParam = built.params.find((param) => built.errors[param]);
        if (invalidParam) reason = `请填写参数 {${invalidParam}}：非空、不超过 ${SCHEMA_COMMAND_PARAM_MAX} 个字符且不含空白`;
      }
    }
    return {
      ...base,
      kind: 'command',
      granted,
      template,
      params: built.params,
      arguments: built.arguments,
      errors: built.errors,
      disabled: !!reason,
      reason,
    };
  }

  return { ...base, reason: '未知操作，插件可能已更新，请刷新面板或重新绑定' };
}

// ---------------------------------------------------------------------------
// 文件路径安全校验
// ---------------------------------------------------------------------------

const WINDOWS_RESERVED_RE = /^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])$/i;
const CONTROL_RE = /[\u0000-\u001f\u007f]/;

/** 校验相对路径；与后端一致地拒绝绝对路径、反斜杠、盘符/冒号、..、控制字符与 Windows 保留名。 */
export function isSafeRelativePath(path: string, options: { allowEmpty?: boolean } = {}): boolean {
  if (typeof path !== 'string') return false;
  if (path === '') return options.allowEmpty === true;
  if (path.length > 1024) return false;
  if (CONTROL_RE.test(path)) return false;
  if (path.startsWith('/') || path.includes('\\') || path.includes(':')) return false;
  const segments = path.split('/');
  for (const segment of segments) {
    if (!segment || segment === '.' || segment === '..') return false;
    if (WINDOWS_RESERVED_RE.test(segment.replace(/\.[^.]*$/, ''))) return false;
  }
  return true;
}

export function validateSafeRelativePath(path: string, options: { allowEmpty?: boolean; label?: string } = {}): string {
  const label = options.label || '路径';
  const value = typeof path === 'string' ? path : '';
  if (value === '') return options.allowEmpty ? '' : `${label}不能为空`;
  if (value.length > 1024) return `${label}过长（最多 1024 个字符）`;
  if (CONTROL_RE.test(value)) return `${label}不能包含控制字符`;
  if (value.startsWith('/') || value.startsWith('\\')) return `${label}必须是相对路径，不能以斜杠开头`;
  if (value.includes('\\')) return `${label}不能包含反斜杠，请使用 /`;
  if (value.includes(':')) return `${label}不能包含冒号或盘符`;
  const segments = value.split('/');
  if (segments.some((segment) => segment === '')) return `${label}不能包含空路径段或结尾斜杠`;
  if (segments.some((segment) => segment === '.' || segment === '..')) return `${label}不能包含 . 或 .. 路径段`;
  for (const segment of segments) {
    if (WINDOWS_RESERVED_RE.test(segment.replace(/\.[^.]*$/, ''))) return `${label}不能包含系统保留名称`;
    if (/[<>"|?*]/.test(segment)) return `${label}不能包含 < > " | ? * 等非法字符`;
  }
  return '';
}

export function validateSingleName(name: string): string {
  const value = typeof name === 'string' ? name : '';
  if (!value) return '文件名不能为空';
  const message = validateSafeRelativePath(value, { allowEmpty: false, label: '文件名' });
  if (message) return message;
  if (value.includes('/')) return '文件名不能包含 /';
  return '';
}

export function joinRelativePath(dir: string, name: string): string {
  const base = String(dir || '').replace(/\/+$/g, '');
  const child = String(name || '').replace(/^\/+/g, '');
  if (!base) return child;
  if (!child) return base;
  return `${base}/${child}`;
}

export function parentRelativePath(path: string): string {
  const value = String(path || '').replace(/\/+$/g, '');
  if (!value) return '';
  const index = value.lastIndexOf('/');
  return index <= 0 ? '' : value.slice(0, index);
}

export function baseName(path: string): string {
  const value = String(path || '').replace(/\/+$/g, '');
  if (!value) return '';
  const index = value.lastIndexOf('/');
  return index >= 0 ? value.slice(index + 1) : value;
}

// ---------------------------------------------------------------------------
// base64 / 字节
// ---------------------------------------------------------------------------

export function decodeBase64ToBytes(input: string): Uint8Array {
  const clean = String(input || '')
    .replace(/^data:[^,]*,/i, '')
    .replace(/\s+/g, '');
  if (!clean) return new Uint8Array(0);
  const binary = atob(clean);
  const bytes = new Uint8Array(binary.length);
  for (let i = 0; i < binary.length; i += 1) bytes[i] = binary.charCodeAt(i);
  return bytes;
}

export function bytesToBase64(bytes: Uint8Array): string {
  let binary = '';
  const chunk = 0x8000;
  for (let i = 0; i < bytes.length; i += chunk) {
    binary += String.fromCharCode(...bytes.subarray(i, i + chunk));
  }
  return btoa(binary);
}

export function textByteLength(text: string): number {
  if (typeof TextEncoder !== 'undefined') return new TextEncoder().encode(text).length;
  return new Blob([text]).size;
}
