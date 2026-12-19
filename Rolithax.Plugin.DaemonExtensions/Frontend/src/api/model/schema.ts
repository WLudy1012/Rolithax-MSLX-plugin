// Rolithax Schema Web API 模型。字段以 docs/schema-web-api.md 与后端实际响应为准，
// 可选/可空字段用宽类型表达，避免后端小版本字段增减导致页面崩溃。

export type SchemaTone = 'primary' | 'success' | 'warning' | 'danger' | 'error' | 'neutral' | 'info' | string;

export type SchemaNodeKind =
  | 'section'
  | 'row'
  | 'expander'
  | 'tabs'
  | 'tab'
  | 'text'
  | 'status'
  | 'badge'
  | 'metric'
  | 'progress'
  | 'list'
  | 'field'
  | 'toggle'
  | 'select'
  | 'option'
  | 'button'
  | 'divider'
  | 'image'
  | 'video';

export interface SchemaNode {
  id: string;
  kind: SchemaNodeKind | string;
  label: string;
  children?: SchemaNode[];
  field?: string | null;
  action?: string | null;
  description?: string | null;
  tone?: string | null;
  unit?: string | null;
  placeholder?: string | null;
  asset?: string | null;
  value?: string | null;
}

export interface SchemaSnapshot {
  revision: number;
  packageRevision: number;
  pluginId: string;
  title: string;
  stale: boolean;
  nodes: SchemaNode[];
  values: Record<string, string>;
  evidence: Record<string, string>;
  /** 预留：后端如返回预算类信息，前端以只读折叠区展示。 */
  budget?: Record<string, unknown> | null;
}

export interface SchemaCapabilities {
  schemaRuntime: boolean;
  engineVersion?: string | null;
  platform?: string | null;
  maxLogBatch?: number | null;
  features?: string[];
  nativeAvailable?: boolean | null;
  message?: string | null;
}

export interface SchemaSourceList {
  sources: string[];
}

export interface SchemaCatalogEntry {
  id: string;
  name?: string | null;
  version?: string | null;
  description?: string | null;
  engine?: string | null;
  sdkVersion?: number | string | null;
  authors?: string[];
  license?: string | null;
  homepage?: string | null;
  compatibility?: unknown;
  installed?: boolean;
  installedDigest?: string | null;
  iconAssetId?: string | null;
  iconUrl?: string | null;
}

export interface SchemaCatalog {
  source: string;
  revision?: string | null;
  name?: string | null;
  description?: string | null;
  entries: SchemaCatalogEntry[];
}

export interface SchemaInstalledPlugin {
  id: string;
  name?: string | null;
  version?: string | null;
  description?: string | null;
  engine?: string | null;
  sdkVersion?: number | string | null;
  authors?: string[];
  license?: string | null;
  homepage?: string | null;
  digest: string;
  source?: string | null;
  revision?: string | null;
  iconAssetId?: string | null;
  iconUrl?: string | null;
}

export interface SchemaInstalledResponse {
  installed: SchemaInstalledPlugin[];
}

export type SchemaFileOperation = 'list' | 'read' | 'write' | 'upload' | 'download' | 'rename' | 'delete' | 'mkdir';

export type SchemaFileRoot = 'instance' | 'minecraft' | 'mods' | 'plugins' | 'mcdr-config' | 'mcdr-plugins';

export interface SchemaActionDescriptor {
  kind: 'file' | 'host-task' | string;
  operation?: SchemaFileOperation | string | null;
  root?: SchemaFileRoot | string | null;
  path?: string | null;
  taskId?: string | null;
  [key: string]: unknown;
}

export type SchemaCheckStatus = 'compatible' | 'incompatible' | 'unknown';

export interface SchemaCheck {
  kind: string;
  id: string;
  version?: string | null;
  status: SchemaCheckStatus | string;
  detected?: string | null;
  label?: string | null;
}

export interface SchemaBoundInfo {
  pluginId: string;
  name?: string | null;
  version?: string | null;
  digest?: string | null;
  grants: string[];
  /** 全量声明 map（非仅已授权）；是否授权以 grants 为准。 */
  commands: Record<string, string>;
  actions: Record<string, SchemaActionDescriptor>;
}

export interface SchemaRuntimeInfo {
  available: boolean;
  engineVersion?: string | null;
  maxLogBatch?: number | null;
  [key: string]: unknown;
}

export interface SchemaPanelResponse {
  bound: SchemaBoundInfo | null;
  builtin: boolean;
  snapshot: SchemaSnapshot | null;
  preflight: SchemaCheck[];
  compatibility?: string | null;
  runtime?: SchemaRuntimeInfo | null;
  budget?: Record<string, unknown> | null;
}

export interface SchemaInstance {
  id: number;
  name?: string;
  core?: string;
  running?: boolean;
}

export interface SchemaInstancesResponse {
  instances: SchemaInstance[];
}

export interface SchemaPreflightResponse {
  plugin: {
    id: string;
    name?: string | null;
    version?: string | null;
    digest?: string | null;
  };
  commands: Record<string, string>;
  actions: Record<string, SchemaActionDescriptor>;
  checks: SchemaCheck[];
}

export interface SchemaPrepareCommandResponse {
  command: string;
}

export interface SchemaCommandResponse {
  sent: boolean;
  command: string;
}

export interface SchemaHostTaskResult {
  status: 'completed' | 'failed' | 'timedOut' | string;
  summary?: string | null;
  exitCode?: string | null;
  output?: string | null;
  truncated?: boolean;
  snapshot?: SchemaSnapshot | null;
}

export interface SchemaFileEntry {
  name: string;
  isDirectory: boolean;
}

export interface SchemaFileResult {
  entries?: SchemaFileEntry[];
  content?: string;
  contentBase64?: string;
  name?: string;
  size?: number;
  [key: string]: unknown;
}

export interface SchemaFileActionResponse {
  snapshot?: SchemaSnapshot | null;
  result?: SchemaFileResult | null;
}

export interface SchemaCommandRequest {
  actionId: string;
  arguments: Record<string, string>;
  expectedRevision: number | null;
}

export interface SchemaConfirmedCommandRequest extends SchemaCommandRequest {
  confirmedCommand: string;
}

export interface SchemaFileActionRequest {
  actionId: string;
  expectedRevision: number | null;
  operation: SchemaFileOperation | string;
  root: string;
  path?: string;
  name?: string;
  content?: string;
  contentBase64?: string;
  targetPath?: string;
}
