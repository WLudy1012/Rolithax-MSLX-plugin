import fallbackRequest from 'mslx-request';

import { getSchemaNodeContext } from './schemaContext';
import {
  SCHEMA_WEB_BASE,
  asString,
  getSchemaErrorInfo,
  httpStatusMessage,
  isRecord,
  normalizeCapabilities,
  normalizeCatalog,
  normalizeFileActionResponse,
  normalizeHostTaskResult,
  normalizeInstalled,
  normalizeInstances,
  normalizePanel,
  normalizePreflight,
  normalizeSources,
} from '../utils/schema';
import type {
  SchemaActionDescriptor,
  SchemaCapabilities,
  SchemaCatalog,
  SchemaCommandResponse,
  SchemaConfirmedCommandRequest,
  SchemaFileActionRequest,
  SchemaFileActionResponse,
  SchemaHostTaskResult,
  SchemaInstalledPlugin,
  SchemaInstalledResponse,
  SchemaInstancesResponse,
  SchemaPanelResponse,
  SchemaPrepareCommandResponse,
  SchemaPreflightResponse,
  SchemaSourceList,
} from './model/schema';

export class SchemaApiError extends Error {
  status: number;
  code: number;

  constructor(message: string, status = 0, code = 0) {
    super(message);
    this.name = 'SchemaApiError';
    this.status = status;
    this.code = code;
  }
}

type SchemaMethod = 'GET' | 'POST' | 'PUT' | 'DELETE';

interface SchemaRequestOptions {
  data?: unknown;
  timeout?: number;
  headers?: Record<string, string>;
}

function resolveClient(): any {
  const node = getSchemaNodeContext();
  if (node?.request) return node.request;
  if (typeof window !== 'undefined' && (window as any).mslxRequest) return (window as any).mslxRequest;
  return fallbackRequest;
}

/**
 * 统一走宿主请求客户端，保留 HTTP 状态码（validateStatus 全放行 + 读取原生响应），
 * 以便 409（授权/revision 变化）与 501（运行时不可用）能被精确识别；多节点时使用 node.request。
 */
async function schemaCall<T>(method: SchemaMethod, path: string, options: SchemaRequestOptions = {}): Promise<T> {
  const client = resolveClient();
  const config: Record<string, any> = {
    url: `${SCHEMA_WEB_BASE}${path}`,
    method,
    validateStatus: () => true,
  };
  if (options.data !== undefined) config.data = options.data;
  if (options.timeout !== undefined) config.timeout = options.timeout;
  if (options.headers) config.headers = { ...options.headers };
  const requestOptions = { isReturnNativeResponse: true, isTransformResponse: false };

  let res: any;
  try {
    if (typeof client?.request === 'function') {
      res = await client.request(config, requestOptions);
    } else if (typeof client?.[method.toLowerCase()] === 'function') {
      res = await client[method.toLowerCase()](config, requestOptions);
    } else {
      throw new Error('宿主请求客户端不可用');
    }
  } catch (error) {
    if (error instanceof SchemaApiError) throw error;
    const info = getSchemaErrorInfo(error, '网络异常，请检查连接后重试');
    throw new SchemaApiError(info.message, info.status, 0);
  }

  let status = 200;
  let body: any = res;
  if (isRecord(res) && typeof res.status === 'number' && 'data' in res) {
    status = res.status;
    body = res.data;
  }
  if (typeof body === 'string') {
    try {
      body = JSON.parse(body);
    } catch {
      // 非 JSON 响应保留原文。
    }
  }
  const envelope = isRecord(body) ? body : null;
  const bodyCode = envelope && typeof envelope.code === 'number' ? envelope.code : null;
  const bodyMessage = envelope && typeof envelope.message === 'string' ? envelope.message.trim() : '';

  if (status >= 200 && status < 300) {
    if (bodyCode !== null) {
      if (bodyCode === 200) return (envelope as any).data as T;
      throw new SchemaApiError(bodyMessage || '服务端返回了无效响应', status, bodyCode);
    }
    return body as T;
  }
  throw new SchemaApiError(bodyMessage || httpStatusMessage(status), status, bodyCode ?? status);
}

function asEnvelopeRecord(data: unknown, label: string): Record<string, any> {
  if (!isRecord(data)) throw new SchemaApiError(`${label}返回了无效响应`, 0, 0);
  return data;
}

export async function getSchemaCapabilities(): Promise<SchemaCapabilities> {
  return normalizeCapabilities(await schemaCall<unknown>('GET', '/capabilities'));
}

export async function getSchemaSources(): Promise<SchemaSourceList> {
  return normalizeSources(await schemaCall<unknown>('GET', '/sources'));
}

export async function putSchemaSources(sources: string[]): Promise<SchemaSourceList> {
  return normalizeSources(await schemaCall<unknown>('PUT', '/sources', { data: { sources } }));
}

export async function getSchemaCatalog(source?: string | null): Promise<SchemaCatalog> {
  const query = source ? `?source=${encodeURIComponent(source)}` : '';
  return normalizeCatalog(await schemaCall<unknown>('GET', `/catalog${query}`));
}

export async function getSchemaInstalled(): Promise<SchemaInstalledResponse> {
  return normalizeInstalled(await schemaCall<unknown>('GET', '/installed'));
}

export async function installSchemaPlugin(source: string, id: string): Promise<{ installed: SchemaInstalledPlugin }> {
  const data = asEnvelopeRecord(
    await schemaCall<unknown>('POST', '/install', { data: { source, id }, timeout: 180000 }),
    '安装插件',
  );
  const normalized = normalizeInstalled({ installed: data.installed ? [data.installed] : [] });
  if (!normalized.installed.length) throw new SchemaApiError('安装响应缺少已安装插件信息', 0, 0);
  return { installed: normalized.installed[0] };
}

