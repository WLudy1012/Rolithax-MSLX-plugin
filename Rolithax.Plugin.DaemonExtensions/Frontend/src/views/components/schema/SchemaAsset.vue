<script setup lang="ts">
import { computed, onBeforeUnmount, ref, watch } from 'vue';
import { ImageIcon, PlayIcon, VideoIcon } from 'tdesign-icons-vue-next';

import { resolveSchemaMediaUrl } from '../../../api/schemaContext';
import type { SchemaNode } from '../../../api/model/schema';
import { buildMediaPath } from '../../../utils/schema';

const props = defineProps<{ node: SchemaNode; digest?: string | null }>();

const isVideo = computed(() => props.node.kind === 'video');
const mediaPath = computed(() => buildMediaPath(props.digest, props.node.asset));
const url = ref('');
const loading = ref(false);
const unavailable = ref(false);
const playRequested = ref(false);
const playbackFailed = ref(false);
let seq = 0;

async function resolve() {
  const token = ++seq;
  url.value = '';
  loading.value = false;
  playRequested.value = false;
  unavailable.value = false;
  playbackFailed.value = false;
  if (!mediaPath.value) {
    unavailable.value = true;
    return;
  }
  loading.value = true;
  try {
    const next = await resolveSchemaMediaUrl(mediaPath.value, isVideo.value ? 'download' : 'media');
    if (token !== seq) return;
    url.value = next || '';
    unavailable.value = !next;
  } catch {
    if (token === seq) unavailable.value = true;
  } finally {
    if (token === seq) loading.value = false;
  }
}

watch([mediaPath, isVideo], resolve, { immediate: true });
onBeforeUnmount(() => {
  seq += 1;
});

function startVideo() {
  playRequested.value = true;
  playbackFailed.value = false;
}

function onMediaError() {
  if (isVideo.value) playbackFailed.value = true;
  else unavailable.value = true;
}
</script>

<template>
  <figure class="schema-asset">
    <template v-if="!isVideo">
      <div v-if="url && !unavailable" class="design-card schema-asset-frame">
        <img :src="url" :alt="node.label" class="schema-asset-image" loading="lazy" decoding="async" @error="onMediaError" />
      </div>
      <div v-else class="design-card schema-asset-placeholder">
        <ImageIcon />
        <span>{{ loading ? '正在加载图片…' : `${node.label} · 资源不可用` }}</span>
      </div>
    </template>

    <template v-else>
      <div v-if="!playRequested" class="design-card schema-asset-placeholder schema-asset-placeholder--stack">
        <VideoIcon />
        <span>{{ loading ? '正在准备视频…' : unavailable ? `${node.label} · 资源不可用` : node.label }}</span>
        <t-button v-if="url && !unavailable" size="small" variant="outline" :disabled="loading" @click="startVideo">
          <template #icon><play-icon /></template>
          播放视频
        </t-button>
      </div>
      <div v-else class="design-card schema-asset-frame schema-asset-frame--video">
        <video
          class="schema-asset-video"
          :src="url"
          :aria-label="node.label"
          controls
          playsinline
          preload="metadata"
          @error="onMediaError"
        >
          无法播放 {{ node.label }}
        </video>
        <div v-if="playbackFailed || unavailable" class="schema-asset-fallback">
          <span>无法播放 {{ node.label }}，请稍后重试。</span>
        </div>
      </div>
    </template>

    <figcaption v-if="node.description" class="schema-desc schema-asset-caption">{{ node.description }}</figcaption>
  </figure>
</template>

<style scoped>
@unocss;

.schema-asset {
  margin: 0;
  display: flex;
  flex-direction: column;
  gap: 8px;
  min-width: 0;
}

.schema-asset-frame {
  position: relative;
  overflow: hidden;
  border: 1px solid var(--td-component-border);
  border-radius: 12px;
  display: flex;
  align-items: center;
  justify-content: center;
  max-height: 340px;
}

.schema-asset-image {
  display: block;
  max-width: 100%;
  max-height: 340px;
  width: auto;
  height: auto;
  object-fit: contain;
}

.schema-asset-frame--video {
  aspect-ratio: 16 / 9;
  max-height: 340px;
}

.schema-asset-video {
  width: 100%;
  height: 100%;
  max-height: 340px;
  display: block;
  background: var(--td-bg-color-secondarycontainer);
}

.schema-asset-fallback {
  position: absolute;
  inset: 0;
  display: flex;
  align-items: center;
  justify-content: center;
  padding: 12px;
  text-align: center;
  font-size: 13px;
  color: var(--td-text-color-secondary);
  background: var(--td-bg-color-secondarycontainer);
}

.schema-asset-placeholder {
  display: flex;
  align-items: center;
  gap: 8px;
  padding: 14px 12px;
  border: 1px dashed var(--td-component-border);
  border-radius: 12px;
  overflow-wrap: anywhere;
  color: var(--td-text-color-secondary);
  font-size: 13px;
  line-height: 1.5;
}

.schema-asset-placeholder--stack {
  flex-direction: column;
  align-items: flex-start;
  gap: 10px;
}

.schema-asset-caption {
  margin: 0;
}
</style>
