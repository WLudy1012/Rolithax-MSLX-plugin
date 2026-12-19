// 节点上下文与媒体 URL 解析。
// 页面 setup 顶层调用 MSLX_NodeContext.use() 后挂载到这里；宿主未提供上下文（开发壳/旧宿主）时
// 请求回退到 import 'mslx-request'，媒体回退到 userStore.baseUrl + 降权令牌。

export interface SchemaNodeResourceContext {
  request?: any;
  resourceUrl?: (path: string, scope?: 'media' | 'download') => Promise<string>;
  [key: string]: any;
}

let nodeContext: SchemaNodeResourceContext | null = null;
let contextToken = 0;

export function attachSchemaNodeContext(context: unknown): number {
  contextToken += 1;
  nodeContext = context && typeof context === 'object' ? (context as SchemaNodeResourceContext) : null;
  return contextToken;
}

export function detachSchemaNodeContext(token?: number): void {
  if (token !== undefined && token !== contextToken) return;
  nodeContext = null;
  contextToken += 1;
}

export function getSchemaNodeContext(): SchemaNodeResourceContext | null {
  return nodeContext;
}

export function getSchemaUserStore(): any {
  if (typeof window === 'undefined') return null;
  try {
    const stores = (window as any).MSLX_Stores;
    return stores?.getUserStore?.() || stores?.useUserStore?.() || null;
  } catch {
    return null;
  }
}

export function isSchemaAdmin(): boolean {
  const store = getSchemaUserStore();
  if (!store) return false;
  if (store.isAdmin === true) return true;
  const roles = store.userInfo?.roles;
  return Array.isArray(roles) && roles.includes('all');
}

function joinQuery(url: string, query: string): string {
  if (!query) return url;
  return `${url}${url.includes('?') ? '&' : '?'}${query.replace(/^\?/, '')}`;
}

/**
 * 解析媒体地址：优先 node.resourceUrl(path, scope)；回退 userStore.baseUrl + media/download 降权令牌。
 * 绝不把主 Token 拼进 URL。
 */
export async function resolveSchemaMediaUrl(
  path: string | null | undefined,
  scope: 'media' | 'download' = 'media',
): Promise<string> {
  const raw = String(path || '').trim();
  if (!raw) return '';
  if (/^(?:https?:)?\/\//i.test(raw) || /^(?:data|blob):/i.test(raw)) return raw;

  const node = getSchemaNodeContext();
  if (typeof node?.resourceUrl === 'function') {
    try {
      const url = await node.resourceUrl(raw, scope);
      if (url) return String(url);
    } catch {
      // 开发壳、登录态变化或节点凭据尚未就绪时走 userStore 兜底。
    }
  }

  const store = getSchemaUserStore();
  const origin = typeof window !== 'undefined' ? window.location.origin : '';
  const base = String(store?.baseUrl || origin || '').replace(/\/+$/, '');
  if (!base) return raw;
  const full = `${base}${raw.startsWith('/') ? raw : `/${raw}`}`;

  if (scope === 'download') {
    try {
      const token = await store?.getDownloadToken?.();
      if (token) return joinQuery(full, `download_token=${encodeURIComponent(String(token))}`);
    } catch {
      // 降权凭据不可用时仍返回原始地址，由服务端决定是否可访问。
    }
    return full;
  }

  try {
    const param = store?.getMediaTokenParam?.();
    if (typeof param === 'string' && param) return joinQuery(full, param);
  } catch {
    // 忽略并尝试异步获取。
  }
  try {
    const token = await store?.getMediaToken?.();
    if (token) return joinQuery(full, `media_token=${encodeURIComponent(String(token))}`);
  } catch {
    // 忽略，返回无令牌地址。
  }
  return full;
}
