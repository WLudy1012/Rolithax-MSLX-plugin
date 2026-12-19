import request from 'mslx-request';
import { putPluginData } from './request';

import type {
  CreatePairCodeParams,
  PairCodeModel,
  PairedDeviceModel,
  PairingConfigModel,
  RenamePairDeviceResult,
} from './model/pairing';

// 鉴权头与响应解包由宿主 request 拦截器处理。
const pairingApi = '/api/plugin/mslx-plugin-rolithax/pair';

export async function getPairingConfig(): Promise<PairingConfigModel> {
  return await request.get({ url: `${pairingApi}/config` });
}

export async function savePairingConfig(publicUrl: string): Promise<PairingConfigModel> {
  return putPluginData(`${pairingApi}/config`, { publicUrl });
}

/** 生成一次性配对码（TTL 120s，仅服务端内存保存） */
export async function postPairCode(params: CreatePairCodeParams): Promise<PairCodeModel> {
  return await request.post({
    url: `${pairingApi}/codes`,
    data: params,
  });
}

/** 已配对设备列表（脱敏） */
export async function getPairedDevices(): Promise<PairedDeviceModel[]> {
  return await request.get({
    url: `${pairingApi}/devices`,
  });
}

/** 撤销设备（删除对应配对用户，API Key 立即失效，不可逆） */
export async function revokePairDevice(deviceId: string) {
  return await request.post({
    url: `${pairingApi}/devices/${encodeURIComponent(deviceId)}/revoke`,
  });
}

/**
 * 管理员重命名设备链接名称：同步更新设备记录与配对用户显示名。
 * 宿主 request 对 PATCH/PUT 直接返回原生 AxiosResponse（不自动解包），这里统一解包并校验 code。
 */
export async function renamePairDevice(deviceId: string, linkName: string): Promise<RenamePairDeviceResult> {
  const response = await request.patch(
    {
      url: `${pairingApi}/devices/${encodeURIComponent(deviceId)}/name`,
      data: { linkName },
    },
    { isReturnNativeResponse: true },
  );
  // 兼容宿主返回原生响应（{ data: { code, message, data } }）或已解包（{ code, message, data }）两种实现。
  const payload = response?.data?.code !== undefined ? response.data : response;
  if (payload?.code !== 200 || payload.data == null) {
    throw new Error(payload?.message || '服务端返回了无效响应');
  }
  return payload.data as RenamePairDeviceResult;
}

/** 实例资源多选器数据源：复用 Daemon 既有实例列表接口，映射为后端要求的 server:xx 资源标识 */
export async function getInstanceOptions(): Promise<{ label: string; value: string }[]> {
  const list = await request.get({ url: '/api/instance/list' });
  return (list || []).map((i: any) => ({ label: `${i.name} (#${i.id})`, value: `server:${i.id}` }));
}

export interface WorkerStatus {
  deployed: boolean;
  running: boolean;
  platform: string;
  runtime: string;
  sameAccount: boolean;
  version?: string | null;
  root?: string | null;
  linkPath?: string | null;
  logPath?: string | null;
  message: string;
}

/** 宿主机 Worker 状态（仅管理员） */
export async function getWorkerStatus(): Promise<WorkerStatus> {
  return await request.get({ url: `${pairingApi}/worker` });
}

/** 一键部署/更新 Worker：解压内嵌归档、生成密钥并启动（兼容模式） */
export async function deployWorker(): Promise<WorkerStatus> {
  return await request.post({ url: `${pairingApi}/worker/deploy` });
}

export async function startWorker(): Promise<WorkerStatus> {
  return await request.post({ url: `${pairingApi}/worker/start` });
}

export async function stopWorker(): Promise<WorkerStatus> {
  return await request.post({ url: `${pairingApi}/worker/stop` });
}
