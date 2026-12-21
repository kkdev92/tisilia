import { defineConfig } from "vitest/config";

// Exercise the server-only outcome of the operation handler as well as the serialized envelope.
export default defineConfig({
  define: { "import.meta.server": "true", "import.meta.client": "false" },
});
