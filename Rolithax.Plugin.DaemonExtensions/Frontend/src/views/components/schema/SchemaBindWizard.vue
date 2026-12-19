<script setup lang="ts">
import { computed, onBeforeUnmount, ref, watch } from 'vue';
import {
  CheckCircleIcon,
  ErrorCircleIcon,
  InfoCircleIcon,
  RefreshIcon,
  SettingIcon,
} from 'tdesign-icons-vue-next';

import { bindSchemaPlugin, preflightSchemaPlugin } from '../../../api/schema';
import type {
  SchemaActionDescriptor,
  SchemaCheck,
  SchemaInstalledPlugin,
  SchemaPanelResponse,
  SchemaPreflightResponse,
} from '../../../api/model/schema';
import {
  authorsText,
  checkKindLabel,
  describeCheckStatus,
  getSchemaErrorInfo,
  operationLabel,
  prettySource,
  rootLabel,
  shortDigest,
  summarizeChecks,
} from '../../../utils/schema';
import SchemaPluginIcon from './SchemaPluginIcon.vue';

const props = withDefaults(
  defineProps<{
    instanceId: number;
    instanceLabel?: string;
    installed: SchemaInstalledPlugin[];
    installedLoading: boolean;
    installedError: string;
    runtimeAvailable: boolean;
  }>(),
  { instanceLabel: '' },
);

const emit = defineEmits<{
  (e: 'bound', panel: SchemaPanelResponse): void;
  (e: 'refresh-installed'): void;
  (e: 'binding', value: boolean): void;
  (e: 'open-center'): void;
}>();

const selectedPluginId = ref('');
const preflight = ref<SchemaPreflightResponse | null>(null);
const preflightLoading = ref(false);
const preflightError = ref('');
const grants = ref<string[]>([]);
const acceptUnknown = ref(false);
const bindError = ref('');
const bindConflict = ref(false);
const binding = ref(false);
let seq = 0;

const installedOptions = computed(() =>
  props.installed.map((item) => ({
    label: `${item.name || item.id} · v${item.version || '—'}`,
    value: item.id,
  })),
);
const selectedPlugin = computed(() => props.installed.find((item) => item.id === selectedPluginId.value) || null);
const checks = computed<SchemaCheck[]>(() => preflight.value?.checks || []);
const counts = computed(() => summarizeChecks(checks.value));
const hasIncompatible = computed(() => counts.value.incompatible > 0);
const hasUnknown = computed(() => counts.value.unknown > 0);
const commandEntries = computed(() => Object.entries(preflight.value?.commands || {}));
const actionEntries = computed(() => Object.entries(preflight.value?.actions || {}));
const allGrantIds = computed(() => [...commandEntries.value.map(([id]) => id), ...actionEntries.value.map(([id]) => id)]);
const canBind = computed(
  () =>
    props.runtimeAvailable &&
    !!selectedPlugin.value &&
    !!preflight.value &&
    !preflightLoading.value &&
    !hasIncompatible.value &&
    (!hasUnknown.value || acceptUnknown.value) &&
    !binding.value,
);
const bindLabel = computed(() => {
  if (binding.value) return '正在绑定…';
  const readOnly = grants.value.length === 0;
  if (hasUnknown.value) {
    return readOnly ? '接受未知版本并以只读方式绑定' : `接受未知版本并授权 ${grants.value.length} 项绑定`;
  }
  return readOnly ? '以只读方式绑定' : `授权 ${grants.value.length} 项并绑定`;
});
const grantAllChecked = computed(
  () => allGrantIds.value.length > 0 && allGrantIds.value.every((id) => grants.value.includes(id)),
);

function actionSummary(id: string, descriptor: SchemaActionDescriptor): string {
  if (descriptor.kind === 'file') {
    const parts = [`文件操作 · ${operationLabel(descriptor.operation)}`];
    if (descriptor.root) parts.push(`根目录 ${rootLabel(descriptor.root)}`);
    if (descriptor.path) parts.push(`默认路径 ${descriptor.path}`);
    return parts.join(' · ');
  }
  if (descriptor.kind === 'host-task') {
    return `宿主机任务 · ${descriptor.taskId || '未声明 taskId'}`;
  }
  return `未知动作类型 · ${descriptor.kind || '—'}`;
}

