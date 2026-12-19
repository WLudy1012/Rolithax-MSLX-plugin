<script setup lang="ts">
import { computed, onBeforeUnmount, ref, watch } from 'vue';

import { resolveSchemaMediaUrl } from '../../../api/schemaContext';

const props = withDefaults(defineProps<{ path?: string | null; label?: string | null; size?: number }>(), {
  path: null,
  label: '',
  size: 48,
});

const url = ref('');
const failed = ref(false);
let seq = 0;

const initial = computed(() => {
  const text = String(props.label || '').trim();
  return (text ? Array.from(text)[0] : 'S').toUpperCase();
});

async function resolve() {
  const token = ++seq;
  failed.value = false;
  url.value = '';
  const path = props.path;
  if (!path) return;
  try {
    const next = await resolveSchemaMediaUrl(path, 'media');
    if (token !== seq) return;
    url.value = next || '';
  } catch {
    if (token === seq) url.value = '';
  }
}

watch(() => props.path, resolve, { immediate: true });
onBeforeUnmount(() => {
  seq += 1;
});

function onError() {
  failed.value = true;
}
</script>

<template>
  <span
    class="schema-plugin-icon shrink-0"
    :style="{ width: `${size}px`, height: `${size}px`, borderRadius: `${Math.max(10, Math.round(size * 0.26))}px` }"
    aria-hidden="true"
  >
    <img v-if="url && !failed" :src="url" :alt="label || '插件图标'" class="schema-plugin-icon-img" loading="lazy" decoding="async" @error="onError" />
    <span v-else class="schema-plugin-icon-letter" :style="{ fontSize: `${Math.max(16, Math.round(size * 0.42))}px` }">{{ initial }}</span>
  </span>
</template>

<style scoped>
@unocss;

.schema-plugin-icon {
  display: inline-flex;
  align-items: center;
  justify-content: center;
  overflow: hidden;
  border: 1px solid var(--td-component-border);
  background: var(--td-bg-color-secondarycontainer);
  color: var(--color-primary, var(--td-brand-color));
  user-select: none;
}

.schema-plugin-icon-img {
  width: 100%;
  height: 100%;
  object-fit: cover;
  display: block;
}

.schema-plugin-icon-letter {
  font-weight: 700;
  line-height: 1;
  letter-spacing: -0.02em;
}
</style>
