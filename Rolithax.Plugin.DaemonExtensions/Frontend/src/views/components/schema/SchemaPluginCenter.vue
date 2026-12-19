<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue';
import { MessagePlugin } from 'tdesign-vue-next';
import {
  AddIcon,
  AppIcon,
  DeleteIcon,
  DownloadIcon,
  ErrorCircleIcon,
  InfoCircleIcon,
  LinkIcon,
  LockOnIcon,
  RefreshIcon,
  SearchIcon,
  UploadIcon,
} from 'tdesign-icons-vue-next';

import {
  getSchemaCatalog,
  getSchemaInstalled,
  getSchemaSources,
  importSchemaPlugin,
  installSchemaPlugin,
  putSchemaSources,
  uninstallSchemaPlugin,
} from '../../../api/schema';
import type {
  SchemaCatalog,
  SchemaCatalogEntry,
  SchemaInstalledPlugin,
} from '../../../api/model/schema';
import {
  SCHEMA_IMPORT_LIMIT_BYTES,
  authorsText,
  filterCatalogEntries,
  formatBytes,
  getSchemaErrorInfo,
  prettySource,
  shortDigest,
  shortRevision,
} from '../../../utils/schema';
import SchemaPluginIcon from './SchemaPluginIcon.vue';

type CenterView = 'installed' | 'catalog' | 'sources';

const props = withDefaults(defineProps<{ isAdmin: boolean; runtimeAvailable?: boolean }>(), {
  runtimeAvailable: true,
});

const view = ref<CenterView>('installed');
const refreshing = ref(false);

const sources = ref<string[]>([]);
const sourcesLoading = ref(false);
const sourcesError = ref('');

const installed = ref<SchemaInstalledPlugin[]>([]);
const installedLoading = ref(false);
const installedError = ref('');

const catalog = ref<SchemaCatalog | null>(null);
const catalogLoading = ref(false);
const catalogError = ref('');
const selectedSource = ref('');
const keyword = ref('');

const installTarget = ref<{ entry: SchemaCatalogEntry; source: string } | null>(null);
const installVisible = ref(false);
const installing = ref(false);
const installError = ref('');

const uninstallTarget = ref<SchemaInstalledPlugin | null>(null);
const uninstallVisible = ref(false);
const uninstalling = ref(false);
const uninstallError = ref('');

const importVisible = ref(false);
const importing = ref(false);
const importError = ref('');
const importFile = ref<File | null>(null);
const importFileError = ref('');
const importInput = ref<HTMLInputElement | null>(null);

const newSource = ref('');
const sourceSaving = ref(false);
const sourceError = ref('');
const sourceRemoveTarget = ref<string | null>(null);
const sourceRemoveVisible = ref(false);
const sourceRemoving = ref(false);
const sourceRemoveError = ref('');

let catalogSeq = 0;
let installedSeq = 0;
let sourcesSeq = 0;
let disposed = false;

const canManage = computed(() => props.isAdmin);
const installedById = computed<Record<string, SchemaInstalledPlugin>>(() => {
  const map: Record<string, SchemaInstalledPlugin> = {};
  for (const item of installed.value) map[item.id] = item;
  return map;
});
const sourceOptions = computed(() =>
  sources.value.map((source) => ({ label: prettySource(source), value: source })),
);
const filteredEntries = computed(() => filterCatalogEntries(catalog.value?.entries || [], keyword.value));
const hasKeyword = computed(() => keyword.value.trim().length > 0);
const catalogCountText = computed(() => {
  const total = catalog.value?.entries?.length || 0;
  const shown = filteredEntries.value.length;
  return hasKeyword.value ? `筛选 ${shown} / 共 ${total} 个插件` : `共 ${total} 个插件`;
});
const canInstall = computed(() => props.isAdmin && props.runtimeAvailable);

function homepageOf(url?: string | null): string {
  return typeof url === 'string' && /^https?:\/\//i.test(url) ? url : '';
}

function entryIcon(entry: SchemaCatalogEntry): string | null {
  return installedById.value[entry.id]?.iconUrl || entry.iconUrl || null;
}

async function loadSources(): Promise<boolean> {
  const token = ++sourcesSeq;
  sourcesLoading.value = true;
  sourcesError.value = '';
  try {
    const result = await getSchemaSources();
    if (disposed || token !== sourcesSeq) return false;
    sources.value = result.sources;
    if (!selectedSource.value || !result.sources.includes(selectedSource.value)) {
      selectedSource.value = result.sources[0] || '';
    }
    return true;
  } catch (e) {
    if (disposed || token !== sourcesSeq) return false;
    sourcesError.value = getSchemaErrorInfo(e, '读取插件源失败').message;
    return false;
  } finally {
    if (!disposed && token === sourcesSeq) sourcesLoading.value = false;
  }
}

async function loadInstalled() {
  const token = ++installedSeq;
  installedLoading.value = true;
  installedError.value = '';
  try {
    const result = await getSchemaInstalled();
    if (disposed || token !== installedSeq) return;
    installed.value = result.installed;
  } catch (e) {
    if (disposed || token !== installedSeq) return;
    installedError.value = getSchemaErrorInfo(e, '读取已安装插件失败').message;
  } finally {
    if (!disposed && token === installedSeq) installedLoading.value = false;
  }
}

async function loadCatalog(source?: string) {
  const target = source === undefined ? selectedSource.value : source;
  if (source !== undefined) selectedSource.value = source;
  const token = ++catalogSeq;
  if (!target) {
    catalog.value = null;
    catalogError.value = '';
    catalogLoading.value = false;
    return;
  }
  catalogLoading.value = true;
  catalogError.value = '';
  try {
    const result = await getSchemaCatalog(target);
    if (disposed || token !== catalogSeq) return;
    catalog.value = result;
  } catch (e) {
    if (disposed || token !== catalogSeq) return;
    catalog.value = null;
    catalogError.value = getSchemaErrorInfo(e, '读取插件仓库失败').message;
  } finally {
    if (!disposed && token === catalogSeq) catalogLoading.value = false;
  }
}

async function bootstrap() {
  const sourcesOk = await loadSources();
  const jobs: Promise<void>[] = [loadInstalled()];
  if (sourcesOk && sources.value.length) jobs.push(loadCatalog(selectedSource.value));
  else {
    catalog.value = null;
    catalogError.value = '';
    catalogLoading.value = false;
  }
  await Promise.all(jobs);
}