function resetAll() {
  seq += 1;
  selectedPluginId.value = '';
  preflight.value = null;
  preflightLoading.value = false;
  preflightError.value = '';
  grants.value = [];
  acceptUnknown.value = false;
  bindError.value = '';
  bindConflict.value = false;
  binding.value = false;
}

function resetPreflight() {
  seq += 1;
  preflight.value = null;
  preflightLoading.value = false;
  preflightError.value = '';
  grants.value = [];
  acceptUnknown.value = false;
  bindError.value = '';
  bindConflict.value = false;
}

async function runPreflight() {
  const plugin = selectedPlugin.value;
  if (!plugin) {
    resetPreflight();
    return;
  }
  if (!props.runtimeAvailable) {
    preflight.value = null;
    preflightError.value = 'Schema 运行时不可用，无法执行兼容性检查。';
    return;
  }
  if (binding.value) return;
  const token = ++seq;
  const instanceId = props.instanceId;
  preflightLoading.value = true;
  preflightError.value = '';
  preflight.value = null;
  grants.value = [];
  acceptUnknown.value = false;
  bindError.value = '';
  bindConflict.value = false;
  try {
    const response = await preflightSchemaPlugin(instanceId, plugin.id, plugin.digest);
    if (token !== seq || instanceId !== props.instanceId) return;
    preflight.value = response;
  } catch (e) {
    if (token !== seq || instanceId !== props.instanceId) return;
    preflightError.value = getSchemaErrorInfo(e, '兼容性检查失败').message;
  } finally {
    if (token === seq) preflightLoading.value = false;
  }
}

watch(selectedPluginId, (id) => {
  if (id) void runPreflight();
  else resetPreflight();
});

watch(
  () => props.instanceId,
  () => {
    resetAll();
  },
);

watch(
  () => props.installed,
  (list) => {
    if (selectedPluginId.value && !list.some((item) => item.id === selectedPluginId.value)) {
      resetAll();
    }
  },
);

watch(
  () => props.runtimeAvailable,
  (available) => {
    if (!available) {
      resetPreflight();
    }
  },
);

function toggleAllGrants() {
  if (binding.value) return;
  grants.value = grantAllChecked.value ? [] : allGrantIds.value.slice();
}

function clearGrants() {
  if (binding.value) return;
  grants.value = [];
}

async function bind() {
  const plugin = selectedPlugin.value;
  const current = preflight.value;
  if (!canBind.value || !plugin || !current || binding.value) return;
  const token = ++seq;
  const instanceId = props.instanceId;
  const selected = grants.value.filter((id) => allGrantIds.value.includes(id));
  binding.value = true;
  emit('binding', true);
  bindError.value = '';
  bindConflict.value = false;
  try {
    const panel = await bindSchemaPlugin(instanceId, {
      pluginId: plugin.id,
      grants: selected,
      acceptUnknown: hasUnknown.value ? acceptUnknown.value : false,
    });
    if (token !== seq || instanceId !== props.instanceId) return;
    emit('bound', panel);
  } catch (e) {
    if (token !== seq || instanceId !== props.instanceId) return;
    const info = getSchemaErrorInfo(e, '绑定插件失败');
    bindError.value = info.message;
    bindConflict.value = info.conflict;
  } finally {
    if (token === seq) {
      binding.value = false;
      emit('binding', false);
    }
  }
}

onBeforeUnmount(() => {
  seq += 1;
});
</script>

