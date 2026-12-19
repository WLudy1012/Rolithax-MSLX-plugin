<script setup lang="ts">
import { computed, h, onMounted, ref } from 'vue';
import { RefreshIcon } from 'tdesign-icons-vue-next';
import { MessagePlugin, Tag } from 'tdesign-vue-next';

import { getPairedDevices, renamePairDevice, revokePairDevice } from '../../api/pairing';
import type { PairedDeviceModel } from '../../api/model/pairing';
import { LINK_NAME_MAX_LENGTH, linkNameLength, normalizeLinkName } from '../../api/model/pairing';

const loading = ref(false);
const devices = ref<PairedDeviceModel[]>([]);

async function getList() {
  try {
    loading.value = true;
    devices.value = (await getPairedDevices()) || [];
  } catch (e: any) {
    MessagePlugin.error('获取设备列表失败: ' + (e?.message || e));
  } finally {
    loading.value = false;
  }
}

const statusMeta: Record<string, { text: string; theme: string }> = {
  active: { text: '生效中', theme: 'success' },
  expired: { text: '已过期', theme: 'warning' },
  revoked: { text: '已撤销', theme: 'default' },
  replaced: { text: '已替换', theme: 'default' },
  'issuer-removed': { text: '签发者已删除', theme: 'default' },
  'issuer-revoked': { text: '签发设备已失效', theme: 'default' },
  'user-removed': { text: '用户已被删除', theme: 'default' },
  'plugin-unloaded': { text: '插件已卸载', theme: 'default' },
};

const isLive = (status: string) => status === 'active' || status === 'expired';

function renderStatus(status: string) {
  const meta = statusMeta[status] || { text: status, theme: 'primary' };
  return h(Tag, { size: 'small', theme: meta.theme as any, variant: 'light' }, () => meta.text);
}

const columns = [
  { colKey: 'name', title: '链接名称', ellipsis: true },
  { colKey: 'apiKeyPrefix', title: 'API Key', width: 130 },
  { colKey: 'fingerprintPrefix', title: '设备指纹', width: 150, ellipsis: true },
  { colKey: 'role', title: '角色', width: 90, cell: (_h: any, { row }: any) => (row.role === 'admin' ? '完整' : '受限') },
  {
    colKey: 'resources',
    title: '实例',
    width: 80,
    cell: (_h: any, { row }: any) => (row.role === 'admin' ? '全部' : `${(row.resources || []).length}`),
  },
  { colKey: 'status', title: '状态', width: 100, cell: (_h: any, { row }: any) => renderStatus(row.status) },
  { colKey: 'expiresAt', title: '到期时间', width: 170 },
  { colKey: 'op', title: '操作', width: 150, fixed: 'right' as const },
];

const revoking = ref('');
async function handleRevoke(row: PairedDeviceModel) {
  try {
    revoking.value = row.deviceId;
    await revokePairDevice(row.deviceId);
    MessagePlugin.success('已撤销，该设备凭据立即失效');
    await getList();
  } catch (e: any) {
    MessagePlugin.error('撤销失败: ' + (e?.message || e));
  } finally {
    revoking.value = '';
  }
}

// ---------------- 重命名链接 ----------------

const renameVisible = ref(false);
const renameTarget = ref<PairedDeviceModel | null>(null);
const renameValue = ref('');
const renameError = ref('');
const renaming = ref(false);

const renameNormalized = computed(() => normalizeLinkName(renameValue.value));
const renameValidation = computed(() => {
  const value = renameNormalized.value;
  if (!value) return '链接名称不能为空';
  if (linkNameLength(value) > LINK_NAME_MAX_LENGTH) return `链接名称不能超过 ${LINK_NAME_MAX_LENGTH} 个字符`;
  return '';
});
const renameHint = computed(() => renameError.value || renameValidation.value);
const renameConfirmBtn = computed(() => ({
  content: '保存',
  theme: 'primary',
  disabled: renaming.value || Boolean(renameValidation.value),
}));
const renameCancelBtn = computed(() => ({
  content: '取消',
  disabled: renaming.value,
}));

function openRename(row: PairedDeviceModel) {
  if (row.status !== 'active' || renaming.value) return;
  renameTarget.value = row;
  renameValue.value = row.name || '';
  renameError.value = '';
  renameVisible.value = true;
}

function handleRenameInput(value: any) {
  renameValue.value = typeof value === 'string' ? value : '';
  renameError.value = '';
}