async function refreshAll() {
  if (refreshing.value) return;
  refreshing.value = true;
  try {
    const sourcesOk = await loadSources();
    const jobs: Promise<void>[] = [loadInstalled()];
    if (sourcesOk && sources.value.length) jobs.push(loadCatalog(selectedSource.value));
    else if (sourcesOk && !sources.value.length) {
      catalogSeq += 1;
      catalog.value = null;
      catalogError.value = '';
      catalogLoading.value = false;
    }
    await Promise.all(jobs);
  } finally {
    refreshing.value = false;
  }
}

function onSourceSelect(value: unknown) {
  const source = String(value ?? '');
  if (!source || source === selectedSource.value) return;
  selectedSource.value = source;
  keyword.value = '';
  void loadCatalog(source);
}

function clearKeyword() {
  keyword.value = '';
}

function openInstall(entry: SchemaCatalogEntry) {
  if (!canInstall.value) {
    if (!props.isAdmin) MessagePlugin.warning('仅管理员可以安装插件');
    else MessagePlugin.warning('Schema 运行时不可用，暂时无法安装插件');
    return;
  }
  installError.value = '';
  installTarget.value = { entry, source: catalog.value?.source || selectedSource.value };
  installVisible.value = true;
}

async function confirmInstall() {
  const target = installTarget.value;
  if (!target || installing.value) return;
  if (!canInstall.value) return;
  installing.value = true;
  installError.value = '';
  try {
    const result = await installSchemaPlugin(target.source, target.entry.id);
    const index = installed.value.findIndex((item) => item.id === result.installed.id);
    if (index >= 0) installed.value.splice(index, 1, result.installed);
    else installed.value.push(result.installed);
    installVisible.value = false;
    MessagePlugin.success(`已安装 ${result.installed.name || result.installed.id}${result.installed.version ? ` v${result.installed.version}` : ''}`);
    await Promise.all([loadInstalled(), loadCatalog(target.source)]);
  } catch (e) {
    installError.value = getSchemaErrorInfo(e, '安装插件失败').message;
  } finally {
    installing.value = false;
  }
}

function askUninstall(item: SchemaInstalledPlugin) {
  if (!props.isAdmin) return;
  uninstallError.value = '';
  uninstallTarget.value = item;
  uninstallVisible.value = true;
}

async function confirmUninstall() {
  const target = uninstallTarget.value;
  if (!target || uninstalling.value) return;
  uninstalling.value = true;
  uninstallError.value = '';
  try {
    await uninstallSchemaPlugin(target.id);
    installed.value = installed.value.filter((item) => item.id !== target.id);
    uninstallVisible.value = false;
    MessagePlugin.success(`已卸载 ${target.name || target.id}`);
    await Promise.all([loadInstalled(), loadCatalog()]);
  } catch (e) {
    uninstallError.value = getSchemaErrorInfo(e, '卸载插件失败').message;
  } finally {
    uninstalling.value = false;
  }
}

function openImport() {
  if (!canInstall.value) {
    if (!props.isAdmin) MessagePlugin.warning('仅管理员可以导入插件');
    else MessagePlugin.warning('Schema 运行时不可用，暂时无法导入插件');
    return;
  }
  importError.value = '';
  importFile.value = null;
  importFileError.value = '';
  if (importInput.value) importInput.value.value = '';
  importVisible.value = true;
}

function pickImportFile() {
  if (importing.value) return;
  const input = importInput.value;
  if (!input) return;
  input.value = '';
  input.click();
}

function onImportFileChange(event: Event) {
  const input = event.target as HTMLInputElement | null;
  const file = input?.files?.[0] || null;
  importFileError.value = '';
  importError.value = '';
  if (!file) {
    importFile.value = null;
    return;
  }
  if (!/\.zip$/i.test(file.name)) {
    importFile.value = null;
    importFileError.value = '仅支持 .zip 插件包';
    if (input) input.value = '';
    return;
  }
  if (file.size <= 0) {
    importFile.value = null;
    importFileError.value = '所选文件为空';
    if (input) input.value = '';
    return;
  }
  if (file.size > SCHEMA_IMPORT_LIMIT_BYTES) {
    importFile.value = null;
    importFileError.value = `文件大小 ${formatBytes(file.size)} 超过 128 MiB 上限`;
    if (input) input.value = '';
    return;
  }
  importFile.value = file;
}

async function confirmImport() {
  if (importing.value) return;
  const file = importFile.value;
  importError.value = '';
  importFileError.value = '';
  if (!file) {
    importFileError.value = '请先选择要导入的 .zip 插件包';
    return;
  }
  if (file.size > SCHEMA_IMPORT_LIMIT_BYTES) {
    importFileError.value = `文件大小 ${formatBytes(file.size)} 超过 128 MiB 上限`;
    return;
  }
  importing.value = true;
  try {
    const result = await importSchemaPlugin(file);
    importVisible.value = false;
    importFile.value = null;
    if (importInput.value) importInput.value.value = '';
    MessagePlugin.success(`已导入 ${result.installed.name || result.installed.id}${result.installed.version ? ` v${result.installed.version}` : ''}`);
    await Promise.all([loadInstalled(), loadCatalog()]);
  } catch (e) {
    importError.value = getSchemaErrorInfo(e, '导入插件失败').message;
  } finally {
    importing.value = false;
  }
}

async function addSource() {
  if (!canManage.value || sourceSaving.value) return;
  sourceError.value = '';
  const value = newSource.value.trim();
  if (!value) {
    sourceError.value = '请输入插件源地址';
    return;
  }
  if (/\s/.test(value)) {
    sourceError.value = '地址不能包含空白字符';
    return;
  }
  if (!/^https?:\/\//i.test(value)) {
    sourceError.value = '请输入以 https:// 开头的 GitHub/GitLab 仓库或 README.md 地址';
    return;
  }
  if (sources.value.includes(value)) {
    sourceError.value = '该插件源已在列表中';
    return;
  }
  sourceSaving.value = true;
  try {
    const result = await putSchemaSources([...sources.value, value]);
    sources.value = result.sources;
    newSource.value = '';
    MessagePlugin.success('插件源已添加');
    if (!selectedSource.value || !sources.value.includes(selectedSource.value)) {
      selectedSource.value = sources.value[0] || '';
    }
    await loadCatalog(selectedSource.value);
  } catch (e) {
    sourceError.value = getSchemaErrorInfo(e, '保存插件源失败').message;
  } finally {
    sourceSaving.value = false;
  }
}

