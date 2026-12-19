// 扫码配对相关类型
// 字段与后端 PairingService.CreateCode / ListDevices 返回结构对齐（camelCase）。

/** 链接名称最大字符数（按 Unicode 码点计，与后端 PairingService.MaxLinkNameLength 一致） */
export const LINK_NAME_MAX_LENGTH = 48;

/**
 * 清洗链接名称：去除控制字符、把连续空白折叠为一个空格并 trim。
 * 与后端 PairingService.CleanLinkName 保持同一口径，用于提交前预览校验与提交值。
 */
export function normalizeLinkName(raw: string | null | undefined): string {
  return (raw ?? '').replace(/[\u0000-\u001F\u007F-\u009F\s]+/g, ' ').trim();
}

/** 按 Unicode 码点计数（中文与 emoji 均算 1 个字符），与后端 RuneCount 口径一致 */
export function linkNameLength(value: string): number {
  return Array.from(value).length;
}

/** 生成配对码请求体 */
export interface CreatePairCodeParams {
  /** 授权范围：full 创建 admin 级配对用户；limited 创建受限 user */
  scope: 'full' | 'limited';
  /** limited 模式下授予的实例资源，形如 ["server:1", "server:2"] */
  resources?: string[];
  /** 配对设备有效期（天），1–365，默认 30 */
  deviceTtlDays?: number;
  /** 自定义链接名称（可选，最多 48 字；留空由服务端回退扫码设备上报的设备名） */
  linkName?: string;
}

export interface PairingConfigModel {
  publicUrl: string;
  canEditAddress: boolean;
  canManageDevices: boolean;
}

/** 生成配对码返回数据（二维码原文在 payload） */
export interface PairCodeModel {
  code: string;
  expiresAt: string;
  expiresInSeconds: number;
  scope: string;
  deviceTtlDays: number;
  /** 本次配对码的自定义链接名称；留空时后端不返回该字段，兑换时回退扫码设备名 */
  linkName?: string | null;
  /** 二维码内容：mslxp1: + Base64Url(JSON)，前端仅原样渲染，不解析/不验签 */
  payload: string;
  url: string;
}

/** 重命名设备链接名称的返回数据 */
export interface RenamePairDeviceResult {
  deviceId: string;
  linkName: string;
}

/** 已配对设备记录（脱敏） */
export interface PairedDeviceModel {
  deviceId: string;
  /** 链接名称（字段名保持 name 以兼容旧客户端；值为后端 DeviceRecord.Name） */
  name: string;
  fingerprintPrefix: string;
  role: string;
  resources: string[];
  apiKeyPrefix: string;
  createdAt: string;
  expiresAt: string;
  /** active / expired / revoked / replaced / issuer-removed / issuer-revoked / user-removed / plugin-unloaded */
  status: string;
}