<template>
  <section class="schema-wizard" aria-label="绑定 Schema 插件">
    <div class="schema-wizard-head">
      <div class="min-w-0">
        <div class="schema-wizard-title-row">
          <span class="schema-capsule" aria-hidden="true"></span>
          <h3 class="schema-wizard-title">绑定 Schema 插件</h3>
        </div>
        <p class="schema-wizard-desc">
          为实例 <strong>{{ instanceLabel || `#${instanceId}` }}</strong>
          选择已安装的插件，检查环境兼容性并勾选要授予的操作；授权仅对当前账号、当前实例与当前插件版本生效。
        </p>
      </div>
      <t-button size="small" variant="outline" :loading="installedLoading" :disabled="binding" @click="emit('refresh-installed')">
        <template #icon><refresh-icon /></template>
        刷新已安装
      </t-button>
    </div>

    <div v-if="!runtimeAvailable" class="schema-inline-alert schema-inline-alert--warning" role="note">
      <error-circle-icon class="schema-alert-icon" />
      <span>Schema 运行时当前不可用，无法执行兼容性检查与绑定；你仍可在“插件中心”浏览与管理插件库。</span>
    </div>

    <div v-if="installedError" class="schema-inline-alert schema-inline-alert--danger" role="alert">
      <error-circle-icon class="schema-alert-icon" />
      <div class="min-w-0 flex-1">
        <div>读取已安装插件失败：{{ installedError }}</div>
        <div class="mt-2">
          <t-button size="small" variant="outline" @click="emit('refresh-installed')">重试</t-button>
        </div>
      </div>
    </div>

    <div v-else-if="installedLoading && !installed.length" class="schema-wizard-state">正在读取已安装插件…</div>

    <div v-else-if="!installed.length" class="schema-wizard-state schema-wizard-state--empty">
      <setting-icon class="schema-empty-icon" />
      <div class="font-bold">尚未安装任何 Schema 插件</div>
      <div class="schema-desc">先到插件中心安装或导入 ZIP，再回到这里为实例绑定。</div>
      <div class="flex flex-wrap justify-center gap-2">
        <t-button size="small" variant="outline" :loading="installedLoading" @click="emit('refresh-installed')">刷新列表</t-button>
        <t-button size="small" theme="primary" @click="emit('open-center')">前往插件中心</t-button>
      </div>
    </div>

    <template v-else>
      <div class="schema-field">
        <label class="schema-label" for="schema-bind-plugin-select">选择已安装插件</label>
        <t-select
          id="schema-bind-plugin-select"
          v-model="selectedPluginId"
          :options="installedOptions"
          :loading="installedLoading"
          :disabled="binding || !runtimeAvailable"
          placeholder="选择要绑定的 Schema 插件"
          :aria-label="'选择已安装插件'"
        />
        <div class="schema-desc">选择后将自动向服务端发起只读兼容性检查（preflight），不会发送命令或修改实例文件。</div>
      </div>

      <!-- 所选插件摘要 -->
      <div v-if="selectedPlugin" class="schema-selected-plugin">
        <SchemaPluginIcon :path="selectedPlugin.iconUrl" :label="selectedPlugin.name || selectedPlugin.id" :size="44" />
        <div class="min-w-0 flex-1">
          <div class="schema-selected-title-row">
            <span class="schema-selected-name">{{ selectedPlugin.name || selectedPlugin.id }}</span>
            <t-tag size="small" variant="light" theme="primary">v{{ selectedPlugin.version || '—' }}</t-tag>
          </div>
          <div class="schema-selected-id">{{ selectedPlugin.id }}</div>
          <p v-if="selectedPlugin.description" class="schema-desc">{{ selectedPlugin.description }}</p>
          <div class="schema-selected-meta">
            <span v-if="selectedPlugin.authors?.length">作者 {{ authorsText(selectedPlugin.authors) }}</span>
            <span v-if="selectedPlugin.engine">引擎 {{ selectedPlugin.engine }}</span>
            <span v-if="selectedPlugin.sdkVersion != null">SDK {{ selectedPlugin.sdkVersion }}</span>
            <span v-if="selectedPlugin.source">来源 {{ prettySource(selectedPlugin.source) }}</span>
            <span>摘要 <code class="schema-inline-code">{{ shortDigest(selectedPlugin.digest) }}</code></span>
          </div>
        </div>
      </div>

      <!-- preflight 状态 -->
      <div v-if="preflightLoading" class="schema-wizard-state">
        <span>正在检查环境兼容性并读取授权清单…</span>
      </div>
      <div v-else-if="preflightError" class="schema-inline-alert schema-inline-alert--danger" role="alert">
        <error-circle-icon class="schema-alert-icon" />
        <div class="min-w-0 flex-1">
          <div>兼容性检查失败：{{ preflightError }}</div>
          <div class="mt-2">
            <t-button size="small" variant="outline" :disabled="binding" @click="runPreflight">重新检查</t-button>
          </div>
        </div>
      </div>

      <template v-else-if="preflight">
        <!-- 兼容性检查 -->
        <div class="schema-wizard-block">
          <div class="schema-block-head">
            <div class="schema-block-title-row">
              <span class="schema-capsule schema-capsule--flat" aria-hidden="true"></span>
              <h4 class="schema-block-title">兼容性检查</h4>
              <t-tag v-if="counts.compatible" size="small" variant="light" theme="success">兼容 {{ counts.compatible }}</t-tag>
              <t-tag v-if="counts.unknown" size="small" variant="light" theme="warning">无法确认 {{ counts.unknown }}</t-tag>
              <t-tag v-if="counts.incompatible" size="small" variant="light" theme="danger">不兼容 {{ counts.incompatible }}</t-tag>
            </div>
            <t-button size="small" variant="text" :loading="preflightLoading" :disabled="binding" @click="runPreflight">
              <template #icon><refresh-icon /></template>
              重新检查
            </t-button>
          </div>

          <div v-if="!checks.length" class="schema-inline-note">
            <info-circle-icon class="schema-alert-icon" />
            <span>该插件未声明兼容性检查项，可直接确认下方授权并绑定。</span>
          </div>
          <ul v-else class="schema-check-list">
            <li
              v-for="(check, index) in checks"
              :key="`${check.kind}-${check.id}-${index}`"
              class="schema-check-item"
              :class="`schema-check-item--${describeCheckStatus(check.status).theme}`"
            >
              <div class="schema-check-main">
                <div class="schema-check-title-row">
                  <t-tag size="small" variant="light" :theme="describeCheckStatus(check.status).theme">
                    {{ describeCheckStatus(check.status).label }}
                  </t-tag>
                  <span class="schema-check-title">{{ check.label || check.id || checkKindLabel(check.kind) }}</span>
                </div>
                <div class="schema-check-meta">
                  <span>{{ checkKindLabel(check.kind) }}</span>
                  <span v-if="check.id">ID <code class="schema-inline-code">{{ check.id }}</code></span>
                  <span>要求版本 <strong>{{ check.version || '未声明' }}</strong></span>
                  <span>检测到 <strong>{{ check.detected || '未知' }}</strong></span>
                </div>
              </div>
            </li>
          </ul>
          <div class="schema-check-legend">
            兼容：检查通过；不兼容：禁止绑定；无法确认：需在下方明确确认风险后才能绑定。
          </div>

          <div v-if="hasIncompatible" class="schema-inline-alert schema-inline-alert--danger" role="alert">
            <error-circle-icon class="schema-alert-icon" />
            <span>存在 {{ counts.incompatible }} 项不兼容，禁止绑定该插件。请更换插件，或先调整实例环境与插件版本后重新检查。</span>
          </div>
          <div v-else-if="hasUnknown" class="schema-inline-alert schema-inline-alert--warning" role="note">
            <error-circle-icon class="schema-alert-icon" />
            <div class="min-w-0 flex-1">
              <div class="font-bold">存在 {{ counts.unknown }} 项无法确认的兼容性项</div>
              <div>无法确认实际环境版本；绑定前必须明确接受未知版本风险。</div>
              <div class="mt-2">
                <t-checkbox v-model="acceptUnknown" :disabled="binding">
                  我已知晓并接受未知版本风险，仍要绑定该插件
                </t-checkbox>
              </div>
            </div>
          </div>
        </div>

        <!-- 授权清单 -->
        <div class="schema-wizard-block">
          <div class="schema-block-head">
            <div class="schema-block-title-row">
              <span class="schema-capsule schema-capsule--flat" aria-hidden="true"></span>
              <h4 class="schema-block-title">授权操作</h4>
              <t-tag size="small" variant="light" theme="default">已选 {{ grants.length }} / {{ allGrantIds.length }}</t-tag>
            </div>
            <div class="flex flex-wrap items-center gap-1">
              <t-button size="small" variant="text" :disabled="binding || !allGrantIds.length" @click="toggleAllGrants">
                {{ grantAllChecked ? '取消全选' : '全选' }}
              </t-button>
              <t-button size="small" variant="text" :disabled="binding || !grants.length" @click="clearGrants">清空</t-button>
            </div>
          </div>
          <p class="schema-desc">
            仅勾选的操作会被授权给当前实例；未勾选任何操作时可以只读方式绑定。发送命令、执行文件操作或宿主机任务前仍会再次确认。
          </p>

          <div v-if="!allGrantIds.length" class="schema-inline-note">
            <info-circle-icon class="schema-alert-icon" />
            <span>该插件未声明命令或动作，绑定后仅可查看面板。</span>
          </div>

          <t-checkbox-group v-else v-model="grants" class="schema-grant-group">
            <template v-if="commandEntries.length">
              <div class="schema-grant-group-title">控制台命令 · {{ commandEntries.length }}</div>
              <t-checkbox
                v-for="[id, template] in commandEntries"
                :key="`cmd-${id}`"
                :value="id"
                :disabled="binding"
                class="schema-grant-item"
              >
                <span class="schema-grant-main">
                  <span class="schema-grant-head">
                    <code class="schema-inline-code">{{ id }}</code>
                    <span class="schema-grant-kind">命令</span>
                  </span>
                  <span class="schema-grant-detail">模板：<code class="schema-grant-template">{{ template || '（无模板）' }}</code></span>
                </span>
              </t-checkbox>
            </template>

            <template v-if="actionEntries.length">
              <div class="schema-grant-group-title">动作 · {{ actionEntries.length }}</div>
              <t-checkbox
                v-for="[id, descriptor] in actionEntries"
                :key="`act-${id}`"
                :value="id"
                :disabled="binding"
                class="schema-grant-item"
              >
                <span class="schema-grant-main">
                  <span class="schema-grant-head">
                    <code class="schema-inline-code">{{ id }}</code>
                    <span
                      class="schema-grant-kind"
                      :class="{ 'schema-grant-kind--danger': descriptor.kind === 'host-task' }"
                    >
                      {{ descriptor.kind === 'host-task' ? '宿主机任务' : descriptor.kind === 'file' ? '文件操作' : '动作' }}
                    </span>
                  </span>
                  <span class="schema-grant-detail">{{ actionSummary(id, descriptor) }}</span>
                </span>
              </t-checkbox>
            </template>
          </t-checkbox-group>
        </div>

        <!-- 绑定错误 / 冲突 -->
        <div v-if="bindError || bindConflict" class="schema-inline-alert schema-inline-alert--danger" role="alert">
          <error-circle-icon class="schema-alert-icon" />
          <div class="min-w-0 flex-1">
            <div v-if="bindConflict" class="font-bold">绑定冲突（409）</div>
            <div>{{ bindError || '授权或插件状态已变化，请重新检查后重试。' }}</div>
            <div v-if="bindConflict" class="mt-2 flex flex-wrap gap-2">
              <t-button size="small" variant="outline" :disabled="binding" @click="runPreflight">重新检查并刷新授权</t-button>
            </div>
          </div>
        </div>

        <div class="schema-wizard-actions">
          <div class="schema-wizard-actions-note">
            <check-circle-icon v-if="canBind" class="schema-alert-icon" />
            <info-circle-icon v-else class="schema-alert-icon" />
            <span v-if="hasIncompatible">存在不兼容项，绑定已禁止。</span>
            <span v-else-if="hasUnknown && !acceptUnknown">请先确认接受未知版本风险。</span>
            <span v-else-if="grantAllChecked && allGrantIds.length">已勾选全部操作，请确认后再绑定。</span>
            <span v-else>绑定后服务端会逐次校验授权与版本；可随时在控制台解绑或重置。</span>
          </div>
          <t-button theme="primary" :loading="binding" :disabled="!canBind" @click="bind">{{ bindLabel }}</t-button>
        </div>
      </template>
    </template>
  </section>
