<script setup lang="ts">
import type { ContractFormField } from "@kkdev92/tisilia-runtime";
import { t } from "../i18n.js";
import { selectFormFiles, type Draft } from "../state.js";
import { mapEntryKey } from "../explorer.js";

/** `path`: the JSON pointer of the fields' object below the body, and `errorIds` the ids of the messages by the pointer they are about. */
const props = withDefaults(defineProps<{ fields: readonly ContractFormField[]; draft: Draft; domKey: string; errorIds: ReadonlyMap<string, string>; prefix?: string; path?: string }>(), { prefix: "", path: "" });
const keyOf = (field: ContractFormField): string => props.prefix + field.name;
const idOf = (field: ContractFormField): string => "form-" + props.domKey + "-" + keyOf(field);
const child = (path: string, name: string): string => path + "/" + name.replaceAll("~", "~0").replaceAll("/", "~1");
const pathOf = (field: ContractFormField): string => child(props.path, field.name);
/** An object and a dictionary are groups of controls, which a <label> cannot name. */
const several = (field: ContractFormField): boolean => field.kind === "object" || field.kind === "map";
const countOf = (field: ContractFormField): number => field.repeated || field.kind === "map" ? Number(props.draft.formValues[keyOf(field)] ?? 0) : 1;

/** What a control says about its value: whether it is wrong, and the message that says why. */
function state(errorId: string | undefined): { "aria-invalid"?: "true"; "aria-describedby"?: string; class: { invalid: boolean } } {
  return errorId === undefined ? { class: { invalid: false } } : { "aria-invalid": "true", "aria-describedby": errorId, class: { invalid: true } };
}
// a file that is being read or is too large is an error of the field's key, not of its path
const stateOf = (field: ContractFormField) => state(props.errorIds.get(pathOf(field)) ?? (field.kind === "file" ? props.errorIds.get("/" + keyOf(field)) : undefined));
const rowState = (field: ContractFormField, row: number) => state(props.errorIds.get(child(pathOf(field), props.draft.formValues[mapEntryKey(keyOf(field), row, "key")] ?? "")));

function resize(field: ContractFormField, count: number): void {
  const key = keyOf(field);
  // Removed rows must not retain uploads or hidden values when they are added again.
  const removed = key + `[${count}]`;
  for (const values of [props.draft.formValues, props.draft.formUploads]) {
    for (const name of Object.keys(values)) { if (name.startsWith(removed + ".")) { delete values[name]; } }
  }
  for (const part of ["key", "value"] as const) { delete props.draft.formValues[mapEntryKey(key, count, part)]; }
  if (count === 0 && field.presence === "optional") { delete props.draft.formValues[key]; }
  else { props.draft.formValues[key] = String(count); }
  props.draft.edited = true;
}
</script>

