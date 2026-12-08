import { defineConfig } from "vite";
import react from "@vitejs/plugin-react";

// The backoffice of {{System}}. The gateway serves it at /backoffice/ (the base), so the pages, the API and the session
// share one origin: no CORS, and the session cookie stays in the gateway. "npm run build" leaves it in the gateway's
// wwwroot/backoffice, which is how it's deployed. This file is yours: Stratum created it once.
export default defineConfig({
  base: "/backoffice/",
  plugins: [react()],
  build: {
    outDir: "../{{Gateway}}/wwwroot/backoffice",
    emptyOutDir: true,
  },
  server: {
    strictPort: true, // the port Aspire gives it (--port): the gateway goes there
  },
});