function handleRenameClose() {
  if (renaming.value) return;
  renameVisible.value = false;
  renameError.value = '';
}

async function handleRenameSubmit() {
  const target = renameTarget.value;
  if (!target || renaming.value) return;
  if (renameValidation.value) {
    renameError.value = renameValidation.value;
    return;
  }
  const linkName = renameNormalized.value;
  if (linkName === target.name) {
    renameVisible.value = false;
    return;
  }
  renameError.value = '';
  renaming.value = true;
  try {
    const result = await renamePairDevice(target.deviceId, linkName);
    renameVisible.value = false;
    MessagePlugin.success(`链接名称已更新为「${result?.linkName || linkName}」`);
    await getList();
  } catch (e: any) {
    renameError.value = e?.message || String(e);
    MessagePlugin.error('重命名失败: ' + renameError.value);
  } finally {
    renaming.value = false;
  }
}

defineExpose({ getList });
onMounted(getList);
</script>

<template>
  <div class="design-card relative flex flex-col rounded-2xl border border-[var(--td-component-border)] shadow-sm p-5 sm:p-6 gap-5 min-w-0">
    <div class="flex items-center justify-between gap-4 flex-wrap">
      <div class="flex flex-col gap-2">
        <div class="flex items-center gap-3">
          <span class="w-1.5 h-5 bg-[var(--color-primary)] rounded-full"></span>
          <h3 class="rolithax-title text-base font-bold m-0">已配对设备</h3>
        </div>
        <p class="rolithax-muted text-sm m-0">
          设备列表显示自定义链接名称；重命名会同步更新对应配对用户的显示名。撤销将删除对应配对用户，其 API Key 立即失效且不可恢复。
        </p>
      </div>
      <t-button variant="dashed" :loading="loading" @click="getList">
        <template #icon><refresh-icon /></template>
        刷新
      </t-button>
    </div>

    <div class="overflow-x-auto w-full">
    <t-table
      row-key="deviceId"
      :data="devices"
      :columns="columns"
      :loading="loading"
      size="medium"
      hover
      empty="暂无已配对设备"
    >
      <template #op="{ row }">
        <div class="flex items-center gap-1">
          <t-button
            size="small"
            theme="primary"
            variant="text"
            :disabled="row.status !== 'active'"
            @click="openRename(row)"
          >
            重命名
          </t-button>
          <t-popconfirm
            :content="`确认撤销设备「${row.name}」？该操作不可恢复。`"
            theme="danger"
            placement="left"
            @confirm="handleRevoke(row)"
          >
            <t-button size="small" theme="danger" variant="text" :loading="revoking === row.deviceId" :disabled="!isLive(row.status)">
              撤销
            </t-button>
          </t-popconfirm>
        </div>
      </template>
    </t-table>
    </div>

    <t-dialog
      v-model:visible="renameVisible"
      header="重命名链接"
      attach="body"
      width="min(580px, 92vw)"
      :confirm-btn="renameConfirmBtn"
      :cancel-btn="renameCancelBtn"
      :confirm-loading="renaming"
      :close-btn="!renaming"
      :close-on-overlay-click="!renaming"
      :close-on-esc-keydown="!renaming"
      destroy-on-close
      :on-confirm="handleRenameSubmit"
      :on-close="handleRenameClose"
    >
      <div class="flex flex-col gap-3">
        <p class="rolithax-muted text-sm m-0">
          将更新设备「{{ renameTarget?.name || '' }}」的链接名称，并同步更新对应 Daemon 配对用户的显示名（保留“配对设备 ”前缀）。
        </p>
        <div class="flex flex-col gap-2">
          <label class="rolithax-title text-xs font-bold">链接名称（1–48 个字符）</label>
          <t-input
            v-model="renameValue"
            clearable
            autofocus
            :disabled="renaming"
            :maxlength="LINK_NAME_MAX_LENGTH"
            show-limit-number
            placeholder="例如：我的手机、客厅电脑"
            :status="renameHint ? 'error' : 'default'"
            @change="handleRenameInput"
          />
          <span v-if="renameHint" class="rolithax-error text-xs">{{ renameHint }}</span>
          <span v-else class="rolithax-placeholder text-xs">
            首尾空白会被去除，连续空白折叠为一个空格，控制字符不会生效；留空或超出长度将无法保存。
          </span>
        </div>
      </div>
    </t-dialog>
  </div>
</template>

<style scoped>
@unocss;

.rolithax-error {
  color: var(--td-error-color);
}
</style>