</template>

<style scoped>
@unocss;

.schema-wizard {
  display: flex;
  flex-direction: column;
  gap: 16px;
  padding: 16px;
  border: 1px solid var(--td-component-border);
  border-radius: 16px;
  background: var(--td-bg-color-secondarycontainer);
  min-width: 0;
}

.schema-wizard-head {
  display: flex;
  flex-direction: column;
  gap: 10px;
  min-width: 0;
}

@media (min-width: 768px) {
  .schema-wizard-head {
    flex-direction: row;
    align-items: flex-start;
    justify-content: space-between;
  }
}

.schema-wizard-title-row {
  display: flex;
  align-items: center;
  gap: 10px;
}

.schema-capsule {
  display: inline-block;
  flex: none;
  border-radius: 999px;
  background: var(--color-primary, var(--td-brand-color));
  opacity: 0.9;
}

.schema-wizard-title-row .schema-capsule {
  width: 6px;
  height: 20px;
  box-shadow: 0 0 8px var(--color-primary-light);
}

.schema-capsule--flat {
  width: 4px;
  height: 16px;
}

.schema-wizard-title {
  margin: 0;
  font-size: 16px;
  font-weight: 700;
  line-height: 1.4;
  color: var(--td-text-color-primary);
}

.schema-wizard-desc {
  margin: 8px 0 0;
  font-size: 13px;
  line-height: 1.6;
  color: var(--td-text-color-secondary);
  overflow-wrap: anywhere;
}