<template>
  <div v-for="field in fields" :key="field.name" class="field" :class="{ 'form-group': field.kind === 'object' }" :role="several(field) ? 'group' : undefined" :aria-label="several(field) ? keyOf(field) : undefined">
    <component :is="several(field) ? 'span' : 'label'" class="form-name" :for="several(field) ? undefined : idOf(field)">{{ keyOf(field) }}<span v-if="field.presence === 'required'" class="req">*</span></component>
    <div v-if="field.kind === 'object'" class="field-control">
      <template v-if="field.repeated">
        <div v-for="index in countOf(field)" :key="index" class="form-item">
          <FormFieldsEditor :fields="field.fields ?? []" :draft="draft" :dom-key="domKey" :error-ids="errorIds" :prefix="keyOf(field) + `[${index - 1}].`" :path="pathOf(field) + '/' + (index - 1)" />
        </div>
        <div class="form-actions"><button type="button" class="btn small" :aria-label="t().formAddItem + ': ' + keyOf(field)" :disabled="countOf(field) >= 1024" @click="resize(field, countOf(field) + 1)">{{ t().formAddItem }}</button>
        <button v-if="countOf(field) > 0" type="button" class="btn small" :aria-label="t().formRemoveItem + ': ' + keyOf(field)" @click="resize(field, countOf(field) - 1)">{{ t().formRemoveItem }}</button></div>
      </template>
      <template v-else>
        <label v-if="field.presence === 'optional'" class="field-hint"><input type="checkbox" :aria-label="t().sendField + ': ' + keyOf(field)" :checked="draft.formValues[keyOf(field)] !== undefined" @change="($event.target as HTMLInputElement).checked ? draft.formValues[keyOf(field)] = '1' : delete draft.formValues[keyOf(field)]; draft.edited = true" />{{ t().sendField }}</label>
        <FormFieldsEditor v-if="field.presence === 'required' || draft.formValues[keyOf(field)] !== undefined" :fields="field.fields ?? []" :draft="draft" :dom-key="domKey" :error-ids="errorIds" :prefix="keyOf(field) + '.'" :path="pathOf(field)" />
      </template>
    </div>
    <div v-else-if="field.kind === 'map'" class="field-control">
      <div v-for="index in countOf(field)" :key="index" class="form-item map-entry">
        <input class="input" v-bind="rowState(field, index - 1)" :aria-label="t().formEntryKey + ': ' + keyOf(field)" :placeholder="t().formEntryKey" :value="draft.formValues[mapEntryKey(keyOf(field), index - 1, 'key')] ?? ''" @input="draft.formValues[mapEntryKey(keyOf(field), index - 1, 'key')] = ($event.target as HTMLInputElement).value; draft.edited = true; draft.touched['/body'] = true" />
        <input class="input" v-bind="rowState(field, index - 1)" :aria-label="t().formEntryValue + ': ' + keyOf(field)" :placeholder="t().formEntryValue" :value="draft.formValues[mapEntryKey(keyOf(field), index - 1, 'value')] ?? ''" @input="draft.formValues[mapEntryKey(keyOf(field), index - 1, 'value')] = ($event.target as HTMLInputElement).value; draft.edited = true; draft.touched['/body'] = true" />
      </div>
      <div class="form-actions"><button type="button" class="btn small" :aria-label="t().formAddItem + ': ' + keyOf(field)" :disabled="countOf(field) >= 1024" @click="resize(field, countOf(field) + 1)">{{ t().formAddItem }}</button>
      <button v-if="countOf(field) > 0" type="button" class="btn small" :aria-label="t().formRemoveItem + ': ' + keyOf(field)" @click="resize(field, countOf(field) - 1)">{{ t().formRemoveItem }}</button></div>
    </div>
    <input v-else-if="field.kind === 'file'" :id="idOf(field)" v-bind="stateOf(field)" data-form-file class="input" type="file" :multiple="field.repeated" :files="draft.formUploads[keyOf(field)]?.files" @change="selectFormFiles(draft, keyOf(field), ($event.target as HTMLInputElement).files)" />
    <div v-else class="field-control">
      <label v-if="field.presence === 'optional'" class="field-hint"><input type="checkbox" :aria-label="t().sendField + ': ' + keyOf(field)" :checked="draft.formValues[keyOf(field)] !== undefined" @change="($event.target as HTMLInputElement).checked ? draft.formValues[keyOf(field)] = '' : delete draft.formValues[keyOf(field)]; draft.edited = true" />{{ t().sendField }}</label>
      <textarea :id="idOf(field)" v-bind="stateOf(field)" class="input" :rows="field.repeated ? 3 : 1" :value="draft.formValues[keyOf(field)] ?? ''" @input="draft.formValues[keyOf(field)] = ($event.target as HTMLTextAreaElement).value; draft.edited = true; draft.touched['/body'] = true" />
      <span v-if="field.repeated" class="field-hint">{{ t().formRepeatedHint }}</span>
    </div>
  </div>
</template>

<style scoped>
.form-group { display: block; }
.form-group > .form-name { display: block; font-weight: 600; margin-bottom: 6px; }
.field > .form-name { min-width: 0; overflow-wrap: anywhere; }
.form-actions { display: flex; flex-wrap: wrap; gap: 6px; }
.form-item { border-left: 2px solid var(--border); padding-left: 12px; margin-block: 10px; }
.map-entry { display: grid; grid-template-columns: minmax(0, 1fr) minmax(0, 2fr); gap: 6px; }
</style>