function askRemoveSource(source: string) {
  if (!canManage.value) return;
  sourceRemoveError.value = '';
  sourceRemoveTarget.value = source;
  sourceRemoveVisible.value = true;
}

async function confirmRemoveSource() {
  const target = sourceRemoveTarget.value;
  if (!target || sourceRemoving.value) return;
  sourceRemoving.value = true;
  sourceRemoveError.value = '';
  try {
    const next = sources.value.filter((item) => item !== target);
    const result = await putSchemaSources(next);
    sources.value = result.sources;
    sourceRemoveVisible.value = false;
    MessagePlugin.success('插件源已移除');
    if (!sources.value.includes(selectedSource.value)) {
      selectedSource.value = sources.value[0] || '';
    }
    if (selectedSource.value) await loadCatalog(selectedSource.value);
    else {
      catalogSeq += 1;
      catalog.value = null;
      catalogError.value = '';
      catalogLoading.value = false;
    }
  } catch (e) {
    sourceRemoveError.value = getSchemaErrorInfo(e, '移除插件源失败').message;
  } finally {
    sourceRemoving.value = false;
  }
}

function browseSource(source: string) {
  view.value = 'catalog';
  if (source !== selectedSource.value) {
    selectedSource.value = source;
    keyword.value = '';
    void loadCatalog(source);
  }
}

watch(
  () => props.isAdmin,
  (admin) => {
    if (!admin && view.value === 'sources') view.value = 'catalog';
  },
);

onMounted(() => {
  disposed = false;
  void bootstrap();
});

onBeforeUnmount(() => {
  disposed = true;
  catalogSeq += 1;
  installedSeq += 1;
  sourcesSeq += 1;
});
</script>