.schema-wizard-state {
  display: flex;
  flex-direction: column;
  align-items: center;
  justify-content: center;
  gap: 8px;
  padding: 26px 14px;
  border: 1px dashed var(--td-component-border);
  border-radius: 12px;
  background: var(--td-bg-color-container);
  color: var(--td-text-color-secondary);
  font-size: 13px;
  text-align: center;
}

.schema-empty-icon {
  font-size: 26px;
  opacity: 0.7;
}

.schema-field {
  display: flex;
  flex-direction: column;
  gap: 6px;
  min-width: 0;
}

.schema-label {
  font-size: 13px;
  font-weight: 600;
  line-height: 1.45;
  color: var(--td-text-color-primary);
}

.schema-desc {
  margin: 0;
  font-size: 12px;
  line-height: 1.55;
  color: var(--td-text-color-secondary);
  overflow-wrap: anywhere;
}

.schema-inline-alert {
  display: flex;
  align-items: flex-start;
  gap: 8px;
  padding: 10px 12px;
  border-radius: 10px;
  border: 1px solid var(--td-component-border);
  font-size: 13px;
  line-height: 1.55;
  overflow-wrap: anywhere;
}

.schema-inline-alert--danger {
  color: var(--td-error-color);
  border-color: var(--td-error-color);
  background: var(--td-bg-color-container);
}

