<script setup lang="ts">
import * as api from "../../src/api/index.js";
import { guid } from "@kkdev92/tisilia-runtime";
const file = await useTisiliaOperation<api.FileGetArgs, api.FileGetResult>(api, api.fileGetOperation, {});
const json = await useTisiliaOperation<api.PingGetArgs, api.PingGetResult>(api, api.pingGetOperation, { id: guid("0f8fad5b-d9cb-469f-a165-70867728950e") }, { key: "counter" });
const scope = useTisiliaScope();
const invalid = await useTisiliaOperation<api.PingGetArgs, api.PingGetResult>(api, api.pingGetOperation, {} as api.PingGetArgs, { key: "missing-id" });
const stale = await useTisiliaOperation<api.PingGetArgs, api.PingGetResult>(api, api.pingGetOperation, { id: guid("baf4f92a-c957-4a7b-9708-ab01e1c3906e") }, { key: "stale" });
const wrongBody = await useTisiliaOperation<api.PingGetArgs, api.PingGetResult>(api, api.pingGetOperation, { id: guid("928e47b7-3474-47b6-8bf8-84ebf9c87707") }, { key: "wrong-body" });
// One request to two servers (here one server under two names): each has its own answer in the payload.
const twice = { id: guid("6b1f5a0e-2c3d-4e5f-8a9b-0c1d2e3f4a5b") };
const here = await useTisiliaOperation<api.PingGetArgs, api.PingGetResult>(api, api.pingGetOperation, twice);
const otherServer = new URL(useRuntimeConfig().public.tisilia.baseUrl);
otherServer.hostname = "localhost";
const there = await useTisiliaOperation<api.PingGetArgs, api.PingGetResult>(api, api.pingGetOperation, twice, { client: { baseUrl: otherServer.origin } });
const answers = Object.keys(useNuxtApp().payload.data).filter(key => key.startsWith("tisilia:ping.get:")).length;
const unrelated = await useAsyncData("unrelated", async () => "kept");
if (import.meta.server) {
  const failure = invalid.serverResult.value;
  if (failure?.kind !== "transport-failure" || failure.reason !== "request-encoding") throw new Error("Missing SSR preparation failure");
  useResponseHeader("x-ssr-preparation").value = failure.reason;
  const envelope = stale.envelope.value;
  if (envelope?.kind !== "json" || envelope.status !== 200) throw new Error("Expected a valid response before corrupting the cached status");
  useNuxtApp().payload.data.stale = { ...envelope, status: 201 };
  const body = wrongBody.envelope.value;
  if (body?.kind !== "json" || body.status !== 200) throw new Error("Expected JSON before changing the cached body kind");
  const { mediaType, bodyText, ...fields } = body;
  useNuxtApp().payload.data["wrong-body"] = { ...fields, kind: "bodyless" };
  const result = file.serverResult.value;
  if (result?.kind !== "response" || !("data" in result) || JSON.stringify([...result.data.bytes]) !== "[0,255,1,195,40]") throw new Error("SSR binary serverResult missing");
  useResponseHeader("x-ssr-file-size").value = "5";
}
const mounted = ref(false);
const imperative = ref(0);
const client = useTisiliaClient(api.createInstallCheckClient);
async function download() {
  const result = await client.fileGet();
  if (result.kind !== "response") throw new Error(result.kind);
  if (JSON.stringify([...result.data.bytes]) !== "[0,255,1,195,40]") throw new Error("imperative binary bytes changed");
  imperative.value = result.data.bytes.length;
}
onMounted(() => { mounted.value = true; });
</script>
<template>
  <main :data-mounted="mounted">
    <div id="binary">{{ file.result.value?.kind }}:{{ file.result.value && 'code' in file.result.value ? file.result.value.code : '' }}</div>
    <div id="json">{{ json.result.value?.kind === 'response' && 'data' in json.result.value ? json.result.value.data.revision.toString() : '' }}</div>
    <div id="invalid">{{ invalid.result.value?.kind }}</div>
    <div id="recovered">{{ mounted && stale.result.value?.kind === 'response' ? stale.result.value.status : '' }}</div>
    <div id="restored">{{ mounted && wrongBody.result.value?.kind === 'response' && 'data' in wrongBody.result.value ? wrongBody.result.value.data.revision.toString() : '' }}</div>
    <div id="servers">{{ here.result.value?.kind }}:{{ there.result.value?.kind }}:{{ answers }}</div>
    <button id="refresh" @click="file.refresh()">Refresh</button>
    <button id="download" @click="download">Imperative download</button>
    <div id="bytes">{{ imperative }}</div>
    <button id="reset" @click="scope.reset()">Reset scope</button>
    <div id="cache">{{ json.envelope.value ? "present" : "empty" }}:{{ json.status.value }}:{{ unrelated.data.value }}</div>
  </main>
</template>
