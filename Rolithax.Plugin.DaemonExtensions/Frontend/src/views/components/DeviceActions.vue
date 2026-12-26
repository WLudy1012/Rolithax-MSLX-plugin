<script setup lang="ts">
import { ref } from 'vue';
import type { PairedDeviceModel } from '../../api/model/pairing';

const props = defineProps<{ row: PairedDeviceModel; revoking: string; compact?: boolean }>();
const emit = defineEmits<{ rename: [device: PairedDeviceModel]; revoke: [device: PairedDeviceModel] }>();
const confirming = ref(false);

function revoke() {
  confirming.value = false;
  emit('revoke', props.row);
}
</script>

<template>
  <div class="flex items-center gap-1" role="group" :aria-label="`管理设备 ${row.name}`">
    <t-button
      :size="compact ? 'medium' : 'small'"
      theme="primary"
      variant="text"
      :disabled="row.status !== 'active' || !!revoking"
      @click="emit('rename', row)"
    >
      重命名
    </t-button>
    <t-button
      :size="compact ? 'medium' : 'small'"
      theme="danger"
      variant="text"
      :loading="revoking === row.deviceId"
      :disabled="!!revoking || (row.status !== 'active' && row.status !== 'expired')"
      @click="confirming = true"
    >
      撤销
    </t-button>
    <t-dialog
      v-if="confirming"
      v-model:visible="confirming"
      header="撤销设备授权"
      attach="body"
      width="min(420px, 92vw)"
      :confirm-btn="{ content: '确认撤销', theme: 'danger' }"
      cancel-btn="取消"
      @confirm="revoke"
    >
      <p style="overflow-wrap: anywhere">撤销后，「{{ row.name }}」的凭据会立即失效。再次连接需要重新配对。</p>
    </t-dialog>
  </div>
</template>
