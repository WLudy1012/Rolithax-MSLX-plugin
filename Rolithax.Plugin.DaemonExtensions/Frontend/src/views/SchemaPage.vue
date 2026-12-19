<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue';
import { AppIcon, ControlPlatformIcon } from 'tdesign-icons-vue-next';

import { getSchemaCapabilities } from '../api/schema';
import { attachSchemaNodeContext, detachSchemaNodeContext, isSchemaAdmin } from '../api/schemaContext';
import type { SchemaCapabilities } from '../api/model/schema';
import { getSchemaErrorInfo } from '../utils/schema';
import SchemaConsolePanel from './components/schema/SchemaConsolePanel.vue';
import SchemaPluginCenter from './components/schema/SchemaPluginCenter.vue';

type PageTab = 'plugins' | 'console';

const activeTab = ref<PageTab>('plugins');
const capabilities = ref<SchemaCapabilities | null>(null);
const capabilitiesLoading = ref(false);
const capabilitiesError = ref('');
let capabilitiesSeq = 0;
let disposed = false;

// 多节点上下文必须在 setup 顶层获取；后端声明 Unsupported，旧宿主/开发壳下 use() 可能抛错，降级为 null。
let nodeToken: number | null = null;
if (typeof window !== 'undefined') {
  try {
    const node = (window as any).MSLX_NodeContext?.use?.();
    if (node) nodeToken = attachSchemaNodeContext(node);
  } catch {
    nodeToken = null;
  }
}

const isAdmin = computed(() => isSchemaAdmin());
const runtimeAvailable = computed(() => capabilities.value?.schemaRuntime !== false);
const runtimeTag = computed<{ theme: 'default' | 'warning' | 'danger' | 'success'; text: string }>(() => {
  if (capabilitiesLoading.value && !capabilities.value) return { theme: 'default', text: '检测运行时…' };
  if (capabilitiesError.value && !capabilities.value) return { theme: 'warning', text: '运行时状态未知' };
  const current = capabilities.value;
  if (!current) return { theme: 'default', text: '检测运行时…' };
  if (!current.schemaRuntime) return { theme: 'danger', text: '运行时不可用' };
  return {
    theme: 'success',
    text: current.engineVersion ? `运行时可用 · 引擎 ${current.engineVersion}` : '运行时可用',
  };
});

async function loadCapabilities() {
  const token = ++capabilitiesSeq;
  capabilitiesLoading.value = true;
  capabilitiesError.value = '';
  try {
    const result = await getSchemaCapabilities();
    if (disposed || token !== capabilitiesSeq) return;
    capabilities.value = result;
  } catch (e) {
    if (disposed || token !== capabilitiesSeq) return;
    capabilitiesError.value = getSchemaErrorInfo(e, '读取 Schema 运行时能力失败').message;
  } finally {
    if (!disposed && token === capabilitiesSeq) capabilitiesLoading.value = false;
  }
}

watch(activeTab, (tab) => {
  if (tab === 'console' && !capabilitiesLoading.value && (!capabilities.value || capabilitiesError.value)) {
    void loadCapabilities();
  }
});

onMounted(() => {
  disposed = false;
  void loadCapabilities();
});

onBeforeUnmount(() => {
  disposed = true;
  capabilitiesSeq += 1;
  if (nodeToken !== null) {
    detachSchemaNodeContext(nodeToken);
    nodeToken = null;
  }
});
</script>