.schema-inline-alert--warning {
  color: var(--td-warning-color);
  border-color: var(--td-warning-color);
  background: var(--td-bg-color-container);
}

.schema-inline-note {
  display: flex;
  align-items: flex-start;
  gap: 8px;
  padding: 10px 12px;
  border-radius: 10px;
  border: 1px dashed var(--td-component-border);
  background: var(--td-bg-color-container);
  font-size: 12px;
  line-height: 1.55;
  color: var(--td-text-color-secondary);
}

.schema-alert-icon {
  flex: none;
  margin-top: 2px;
  font-size: 16px;
  color: currentColor;
  opacity: 0.9;
}

.schema-selected-plugin {
  display: flex;
  align-items: flex-start;
  gap: 12px;
  padding: 12px;
  border: 1px solid var(--td-component-border);
  border-radius: 12px;
  background: var(--td-bg-color-container);
  min-width: 0;
}

.schema-selected-title-row {
  display: flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 8px;
  min-width: 0;
}

.schema-selected-name {
  font-size: 14px;
  font-weight: 700;
  color: var(--td-text-color-primary);
  overflow-wrap: anywhere;
}

.schema-selected-id {
  margin-top: 2px;
  font-family: ui-monospace, SFMono-Regular, Menlo, Consolas, monospace;
  font-size: 12px;
  color: var(--td-text-color-secondary);
  overflow-wrap: anywhere;
}

.schema-selected-meta {
  display: flex;
  flex-wrap: wrap;
  gap: 4px 12px;
  margin-top: 6px;
  font-size: 12px;
  line-height: 1.55;
  color: var(--td-text-color-secondary);
  overflow-wrap: anywhere;
}

.schema-wizard-block {
  display: flex;
  flex-direction: column;
  gap: 10px;
  padding: 12px;
  border: 1px solid var(--td-component-border);
  border-radius: 12px;
  background: var(--td-bg-color-container);
  min-width: 0;
}

.schema-block-head {
  display: flex;
  align-items: center;
  justify-content: space-between;
  flex-wrap: wrap;
  gap: 8px;
  min-width: 0;
}

.schema-block-title-row {
  display: flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 8px;
  min-width: 0;
}

.schema-block-title {
  margin: 0;
  font-size: 14px;
  font-weight: 700;
  line-height: 1.4;
  color: var(--td-text-color-primary);
}

.schema-check-list {
  list-style: none;
  margin: 0;
  padding: 0;
  display: flex;
  flex-direction: column;
  gap: 8px;
}