export async function importSchemaPlugin(file: File): Promise<{ installed: SchemaInstalledPlugin }> {
  if (typeof FormData === 'undefined') throw new SchemaApiError('当前环境不支持文件上传', 0, 0);
  const form = new FormData();
  form.append('file', file, file.name);
  // 不手写 Content-Type：让浏览器/axios 为 FormData 生成带 boundary 的 multipart 头。
  const data = asEnvelopeRecord(await schemaCall<unknown>('POST', '/import', { data: form, timeout: 300000 }), '导入插件');
  const normalized = normalizeInstalled({ installed: data.installed ? [data.installed] : [] });
  if (!normalized.installed.length) throw new SchemaApiError('导入响应缺少已安装插件信息', 0, 0);
  return { installed: normalized.installed[0] };
}

export async function uninstallSchemaPlugin(id: string): Promise<{ ok: boolean }> {
  const data = await schemaCall<unknown>('DELETE', `/installed/${encodeURIComponent(id)}`, { timeout: 60000 });
  return { ok: !(isRecord(data) && data.ok === false) };
}

export async function getSchemaInstances(): Promise<SchemaInstancesResponse> {
  return normalizeInstances(await schemaCall<unknown>('GET', '/instances'));
}

export async function getSchemaPanel(instanceId: number): Promise<SchemaPanelResponse> {
  return normalizePanel(await schemaCall<unknown>('GET', `/instances/${instanceId}/panel`));
}

export async function preflightSchemaPlugin(
  instanceId: number,
  pluginId: string,
  digest?: string | null,
): Promise<SchemaPreflightResponse> {
  const body: Record<string, unknown> = { pluginId };
  if (digest) body.digest = digest;
  return normalizePreflight(await schemaCall<unknown>('POST', `/instances/${instanceId}/preflight`, { data: body, timeout: 60000 }));
}

export interface SchemaBindRequest {
  pluginId: string;
  grants: string[];
  acceptUnknown: boolean;
}

export async function bindSchemaPlugin(instanceId: number, payload: SchemaBindRequest): Promise<SchemaPanelResponse> {
  return normalizePanel(
    await schemaCall<unknown>('POST', `/instances/${instanceId}/bind`, {
      data: { pluginId: payload.pluginId, grants: payload.grants, acceptUnknown: payload.acceptUnknown },
      timeout: 60000,
    }),
  );
}

export async function unbindSchemaPlugin(instanceId: number): Promise<SchemaPanelResponse> {
  return normalizePanel(await schemaCall<unknown>('POST', `/instances/${instanceId}/unbind`, { timeout: 60000 }));
}

export async function resetSchemaPanel(instanceId: number, expectedRevision: number | null): Promise<SchemaPanelResponse> {
  return normalizePanel(
    await schemaCall<unknown>('POST', `/instances/${instanceId}/reset`, {
      data: { expectedRevision },
      timeout: 60000,
    }),
  );
}

export async function prepareSchemaCommand(
  instanceId: number,
  payload: { actionId: string; arguments: Record<string, string>; expectedRevision: number | null },
): Promise<SchemaPrepareCommandResponse> {
  const data = asEnvelopeRecord(
    await schemaCall<unknown>('POST', `/instances/${instanceId}/prepare-command`, {
      data: { actionId: payload.actionId, arguments: payload.arguments, expectedRevision: payload.expectedRevision },
      timeout: 60000,
    }),
    '准备命令',
  );
  const command = asString(data.command);
  if (!command) throw new SchemaApiError('服务端未返回可确认的命令内容', 0, 0);
  return { command };
}

export async function sendSchemaCommand(
  instanceId: number,
  payload: SchemaConfirmedCommandRequest,
): Promise<SchemaCommandResponse> {
  const data = asEnvelopeRecord(
    await schemaCall<unknown>('POST', `/instances/${instanceId}/command`, {
      data: {
        actionId: payload.actionId,
        arguments: payload.arguments,
        expectedRevision: payload.expectedRevision,
        confirmedCommand: payload.confirmedCommand,
      },
      timeout: 60000,
    }),
    '发送命令',
  );
  return { sent: data.sent !== false, command: asString(data.command) || payload.confirmedCommand };
}

export async function prepareSchemaAction(
  instanceId: number,
  payload: { actionId: string; expectedRevision: number | null },
): Promise<SchemaActionDescriptor> {
  const data = asEnvelopeRecord(
    await schemaCall<unknown>('POST', `/instances/${instanceId}/actions/prepare`, {
      data: { actionId: payload.actionId, expectedRevision: payload.expectedRevision },
      timeout: 60000,
    }),
    '准备动作',
  );
  const kind = asString(data.kind);
  if (!kind) throw new SchemaApiError('动作描述缺少类型', 0, 0);
  return { ...data, kind };
}

export async function runSchemaHostTask(
  instanceId: number,
  payload: { actionId: string; expectedRevision: number | null; taskId: string },
): Promise<SchemaHostTaskResult> {
  return normalizeHostTaskResult(
    await schemaCall<unknown>('POST', `/instances/${instanceId}/actions/host-task`, {
      data: {
        actionId: payload.actionId,
        expectedRevision: payload.expectedRevision,
        taskId: payload.taskId,
      },
      timeout: 300000,
    }),
  );
}

export async function runSchemaFileAction(
  instanceId: number,
  payload: SchemaFileActionRequest,
): Promise<SchemaFileActionResponse> {
  return normalizeFileActionResponse(
    await schemaCall<unknown>('POST', `/instances/${instanceId}/actions/file`, {
      data: payload,
      timeout: 120000,
    }),
  );
}