<template>
  <div
    class="schema-page design-card relative flex flex-col rounded-2xl border border-[var(--td-component-border)] shadow-sm p-5 sm:p-6 gap-5 min-w-0"
  >
    <header class="schema-page-head">
      <div class="schema-brand">
        <div class="schema-brand-mark" aria-hidden="true">
          <app-icon />
        </div>
        <div class="min-w-0">
          <h2 class="schema-page-title">Rolithax Schema</h2>
          <p class="schema-page-subtitle">浏览与安装 Schema 插件，在控制台面板中安全地操作实例</p>
        </div>
      </div>
      <div class="schema-page-controls">
        <t-tag :theme="runtimeTag.theme" variant="light" size="small" class="schema-runtime-tag">
          {{ runtimeTag.text }}
        </t-tag>
        <t-radio-group v-model="activeTab" variant="default-filled">
          <t-radio-button value="plugins">
            <span class="schema-tab-inner"><app-icon />插件中心</span>
          </t-radio-button>
          <t-radio-button value="console">
            <span class="schema-tab-inner"><control-platform-icon />控制台面板</span>
          </t-radio-button>
        </t-radio-group>
      </div>
    </header>

    <div v-if="capabilitiesError" class="schema-banner schema-banner--warning" role="status">
      <div class="min-w-0 flex-1">
        <div class="font-bold">运行时能力检测失败</div>
        <div>无法读取 Schema 运行时能力：{{ capabilitiesError }}。页面仍可浏览；后端不可用时相关操作会返回可读错误。</div>
      </div>
      <t-button size="small" variant="outline" :loading="capabilitiesLoading" @click="loadCapabilities">重试</t-button>
    </div>
    <div v-else-if="capabilities && capabilities.schemaRuntime === false" class="schema-banner schema-banner--danger" role="alert">
      <div class="min-w-0 flex-1">
        <div class="font-bold">Schema 原生运行时不可用</div>
        <div>
          {{
            capabilities.message ||
            '当前平台缺少可用的原生运行时；你仍可浏览插件库与已安装插件，但控制台面板相关接口会返回不可用。'
          }}
        </div>
      </div>
    </div>

    <div class="schema-page-body min-w-0">
      <SchemaPluginCenter
        v-if="activeTab === 'plugins'"
        :is-admin="isAdmin"
        :runtime-available="runtimeAvailable"
      />
      <SchemaConsolePanel
        v-else
        :capabilities="capabilities"
        :capabilities-loading="capabilitiesLoading"
        :capabilities-error="capabilitiesError"
        @open-center="activeTab = 'plugins'"
      />
    </div>
  </div>
</template>

<style scoped>
@unocss;

.schema-page {
  color: var(--td-text-color-primary);
  padding-bottom: 20px;
  min-width: 0;
}

.schema-page-head {
  display: flex;
  flex-direction: column;
  gap: 14px;
  min-width: 0;
}

@media (min-width: 900px) {
  .schema-page-head {
    flex-direction: row;
    align-items: center;
    justify-content: space-between;
    gap: 20px;
  }
}

.schema-brand {
  display: flex;
  align-items: center;
  gap: 12px;
  min-width: 0;
}

.schema-brand-mark {
  flex: none;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  width: 44px;
  height: 44px;
  border-radius: 14px;
  border: 1px solid var(--td-component-border);
  background: var(--td-bg-color-secondarycontainer);
  color: var(--color-primary, var(--td-brand-color));
  font-size: 22px;
  box-shadow: 0 0 14px var(--color-primary-light);
}

.schema-page-title {
  margin: 0;
  font-size: 18px;
  font-weight: 700;
  line-height: 1.35;
  letter-spacing: -0.01em;
  color: var(--td-text-color-primary);
}

.schema-page-subtitle {
  margin: 4px 0 0;
  font-size: 13px;
  line-height: 1.55;
  color: var(--td-text-color-secondary);
  overflow-wrap: anywhere;
}

.schema-page-controls {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 8px 10px;
  min-width: 0;
}

.schema-runtime-tag {
  height: auto;
  padding: 3px 9px;
  max-width: 100%;
  white-space: normal;
  line-height: 1.4;
  overflow-wrap: anywhere;
}

.schema-tab-inner {
  display: inline-flex;
  align-items: center;
  gap: 5px;
}

.schema-banner {
  display: flex;
  align-items: flex-start;
  gap: 10px;
  padding: 10px 12px;
  border: 1px solid var(--td-component-border);
  border-radius: 12px;
  background: var(--td-bg-color-secondarycontainer);
  font-size: 13px;
  line-height: 1.55;
  overflow-wrap: anywhere;
  min-width: 0;
}

.schema-banner--warning {
  color: var(--td-warning-color);
  border-color: var(--td-warning-color);
}

.schema-banner--danger {
  color: var(--td-error-color);
  border-color: var(--td-error-color);
}

.schema-page-body {
  min-width: 0;
}
</style>