<template>
  <section class="schema-center flex flex-col gap-4 min-w-0">
    <div class="schema-center-head">
      <div class="min-w-0">
        <div class="schema-heading-row">
          <span class="schema-capsule schema-capsule--glow" aria-hidden="true"></span>
          <h3 class="schema-heading">插件中心</h3>
        </div>
        <p class="schema-heading-desc">
          管理已安装的 Schema 插件、浏览插件仓库，以及维护管理员配置的插件源。安装后可到“控制台面板”为实例绑定并授权。
        </p>
      </div>
      <div class="schema-center-actions">
        <t-button variant="outline" size="small" :loading="refreshing" @click="refreshAll">
          <template #icon><refresh-icon /></template>
          刷新
        </t-button>
        <t-button v-if="isAdmin" theme="primary" size="small" :disabled="!runtimeAvailable" @click="openImport">
          <template #icon><upload-icon /></template>
          导入 ZIP
        </t-button>
      </div>
    </div>

    <div class="schema-center-toolbar">
      <t-radio-group v-model="view" variant="default-filled" size="small">
        <t-radio-button value="installed">
          <span class="schema-tab-label">已安装 <span class="schema-tab-count">{{ installed.length }}</span></span>
        </t-radio-button>
        <t-radio-button value="catalog">
          <span class="schema-tab-label">浏览仓库</span>
        </t-radio-button>
        <t-radio-button v-if="isAdmin" value="sources">
          <span class="schema-tab-label">插件源 <span class="schema-tab-count">{{ sources.length }}</span></span>
        </t-radio-button>
      </t-radio-group>
      <span v-if="!isAdmin" class="schema-readonly-hint">
        <lock-on-icon />
        当前账号仅可浏览；安装、导入、卸载与插件源管理需管理员
      </span>
      <span v-else-if="!runtimeAvailable" class="schema-readonly-hint">Schema 运行时不可用：安装与导入暂不可用</span>
    </div>

    <!-- 已安装 -->
    <template v-if="view === 'installed'">
      <div v-if="installedLoading && !installed.length" class="schema-state-card">正在读取已安装插件…</div>
      <div v-else-if="installedError" class="schema-inline-alert schema-inline-alert--danger" role="alert">
        <error-circle-icon class="schema-alert-icon" />
        <div class="min-w-0 flex-1">
          <div>读取已安装插件失败：{{ installedError }}</div>
          <div class="mt-2">
            <t-button size="small" variant="outline" :loading="installedLoading" @click="loadInstalled">重试</t-button>
          </div>
        </div>
      </div>
      <div v-else-if="!installed.length" class="schema-state-card schema-state-card--empty">
        <app-icon class="schema-empty-icon" />
        <div class="font-bold">尚未安装 Schema 插件</div>
        <div class="schema-desc">
          {{ isAdmin ? '从插件仓库安装或导入本地 ZIP 后，即可在控制台面板为实例绑定并授权操作。' : '请联系管理员安装插件；你可以在“浏览仓库”中查看当前可用的插件。' }}
        </div>
        <div class="flex flex-wrap justify-center gap-2">
          <t-button v-if="isAdmin" size="small" theme="primary" :disabled="!runtimeAvailable" @click="openImport">
            <template #icon><upload-icon /></template>
            导入 ZIP
          </t-button>
          <t-button size="small" variant="outline" @click="view = 'catalog'">浏览仓库</t-button>
        </div>
      </div>
      <template v-else>
        <div class="schema-summary-line">
          已安装 {{ installed.length }} 个插件；绑定、授权与解绑请前往“控制台面板”。
        </div>
        <div class="schema-card-grid">
          <article v-for="item in installed" :key="item.id" class="schema-plugin-card">
            <div class="schema-plugin-main">
              <SchemaPluginIcon :path="item.iconUrl" :label="item.name || item.id" :size="48" />
              <div class="schema-plugin-info">
                <div class="schema-plugin-title-row">
                  <h4 class="schema-plugin-name">{{ item.name || item.id }}</h4>
                  <t-tag size="small" variant="light" theme="primary">v{{ item.version || '—' }}</t-tag>
                </div>
                <div class="schema-plugin-id">{{ item.id }}</div>
                <p class="schema-plugin-desc">{{ item.description || '该插件未提供描述。' }}</p>
                <div class="schema-plugin-meta">
                  <span v-if="item.engine">引擎 {{ item.engine }}</span>
                  <span v-if="item.sdkVersion != null">SDK {{ item.sdkVersion }}</span>
                  <span v-if="item.authors?.length">作者 {{ authorsText(item.authors) }}</span>
                  <span v-if="item.license">许可 {{ item.license }}</span>
                </div>
              </div>
            </div>
            <div class="schema-plugin-footer">
              <div class="schema-plugin-source">
                <span>摘要 <code class="schema-inline-code">{{ shortDigest(item.digest) }}</code></span>
                <span>
                  来源
                  {{ item.source ? prettySource(item.source) : '本地导入' }}
                  <template v-if="item.source && item.revision"> · 版本 {{ shortRevision(item.revision) }}</template>
                </span>
              </div>
              <div class="schema-plugin-actions">
                <a
                  v-if="homepageOf(item.homepage)"
                  class="schema-link"
                  :href="homepageOf(item.homepage)"
                  target="_blank"
                  rel="noopener noreferrer"
                >
                  <link-icon /> 项目主页
                </a>
                <t-button
                  v-if="isAdmin"
                  size="small"
                  theme="danger"
                  variant="outline"
                  :disabled="installing || uninstalling"
                  @click="askUninstall(item)"
                >
                  <template #icon><delete-icon /></template>
                  卸载
                </t-button>
              </div>
            </div>
          </article>
        </div>
      </template>
    </template>

    <!-- 浏览仓库 -->
    <template v-else-if="view === 'catalog'">
      <div v-if="sourcesLoading && !sources.length" class="schema-state-card">正在读取插件源…</div>
      <div v-else-if="sourcesError && !sources.length" class="schema-inline-alert schema-inline-alert--danger" role="alert">
        <error-circle-icon class="schema-alert-icon" />
        <div class="min-w-0 flex-1">
          <div>读取插件源失败：{{ sourcesError }}</div>
          <div class="mt-2">
            <t-button size="small" variant="outline" :loading="sourcesLoading" @click="refreshAll">重试</t-button>
          </div>
        </div>
      </div>
      <div v-else-if="!sources.length" class="schema-state-card schema-state-card--empty">
        <link-icon class="schema-empty-icon" />
        <div class="font-bold">尚未配置插件源</div>
        <div class="schema-desc">
          {{ isAdmin ? '添加 GitHub / GitLab 仓库或 HTTPS README.md 地址后，即可浏览并安装仓库中的 Schema 插件。' : '请联系管理员配置插件源；配置后可在此浏览仓库中的插件。' }}
        </div>
        <t-button v-if="isAdmin" size="small" theme="primary" @click="view = 'sources'">去添加插件源</t-button>
      </div>
      <template v-else>
        <div class="schema-catalog-toolbar">
          <t-select
            class="schema-source-select"
            :model-value="selectedSource"
            :options="sourceOptions"
            :loading="catalogLoading || sourcesLoading"
            placeholder="选择插件源"
            aria-label="选择插件源"
            @update:model-value="onSourceSelect"
          />
          <t-input
            v-model="keyword"
            class="schema-search-input"
            placeholder="搜索插件名称、ID、描述或作者"
            clearable
            aria-label="搜索插件"
          >
            <template #prefix-icon><search-icon /></template>
          </t-input>
          <span class="schema-catalog-count">{{ catalogCountText }}</span>
        </div>

        <div v-if="catalogError" class="schema-inline-alert schema-inline-alert--danger" role="alert">
          <error-circle-icon class="schema-alert-icon" />
          <div class="min-w-0 flex-1">
            <div>读取插件仓库失败：{{ catalogError }}</div>
            <div class="mt-2">
              <t-button size="small" variant="outline" :loading="catalogLoading" @click="loadCatalog(selectedSource)">重试</t-button>
            </div>
          </div>
        </div>

        <div v-else-if="catalogLoading && !catalog" class="schema-state-card">正在读取插件仓库…</div>

        <template v-else-if="catalog">
          <div class="schema-repo-head">
            <div class="min-w-0">
              <div class="schema-repo-title-row">
                <h4 class="schema-repo-name">{{ catalog.name || prettySource(catalog.source) }}</h4>
                <t-tag v-if="catalog.revision" size="small" variant="light" theme="default">
                  revision {{ shortRevision(catalog.revision) }}
                </t-tag>
                <t-tag v-if="catalogLoading" size="small" variant="light" theme="primary">刷新中</t-tag>
              </div>
              <p v-if="catalog.description" class="schema-repo-desc">{{ catalog.description }}</p>
              <div class="schema-repo-source"><link-icon /> {{ catalog.source || selectedSource }}</div>
            </div>
          </div>

          <div v-if="!filteredEntries.length" class="schema-state-card schema-state-card--empty">
            <search-icon v-if="hasKeyword" class="schema-empty-icon" />
            <app-icon v-else class="schema-empty-icon" />
            <div class="font-bold">{{ hasKeyword ? `没有匹配“${keyword.trim()}”的插件` : '该仓库暂无插件' }}</div>
            <div class="schema-desc">
              {{ hasKeyword ? '可尝试更短的关键词，或清除搜索查看该仓库的全部插件。' : '仓库索引为空；可切换其他插件源或刷新后重试。' }}
            </div>
            <t-button v-if="hasKeyword" size="small" variant="outline" @click="clearKeyword">清除搜索</t-button>
          </div>

          <div v-else class="schema-card-grid">
            <article v-for="entry in filteredEntries" :key="entry.id" class="schema-plugin-card">
              <div class="schema-plugin-main">
                <SchemaPluginIcon :path="entryIcon(entry)" :label="entry.name || entry.id" :size="48" />
                <div class="schema-plugin-info">
                  <div class="schema-plugin-title-row">
                    <h4 class="schema-plugin-name">{{ entry.name || entry.id }}</h4>
                    <t-tag size="small" variant="light" theme="primary">v{{ entry.version || '—' }}</t-tag>
                    <t-tag v-if="installedById[entry.id]" size="small" variant="light" theme="success">
                      已安装 v{{ installedById[entry.id].version || '—' }}
                    </t-tag>
                    <t-tag
                      v-else-if="entry.installed"
                      size="small"
                      variant="light"
                      theme="success"
                    >
                      已安装
                    </t-tag>
                  </div>
                  <div class="schema-plugin-id">{{ entry.id }}</div>
                  <p class="schema-plugin-desc">{{ entry.description || '该插件未提供描述。' }}</p>
                  <div class="schema-plugin-meta">
                    <span v-if="entry.engine">引擎 {{ entry.engine }}</span>
                    <span v-if="entry.sdkVersion != null">SDK {{ entry.sdkVersion }}</span>
                    <span v-if="entry.authors?.length">作者 {{ authorsText(entry.authors) }}</span>
                    <span v-if="entry.license">许可 {{ entry.license }}</span>
                  </div>
                </div>
              </div>
              <div class="schema-plugin-footer">
                <div class="schema-plugin-source">
                  <span v-if="installedById[entry.id]">
                    当前已安装 v{{ installedById[entry.id].version || '—' }}
                    <template v-if="entry.version && installedById[entry.id].version !== entry.version">
                      · 仓库提供 v{{ entry.version }}
                    </template>
                  </span>
                  <span v-else>来源 {{ prettySource(catalog.source || selectedSource) }}</span>
                </div>
                <div class="schema-plugin-actions">
                  <a
                    v-if="homepageOf(entry.homepage)"
                    class="schema-link"
                    :href="homepageOf(entry.homepage)"
                    target="_blank"
                    rel="noopener noreferrer"
                  >
                    <link-icon /> 项目主页
                  </a>
                  <t-button
                    v-if="isAdmin"
                    size="small"
                    :theme="installedById[entry.id] ? 'default' : 'primary'"
                    :variant="installedById[entry.id] ? 'outline' : 'base'"
                    :disabled="!canInstall || installing"
                    :title="!runtimeAvailable ? 'Schema 运行时不可用' : ''"
                    @click="openInstall(entry)"
                  >
                    <template #icon><download-icon /></template>
                    {{
                      installedById[entry.id]
                        ? installedById[entry.id].version !== entry.version
                          ? '更新安装'
                          : '重新安装'
                        : '安装'
                    }}
                  </t-button>
                </div>
              </div>
            </article>
          </div>
        </template>
      </template>
    </template>

    <!-- 插件源管理 -->
    <template v-else-if="view === 'sources' && isAdmin">
      <div class="schema-source-intro">
        <div class="schema-block-title-row">
          <span class="schema-capsule schema-capsule--flat" aria-hidden="true"></span>
          <h4 class="schema-source-title">插件源</h4>
        </div>
        <p class="schema-desc">
          支持 GitHub / GitLab 仓库地址，或 HTTPS README.md 地址；保存时由服务端按原生客户端的 NormalizeSource 规则规范化。
          移除来源只影响后续浏览与安装，不会卸载已安装的插件。
        </p>
      </div>

      <div class="schema-source-add">
        <t-input
          v-model="newSource"
          placeholder="https://github.com/owner/rolithax-schema-plugins"
          clearable
          :disabled="sourceSaving"
          aria-label="新增插件源地址"
          @enter="addSource"
        />
        <t-button theme="primary" :loading="sourceSaving" :disabled="!newSource.trim()" @click="addSource">
          <template #icon><add-icon /></template>
          添加源
        </t-button>
      </div>
      <div v-if="sourceError" class="schema-inline-alert schema-inline-alert--danger" role="alert">
        <error-circle-icon class="schema-alert-icon" />
        <span class="min-w-0">{{ sourceError }}</span>
      </div>

      <div v-if="sourcesLoading && !sources.length" class="schema-state-card">正在读取插件源…</div>
      <div v-else-if="sourcesError" class="schema-inline-alert schema-inline-alert--danger" role="alert">
        <error-circle-icon class="schema-alert-icon" />
        <div class="min-w-0 flex-1">
          <div>读取插件源失败：{{ sourcesError }}</div>
          <div class="mt-2">
            <t-button size="small" variant="outline" :loading="sourcesLoading" @click="loadSources">重试</t-button>
          </div>
        </div>
      </div>
      <div v-else-if="!sources.length" class="schema-state-card schema-state-card--empty">
        <link-icon class="schema-empty-icon" />
        <div class="font-bold">还没有配置插件源</div>
        <div class="schema-desc">在上方输入仓库或 README 地址并添加；保存后即可在“浏览仓库”中查看该来源的插件。</div>
      </div>
      <ul v-else class="schema-source-list">
        <li v-for="(source, index) in sources" :key="source" class="schema-source-item">
          <div class="schema-source-item-main">
            <span class="schema-source-index">{{ index + 1 }}</span>
            <div class="min-w-0 flex-1">
              <div class="schema-source-url">{{ source }}</div>
              <div class="schema-source-meta">
                <span>{{ prettySource(source) }}</span>
                <t-tag v-if="source === selectedSource" size="small" variant="light" theme="primary">当前浏览源</t-tag>
              </div>
            </div>
          </div>
          <div class="schema-source-item-actions">
            <t-button size="small" variant="outline" :disabled="sourceSaving || sourceRemoving" @click="browseSource(source)">
              浏览
            </t-button>
            <t-button
              size="small"
              theme="danger"
              variant="text"
              :disabled="sourceSaving || sourceRemoving"
              @click="askRemoveSource(source)"
            >
              <template #icon><delete-icon /></template>
              移除
            </t-button>
          </div>
        </li>
      </ul>
    </template>

    <!-- 安装确认 -->
    <t-dialog
      v-model:visible="installVisible"
      attach="body"
      width="min(580px, 92vw)"
      header="安装 Schema 插件"
      :confirm-btn="{
        content: installedById[installTarget?.entry.id || ''] ? '确认安装 / 覆盖' : '确认安装',
        theme: 'primary',
        loading: installing,
        disabled: installing,
      }"
      :cancel-btn="{ content: '取消', disabled: installing }"
      :close-on-overlay-click="!installing"
      :close-btn="!installing"
      @confirm="confirmInstall"
    >
      <div v-if="installTarget" class="flex flex-col gap-3">
        <p class="schema-dialog-p">
          将从所选插件源下载并校验插件包，安装到本机插件库。安装完成后，管理员可在“控制台面板”为实例绑定并勾选授权。
        </p>
        <div class="schema-dialog-plugin">
          <SchemaPluginIcon
            :path="entryIcon(installTarget.entry)"
            :label="installTarget.entry.name || installTarget.entry.id"
            :size="44"
          />
          <div class="min-w-0 flex-1">
            <div class="schema-dialog-plugin-name">{{ installTarget.entry.name || installTarget.entry.id }}</div>
            <div class="schema-dialog-plugin-meta">
              {{ installTarget.entry.id }} · v{{ installTarget.entry.version || '—' }}
            </div>
          </div>
        </div>
        <p v-if="installTarget.entry.description" class="schema-dialog-p schema-dialog-p--muted">
          {{ installTarget.entry.description }}
        </p>
        <div class="schema-dialog-target">
          <div>来源：{{ installTarget.source }}</div>
          <div v-if="installedById[installTarget.entry.id]">
            将覆盖当前已安装版本 v{{ installedById[installTarget.entry.id].version || '—' }}；对应绑定可能需要重新检查兼容性。
          </div>
        </div>
        <div v-if="installError" class="schema-inline-alert schema-inline-alert--danger" role="alert">
          <error-circle-icon class="schema-alert-icon" />
          <span class="min-w-0">{{ installError }}</span>
        </div>
      </div>
    </t-dialog>

    <!-- 卸载确认 -->
    <t-dialog
      v-model:visible="uninstallVisible"
      attach="body"
      width="min(580px, 92vw)"
      header="卸载 Schema 插件"
      theme="danger"
      :confirm-btn="{ content: '确认卸载', theme: 'danger', loading: uninstalling, disabled: uninstalling }"
      :cancel-btn="{ content: '取消', disabled: uninstalling }"
      :close-on-overlay-click="!uninstalling"
      :close-btn="!uninstalling"
      @confirm="confirmUninstall"
    >
      <div v-if="uninstallTarget" class="flex flex-col gap-3">
        <p class="schema-dialog-p">
          卸载后将移除该插件及其在所有实例上的绑定，相关授权立即失效；此操作不可恢复，但可以稍后从插件源重新安装。
        </p>
        <div class="schema-dialog-target">
          <div>插件：{{ uninstallTarget.name || uninstallTarget.id }}</div>
          <div>标识：{{ uninstallTarget.id }} · v{{ uninstallTarget.version || '—' }}</div>
          <div>摘要：{{ shortDigest(uninstallTarget.digest, 20) }}</div>
        </div>
        <div v-if="uninstallError" class="schema-inline-alert schema-inline-alert--danger" role="alert">
          <error-circle-icon class="schema-alert-icon" />
          <span class="min-w-0">{{ uninstallError }}</span>
        </div>
      </div>
    </t-dialog>

    <!-- 导入 ZIP -->
    <t-dialog
      v-model:visible="importVisible"
      attach="body"
      width="min(580px, 92vw)"
      header="导入本地插件 ZIP"
      :confirm-btn="{
        content: importing ? '正在导入…' : '导入插件',
        theme: 'primary',
        loading: importing,
        disabled: importing || !importFile,
      }"
      :cancel-btn="{ content: '取消', disabled: importing }"
      :close-on-overlay-click="!importing"
      :close-btn="!importing"
      @confirm="confirmImport"
    >
      <div class="flex flex-col gap-3">
        <p class="schema-dialog-p">
          选择由 Rolithax Schema SDK 打包的 ZIP 插件包（≤ 128 MiB）。服务端会校验清单、资产与脚本；导入成功后可在“控制台面板”绑定使用。
        </p>
        <input
          ref="importInput"
          type="file"
          accept=".zip,application/zip"
          class="schema-hidden-input"
          aria-label="选择插件 ZIP 文件"
          @change="onImportFileChange"
        />
        <div class="schema-import-picker">
          <t-button variant="outline" :disabled="importing" @click="pickImportFile">
            <template #icon><upload-icon /></template>
            {{ importFile ? '重新选择文件' : '选择 ZIP 文件' }}
          </t-button>
          <div class="min-w-0 flex-1">
            <template v-if="importFile">
              <div class="schema-import-file-name">{{ importFile.name }}</div>
              <div class="schema-desc">{{ formatBytes(importFile.size) }} · 准备导入</div>
            </template>
            <span v-else class="schema-desc">尚未选择文件；仅接受 .zip，单文件不超过 128 MiB。</span>
          </div>
        </div>
        <div v-if="importFileError" class="schema-inline-alert schema-inline-alert--danger" role="alert">
          <error-circle-icon class="schema-alert-icon" />
          <span class="min-w-0">{{ importFileError }}</span>
        </div>
        <div v-if="importing" class="schema-inline-note">
          <info-circle-icon class="schema-alert-icon" />
          <span>正在上传并校验插件包，请保持页面打开；大文件可能需要数十秒。</span>
        </div>
        <div v-if="importError" class="schema-inline-alert schema-inline-alert--danger" role="alert">
          <error-circle-icon class="schema-alert-icon" />
          <span class="min-w-0">{{ importError }}</span>
        </div>
      </div>
    </t-dialog>

    <!-- 移除来源确认 -->
    <t-dialog
      v-model:visible="sourceRemoveVisible"
      attach="body"
      width="min(580px, 92vw)"
      header="移除插件源"
      theme="danger"
      :confirm-btn="{ content: '确认移除', theme: 'danger', loading: sourceRemoving, disabled: sourceRemoving }"
      :cancel-btn="{ content: '取消', disabled: sourceRemoving }"
      :close-on-overlay-click="!sourceRemoving"
      :close-btn="!sourceRemoving"
      @confirm="confirmRemoveSource"
    >
      <div class="flex flex-col gap-3">
        <p class="schema-dialog-p">移除后不再从该来源浏览或安装插件；已安装的插件不会受到影响。</p>
        <div class="schema-dialog-target">
          <div class="break-all">{{ sourceRemoveTarget }}</div>
        </div>
        <div v-if="sourceRemoveError" class="schema-inline-alert schema-inline-alert--danger" role="alert">
          <error-circle-icon class="schema-alert-icon" />
          <span class="min-w-0">{{ sourceRemoveError }}</span>
        </div>
      </div>
    </t-dialog>
  </section>
