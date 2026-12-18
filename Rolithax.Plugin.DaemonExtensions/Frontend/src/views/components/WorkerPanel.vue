<script setup lang="ts">
import { computed, onMounted, ref } from 'vue';
import { MessagePlugin } from 'tdesign-vue-next';
import { deployWorker, getWorkerStatus, startWorker, stopWorker, type WorkerStatus } from '../../api/pairing';

const status = ref<WorkerStatus | null>(null);
const loading = ref(true);
const busy = ref(false);
const error = ref('');

const canDeploy = computed(() => status.value != null && !busy.value);

async function load() {
  loading.value = true;
  error.value = '';
  try {
    status.value = await getWorkerStatus();
  } catch (e: any) {
    error.value = e?.message || '读取 Worker 状态失败';
  } finally {
    loading.value = false;
  }
}

async function run(action: 'deploy' | 'start' | 'stop') {
  if (!canDeploy.value) return;
  const hint = action === 'deploy'
    ? '一键部署会以 Daemon 当前账户启动 Worker（兼容模式），隔离性低于独立账户部署。确定继续？'
    : action === 'stop' ? '停止后宿主机任务将暂不可用，确定停止 Worker？' : '';
  if (hint && !window.confirm(hint)) return;
  busy.value = true;
  error.value = '';
  try {
    status.value = action === 'deploy' ? await deployWorker()
      : action === 'start' ? await startWorker() : await stopWorker();
    MessagePlugin.success(action === 'deploy' ? 'Worker 已部署并启动' : action === 'start' ? 'Worker 已启动' : 'Worker 已停止');
  } catch (e: any) {
    error.value = e?.message || '操作失败';
    MessagePlugin.error(error.value);
    // 刷新状态但保留本次操作错误，让卡片能展示失败原因与日志路径；不覆盖最新的错误提示。
    try {
      status.value = await getWorkerStatus();
    } catch {
      // 状态读取失败时仍保留操作错误
    }
  } finally {
    busy.value = false;
  }
}

onMounted(load);
</script>

<template>
  <section class="design-card relative flex flex-col rounded-2xl border border-[var(--td-component-border)] shadow-sm p-5 sm:p-6 gap-5">
    <div>
      <div class="flex items-center gap-3">
        <span class="w-1.5 h-5 bg-[var(--color-primary)] rounded-full"></span>
        <h3 class="rolithax-title text-base font-bold m-0">宿主机 Worker</h3>
      </div>
      <p class="rolithax-muted text-sm mt-2 mb-0">
        宿主机任务与命令版本检查依赖独立 Worker。一键部署会把当前平台的 Worker 解压到插件数据目录，以 Daemon 账户启动（兼容模式）。
      </p>
    </div>

    <p v-if="loading" class="rolithax-muted text-sm m-0">正在读取 Worker 状态…</p>
    <template v-else-if="status">
      <div class="flex flex-wrap items-center gap-x-6 gap-y-2 text-sm">
        <span class="flex items-center gap-2">
          <span :class="status.running ? 'text-[var(--td-success-color)]' : 'rolithax-muted'">●</span>
          {{ status.running ? '运行中' : status.deployed ? '已部署未运行' : '未部署' }}
        </span>
        <span class="rolithax-muted">{{ status.platform }} / {{ status.runtime }}</span>
        <span v-if="status.version" class="rolithax-muted">版本 {{ status.version }}</span>
        <span v-if="status.sameAccount" class="text-[var(--td-warning-color)]">兼容模式（同账户）</span>
      </div>
      <p class="rolithax-muted text-sm m-0 break-all">{{ status.message }}</p>
      <p v-if="status.root" class="rolithax-muted text-xs m-0 break-all">数据目录：{{ status.root }}</p>
      <p v-if="status.logPath" class="rolithax-muted text-xs m-0 break-all">Worker 日志：{{ status.logPath }}</p>
      <div class="flex flex-wrap gap-2">
        <t-button theme="primary" :loading="busy" :disabled="!canDeploy" @click="run('deploy')">
          {{ status.deployed ? '重新部署 / 更新' : '一键部署 Worker' }}
        </t-button>
        <t-button v-if="status.deployed && !status.running" :loading="busy" :disabled="!canDeploy" @click="run('start')">启动</t-button>
        <t-button v-if="status.running" variant="outline" :loading="busy" :disabled="!canDeploy" @click="run('stop')">停止</t-button>
      </div>
      <p v-if="error" class="text-[var(--td-error-color)] text-sm m-0">{{ error }}</p>
      <p class="rolithax-muted text-xs m-0">
        兼容模式由插件直接管理 Worker 进程，并以 Daemon 当前账户运行（可能是管理员/SYSTEM），安全性弱于「独立低权限账户 + 计划任务/systemd」；生产环境建议按 Worker 部署文档手动安装。Worker 任务清单仍由主机管理员在 worker-config.json 中登记。
      </p>
    </template>
  </section>
</template>
