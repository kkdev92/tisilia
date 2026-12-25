<script setup lang="ts" generic="T extends string | number">
// A row of tabs: one stop of the Tab key, at the tab that is chosen. The arrow keys, Home and End move the focus along the row, and
// Enter or Space chooses, as a click does. Moving alone chooses nothing, because some of these tabs replace the value being edited.
import { tabForKey } from "../tabs.js";

defineProps<{ tabs: readonly { readonly id: T; readonly label: string }[]; selected: T; label: string }>();
const emit = defineEmits<{ select: [id: T] }>();

function onKey(event: KeyboardEvent): void {
  if (event.ctrlKey || event.altKey || event.metaKey || event.shiftKey) {
    return;
  }
  const tabs = [...(event.currentTarget as HTMLElement).querySelectorAll("button")];
  const next = tabForKey(event.key, tabs.indexOf(event.target as HTMLButtonElement), tabs.length);
  if (next !== undefined) {
    event.preventDefault(); // Home and End scroll the page
    tabs[next]?.focus();
  }
}
</script>

<template>
  <div class="tabs" role="tablist" :aria-label="label" @keydown="onKey">
    <button v-for="tab in tabs" :key="tab.id" type="button" role="tab" :aria-selected="tab.id === selected" :tabindex="tab.id === selected ? 0 : -1" :class="{ on: tab.id === selected }" @click="emit('select', tab.id)">{{ tab.label }}</button>
  </div>
</template>
