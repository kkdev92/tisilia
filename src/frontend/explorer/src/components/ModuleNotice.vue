<script setup lang="ts">
// The modules of the contract that the page could not load: the operations that need one of their codecs cannot be run here.
import { t } from "../i18n.js";
import Icon from "./Icon.vue";

defineProps<{ problems: readonly string[] }>();
</script>

<template>
  <div v-if="problems.length > 0" class="notice warn module-notice" role="status">
    <Icon name="alert" :size="16" />
    <div class="notice-body">
      <strong>{{ t().modulesMissing(problems.length) }}</strong>
      <p>{{ t().modulesMissingText }}</p>
      <p v-for="problem in problems" :key="problem" class="mono">{{ problem }}</p>
    </div>
  </div>
</template>