</template>

<style scoped>
@unocss;

.schema-center-head {
  display: flex;
  flex-direction: column;
  gap: 12px;
  min-width: 0;
}

@media (min-width: 768px) {
  .schema-center-head {
    flex-direction: row;
    align-items: flex-start;
    justify-content: space-between;
    gap: 20px;
  }
}

.schema-heading-row {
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

.schema-capsule--glow {
  width: 6px;
  height: 20px;
  box-shadow: 0 0 8px var(--color-primary-light);
}

.schema-capsule--flat {
  width: 4px;
  height: 16px;
}

.schema-heading {
  margin: 0;
  font-size: 16px;
  font-weight: 700;
  line-height: 1.4;
  color: var(--td-text-color-primary);
}

.schema-heading-desc {
  margin: 8px 0 0;
  font-size: 13px;
  line-height: 1.6;
  color: var(--td-text-color-secondary);
  overflow-wrap: anywhere;
}

.schema-center-actions {
  display: flex;
  flex-wrap: wrap;
  gap: 8px;
  flex: none;
}

.schema-center-toolbar {
  display: flex;
  flex-direction: column;
  gap: 8px;
  min-width: 0;
}

@media (min-width: 900px) {
  .schema-center-toolbar {
    flex-direction: row;
    align-items: center;
    justify-content: space-between;
  }
}

.schema-tab-label {
  display: inline-flex;
  align-items: center;
  gap: 5px;
}

.schema-tab-count {
  display: inline-flex;
  align-items: center;
  justify-content: center;
  min-width: 18px;
  height: 18px;
  padding: 0 5px;
  border-radius: 999px;
  background: var(--td-bg-color-secondarycontainer);
  color: var(--td-text-color-secondary);
  font-size: 11px;
  line-height: 18px;
}

.schema-readonly-hint {
  display: inline-flex;
  align-items: center;
  gap: 5px;
  font-size: 12px;
  line-height: 1.5;
  color: var(--td-text-color-secondary);
}

.schema-state-card {
  display: flex;
  flex-direction: column;
  align-items: center;
  justify-content: center;
  gap: 8px;
  padding: 28px 16px;
  border: 1px dashed var(--td-component-border);
  border-radius: 14px;
  background: var(--td-bg-color-secondarycontainer);
  color: var(--td-text-color-secondary);
  font-size: 13px;
  text-align: center;
  min-width: 0;
}

.schema-empty-icon {
  font-size: 28px;
  opacity: 0.7;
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
  background: var(--td-bg-color-secondarycontainer);
  min-width: 0;
}

.schema-inline-alert--danger {
  color: var(--td-error-color);
  border-color: var(--td-error-color);
}

.schema-inline-note {
  display: flex;
  align-items: flex-start;
  gap: 8px;
  padding: 10px 12px;
  border-radius: 10px;
  border: 1px dashed var(--td-component-border);
  background: var(--td-bg-color-secondarycontainer);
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

.schema-summary-line {
  font-size: 12px;
  line-height: 1.55;
  color: var(--td-text-color-secondary);
}

.schema-card-grid {
  display: grid;
  grid-template-columns: minmax(0, 1fr);
  gap: 12px;
  min-width: 0;
}

@media (min-width: 760px) {
  .schema-card-grid {
    grid-template-columns: repeat(2, minmax(0, 1fr));
  }
}

@media (min-width: 1280px) {
  .schema-card-grid {
    grid-template-columns: repeat(2, minmax(0, 1fr));
  }
}

.schema-plugin-card {
  display: flex;
  flex-direction: column;
  gap: 12px;
  padding: 14px;
  border: 1px solid var(--td-component-border);
  border-radius: 14px;
  background: var(--td-bg-color-secondarycontainer);
  min-width: 0;
  transition: border-color 0.2s ease;
}

.schema-plugin-card:hover {
  border-color: var(--color-primary, var(--td-brand-color));
}

.schema-plugin-main {
  display: flex;
  align-items: flex-start;
  gap: 12px;
  min-width: 0;
}

.schema-plugin-info {
  min-width: 0;
  flex: 1;
  display: flex;
  flex-direction: column;
  gap: 3px;
}

.schema-plugin-title-row {
  display: flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 6px;
  min-width: 0;
}

.schema-plugin-name {
  margin: 0;
  font-size: 14px;
  font-weight: 700;
  line-height: 1.4;
  color: var(--td-text-color-primary);
  overflow-wrap: anywhere;
}

.schema-plugin-id {
  font-family: ui-monospace, SFMono-Regular, Menlo, Consolas, 'Liberation Mono', monospace;
  font-size: 12px;
  line-height: 1.5;
  color: var(--td-text-color-secondary);
  overflow-wrap: anywhere;
}

.schema-plugin-desc {
  margin: 4px 0 0;
  font-size: 13px;
  line-height: 1.55;
  color: var(--td-text-color-secondary);
  overflow-wrap: anywhere;
  display: -webkit-box;
  -webkit-line-clamp: 3;
  -webkit-box-orient: vertical;
  overflow: hidden;
}

.schema-plugin-meta {
  display: flex;
  flex-wrap: wrap;
  gap: 2px 10px;
  margin-top: 4px;
  font-size: 12px;
  line-height: 1.5;
  color: var(--td-text-color-placeholder);
  overflow-wrap: anywhere;
}

.schema-plugin-footer {
  display: flex;
  flex-direction: column;
  gap: 10px;
  padding-top: 10px;
  border-top: 1px dashed var(--td-component-border);
  min-width: 0;
}

@media (min-width: 560px) {
  .schema-plugin-footer {
    flex-direction: row;
    align-items: center;
    justify-content: space-between;
  }
}

.schema-plugin-source {
  display: flex;
  flex-direction: column;
  gap: 2px;
  font-size: 11px;
  line-height: 1.5;
  color: var(--td-text-color-placeholder);
  min-width: 0;
  overflow-wrap: anywhere;
  word-break: break-word;
}

.schema-plugin-actions {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 8px;
  flex: none;
}

.schema-link {
  display: inline-flex;
  align-items: center;
  gap: 4px;
  font-size: 12px;
  line-height: 1.5;
  color: var(--color-primary, var(--td-brand-color));
  text-decoration: none;
  overflow-wrap: anywhere;
}

.schema-link:hover {
  text-decoration: underline;
}

.schema-link:focus-visible {
  outline: 2px solid var(--color-primary, var(--td-brand-color));
  outline-offset: 2px;
  border-radius: 4px;
}

.schema-inline-code {
  padding: 1px 5px;
  border-radius: 6px;
  background: var(--td-bg-color-container);
  border: 1px solid var(--td-component-border);
  font-family: ui-monospace, SFMono-Regular, Menlo, Consolas, 'Liberation Mono', monospace;
  font-size: 11px;
  color: var(--td-text-color-primary);
  overflow-wrap: anywhere;
  word-break: break-word;
}

.schema-catalog-toolbar {
  display: flex;
  flex-direction: column;
  gap: 8px;
  min-width: 0;
}

@media (min-width: 900px) {
  .schema-catalog-toolbar {
    flex-direction: row;
    align-items: center;
  }
}

.schema-source-select {
  flex: 0 1 280px;
  min-width: 0;
}

.schema-search-input {
  flex: 1 1 220px;
  min-width: 0;
}

.schema-catalog-count {
  flex: none;
  font-size: 12px;
  line-height: 1.5;
  color: var(--td-text-color-secondary);
  white-space: nowrap;
}

.schema-repo-head {
  display: flex;
  align-items: flex-start;
  justify-content: space-between;
  gap: 12px;
  padding: 12px 14px;
  border: 1px solid var(--td-component-border);
  border-radius: 14px;
  background: var(--td-bg-color-secondarycontainer);
  min-width: 0;
}

.schema-repo-title-row {
  display: flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 8px;
  min-width: 0;
}

.schema-repo-name {
  margin: 0;
  font-size: 14px;
  font-weight: 700;
  line-height: 1.4;
  color: var(--td-text-color-primary);
  overflow-wrap: anywhere;
}

.schema-repo-desc {
  margin: 5px 0 0;
  font-size: 12px;
  line-height: 1.55;
  color: var(--td-text-color-secondary);
  overflow-wrap: anywhere;
}

.schema-repo-source {
  display: inline-flex;
  align-items: center;
  gap: 4px;
  margin-top: 5px;
  font-size: 11px;
  line-height: 1.5;
  color: var(--td-text-color-placeholder);
  overflow-wrap: anywhere;
  word-break: break-word;
}

.schema-source-intro {
  display: flex;
  flex-direction: column;
  gap: 6px;
  min-width: 0;
}

.schema-block-title-row {
  display: flex;
  align-items: center;
  gap: 8px;
  min-width: 0;
}

.schema-source-title {
  margin: 0;
  font-size: 14px;
  font-weight: 700;
  line-height: 1.4;
  color: var(--td-text-color-primary);
}

.schema-source-add {
  display: flex;
  flex-direction: column;
  gap: 8px;
  min-width: 0;
}

@media (min-width: 640px) {
  .schema-source-add {
    flex-direction: row;
    align-items: center;
  }
}

.schema-source-list {
  list-style: none;
  margin: 0;
  padding: 0;
  display: flex;
  flex-direction: column;
  gap: 8px;
  min-width: 0;
}

.schema-source-item {
  display: flex;
  flex-direction: column;
  gap: 10px;
  padding: 11px 12px;
  border: 1px solid var(--td-component-border);
  border-radius: 12px;
  background: var(--td-bg-color-secondarycontainer);
  min-width: 0;
}

@media (min-width: 700px) {
  .schema-source-item {
    flex-direction: row;
    align-items: center;
    justify-content: space-between;
  }
}

.schema-source-item-main {
  display: flex;
  align-items: flex-start;
  gap: 10px;
  min-width: 0;
  flex: 1;
}

.schema-source-index {
  flex: none;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  width: 22px;
  height: 22px;
  margin-top: 1px;
  border-radius: 999px;
  background: var(--td-bg-color-container);
  border: 1px solid var(--td-component-border);
  font-size: 11px;
  color: var(--td-text-color-secondary);
}

.schema-source-url {
  font-size: 13px;
  line-height: 1.55;
  color: var(--td-text-color-primary);
  overflow-wrap: anywhere;
  word-break: break-word;
}

.schema-source-meta {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 6px;
  margin-top: 3px;
  font-size: 11px;
  line-height: 1.5;
  color: var(--td-text-color-placeholder);
  overflow-wrap: anywhere;
}

.schema-source-item-actions {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 6px;
  flex: none;
}

.schema-dialog-p {
  margin: 0;
  font-size: 13px;
  line-height: 1.65;
  color: var(--td-text-color-primary);
  overflow-wrap: anywhere;
}

.schema-dialog-p--muted {
  color: var(--td-text-color-secondary);
}

.schema-dialog-plugin {
  display: flex;
  align-items: center;
  gap: 10px;
  padding: 10px 12px;
  border: 1px solid var(--td-component-border);
  border-radius: 12px;
  background: var(--td-bg-color-secondarycontainer);
  min-width: 0;
}

.schema-dialog-plugin-name {
  font-size: 14px;
  font-weight: 700;
  line-height: 1.4;
  color: var(--td-text-color-primary);
  overflow-wrap: anywhere;
}

.schema-dialog-plugin-meta {
  margin-top: 2px;
  font-size: 12px;
  line-height: 1.5;
  color: var(--td-text-color-secondary);
  overflow-wrap: anywhere;
}

.schema-dialog-target {
  display: flex;
  flex-direction: column;
  gap: 4px;
  padding: 10px 12px;
  border: 1px solid var(--td-component-border);
  border-radius: 10px;
  background: var(--td-bg-color-secondarycontainer);
  font-size: 12px;
  line-height: 1.55;
  color: var(--td-text-color-primary);
  overflow-wrap: anywhere;
  word-break: break-word;
}

.schema-hidden-input {
  position: absolute;
  width: 1px;
  height: 1px;
  padding: 0;
  margin: -1px;
  overflow: hidden;
  clip: rect(0, 0, 0, 0);
  white-space: nowrap;
  border: 0;
}

.schema-import-picker {
  display: flex;
  flex-direction: column;
  gap: 10px;
  padding: 12px;
  border: 1px dashed var(--td-component-border);
  border-radius: 12px;
  background: var(--td-bg-color-secondarycontainer);
  min-width: 0;
}

@media (min-width: 520px) {
  .schema-import-picker {
    flex-direction: row;
    align-items: center;
  }
}

.schema-import-file-name {
  font-size: 13px;
  font-weight: 600;
  line-height: 1.5;
  color: var(--td-text-color-primary);
  overflow-wrap: anywhere;
  word-break: break-word;
}

.schema-desc {
  margin: 0;
  font-size: 12px;
  line-height: 1.55;
  color: var(--td-text-color-secondary);
  overflow-wrap: anywhere;
}
</style>