.schema-check-item {
  display: flex;
  align-items: flex-start;
  gap: 10px;
  padding: 9px 10px;
  border: 1px solid var(--td-component-border);
  border-left-width: 3px;
  border-radius: 10px;
  background: var(--td-bg-color-secondarycontainer);
  min-width: 0;
}

.schema-check-item--success {
  border-left-color: var(--td-success-color);
}

.schema-check-item--danger {
  border-left-color: var(--td-error-color);
}

.schema-check-item--warning {
  border-left-color: var(--td-warning-color);
}

.schema-check-main {
  display: flex;
  flex-direction: column;
  gap: 5px;
  min-width: 0;
  flex: 1;
}

.schema-check-title-row {
  display: flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 8px;
  min-width: 0;
}

.schema-check-title {
  font-size: 13px;
  font-weight: 600;
  line-height: 1.5;
  color: var(--td-text-color-primary);
  overflow-wrap: anywhere;
  word-break: break-word;
}

.schema-check-meta {
  display: flex;
  flex-wrap: wrap;
  gap: 2px 12px;
  font-size: 12px;
  line-height: 1.55;
  color: var(--td-text-color-secondary);
  overflow-wrap: anywhere;
}

.schema-check-legend {
  font-size: 12px;
  line-height: 1.55;
  color: var(--td-text-color-placeholder);
}

.schema-inline-code {
  padding: 1px 6px;
  border-radius: 6px;
  background: var(--td-bg-color-container);
  border: 1px solid var(--td-component-border);
  font-family: ui-monospace, SFMono-Regular, Menlo, Consolas, 'Liberation Mono', monospace;
  font-size: 12px;
  color: var(--td-text-color-primary);
  overflow-wrap: anywhere;
  word-break: break-word;
}

.schema-grant-group {
  display: flex;
  flex-direction: column;
  gap: 4px;
  width: 100%;
  min-width: 0;
}

.schema-grant-group-title {
  margin-top: 6px;
  font-size: 12px;
  font-weight: 600;
  color: var(--td-text-color-secondary);
}

.schema-grant-item {
  display: flex;
  align-items: flex-start;
  width: 100%;
  padding: 8px 9px;
  border: 1px solid var(--td-component-border);
  border-radius: 10px;
  background: var(--td-bg-color-secondarycontainer);
  min-height: 44px;
  min-width: 0;
}

.schema-grant-item :deep(.t-checkbox__label) {
  min-width: 0;
  flex: 1;
  white-space: normal;
  overflow-wrap: anywhere;
  word-break: break-word;
  line-height: 1.5;
}

.schema-grant-main {
  display: flex;
  flex-direction: column;
  gap: 4px;
  min-width: 0;
  width: 100%;
}

.schema-grant-head {
  display: flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 6px;
  min-width: 0;
}

.schema-grant-kind {
  font-size: 11px;
  line-height: 1.4;
  padding: 1px 6px;
  border-radius: 999px;
  border: 1px solid var(--td-component-border);
  color: var(--td-text-color-secondary);
  background: var(--td-bg-color-container);
  white-space: nowrap;
}

.schema-grant-kind--danger {
  color: var(--td-warning-color);
  border-color: var(--td-warning-color);
}

.schema-grant-detail {
  font-size: 12px;
  line-height: 1.55;
  color: var(--td-text-color-secondary);
  overflow-wrap: anywhere;
  word-break: break-word;
}

.schema-grant-template {
  font-family: ui-monospace, SFMono-Regular, Menlo, Consolas, 'Liberation Mono', monospace;
  font-size: 12px;
  color: var(--td-text-color-primary);
  overflow-wrap: anywhere;
  word-break: break-word;
}

.schema-wizard-actions {
  display: flex;
  flex-direction: column;
  gap: 10px;
  align-items: stretch;
  min-width: 0;
}

@media (min-width: 640px) {
  .schema-wizard-actions {
    flex-direction: row;
    align-items: center;
    justify-content: space-between;
  }
}

.schema-wizard-actions-note {
  display: flex;
  align-items: flex-start;
  gap: 6px;
  font-size: 12px;
  line-height: 1.55;
  color: var(--td-text-color-secondary);
  overflow-wrap: anywhere;
}
</style>
