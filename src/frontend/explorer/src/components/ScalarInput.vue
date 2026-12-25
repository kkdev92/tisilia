<script setup lang="ts">
// One scalar: the control follows the wire grammar and the domain type (enum members, dates, GUIDs, numbers). It edits text only;
// the codecs decide what the text means — a number field keeps its digits, it is never rounded through `number`.
import { computed, nextTick, ref, watch } from "vue";
import { choiceText, flagsOf, isLongText, newUuid, nowText, withFlag, type ScalarNode } from "../forms.js";
import { t } from "../i18n.js";
import Icon from "./Icon.vue";

const props = defineProps<{
  node: ScalarNode;
  text: string;
  /** What the value is, for those who do not see what stands beside the field. A field with an `id` has a `<label>` that says it. */
  label: string;
  id?: string | undefined;
  invalid?: boolean;
  /** The id of the message that says what is wrong with the value. */
  describedby?: string | undefined;
  optional?: boolean;
  placeholder?: string;
}>();
const emit = defineEmits<{ "update:text": [value: string] }>();

let typed: string | undefined;
const set = (value: string): void => {
  typed = value;
  emit("update:text", value);
};

const control = computed(() => ({
  id: props.id,
  "aria-label": props.id === undefined ? props.label : undefined,
  "aria-invalid": props.invalid ? ("true" as const) : undefined,
  "aria-describedby": props.describedby,
}));

const flags = computed(() => (props.node.widget === "flags" ? flagsOf(props.node, props.text) : new Set<string>()));

async function toggleFlag(box: HTMLInputElement, member: string): Promise<void> {
  set(withFlag(props.node, props.text, member, box.checked));
  // a click can leave the value as it was (the member 0 switched off): the box then shows the value again
  await nextTick();
  box.checked = flags.value.has(member);
}

// A long text is edited in a text area. Which of the two it is follows a text that comes from elsewhere (an example, the JSON view)
// and not the typing: replacing the element would take the focus away, and with it the keys that follow.
const multiline = ref(isLongText(props.text));
watch(() => props.text, (text) => {
  if (text !== typed) {
    multiline.value = isLongText(text);
  }
});
const timeWidget = computed(() => ["date", "time", "datetime-offset", "datetime-utc", "datetime"].includes(props.node.widget));
const numeric = computed(() => ["integer", "decimal", "float"].includes(props.node.widget));
</script>

<template>
  <div class="control-row">
    <select v-if="node.widget === 'enum'" v-bind="control" class="select mono" :class="{ invalid }" :value="text" @change="set(($event.target as HTMLSelectElement).value)">
      <option value="">{{ optional ? t().notSent : t().choose }}</option>
      <option v-for="c in node.choices ?? []" :key="c.label" :value="choiceText(c)">{{ c.label }}</option>
      <option v-if="text !== '' && !(node.choices ?? []).some((c) => choiceText(c) === text)" :value="text">{{ t().notAMember(text) }}</option>
    </select>
    <div v-else-if="node.widget === 'flags'" class="flags" role="group" :aria-label="label" :aria-describedby="describedby">
      <label v-for="c in node.choices ?? []" :key="c.label">
        <input type="checkbox" :checked="flags.has(choiceText(c))" @change="toggleFlag($event.target as HTMLInputElement, choiceText(c))" />
        {{ c.label }}
      </label>
    </div>
    <select v-else-if="node.widget === 'boolean'" v-bind="control" class="select mono" :class="{ invalid }" :value="text" @change="set(($event.target as HTMLSelectElement).value)">
      <option value="">{{ optional ? t().notSent : t().choose }}</option>
      <option value="true">true</option>
      <option value="false">false</option>
    </select>
    <textarea v-else-if="node.widget === 'text' && multiline" v-bind="control" class="textarea" :class="{ invalid }" :value="text" :placeholder="placeholder ?? t().hint(node.hint)" spellcheck="false" @input="set(($event.target as HTMLTextAreaElement).value)" />
    <input
      v-else
      v-bind="control"
      class="input mono"
      :class="{ invalid }"
      :value="text"
      :placeholder="placeholder ?? t().hint(node.hint)"
      :inputmode="numeric ? 'decimal' : undefined"
      :maxlength="node.widget === 'char' ? 2 : node.maxLength"
      spellcheck="false"
      autocomplete="off"
      @input="set(($event.target as HTMLInputElement).value)"
    />
    <button v-if="node.widget === 'guid'" type="button" class="btn small icon ghost" :title="t().newGuid" :aria-label="t().newGuid + ': ' + label" @click="set(newUuid())"><Icon name="wand" :size="14" /></button>
    <button v-if="timeWidget" type="button" class="btn small ghost" :title="t().nowTitle" :aria-label="t().now + ': ' + label" @click="set(nowText(node.widget))"><Icon name="clock" :size="14" />{{ t().now }}</button>
  </div>
</template>
