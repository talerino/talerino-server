import { readdirSync, readFileSync } from "node:fs";
import { defineConfig, type Plugin } from "vite";
import react from "@vitejs/plugin-react";

// The production Content-Security-Policy. The server sends the same file (WebPages.cs), so `vite preview` and the end-to-end tests run under
// exactly the policy the live site sends.
const csp = readFileSync(new URL("csp.txt", import.meta.url), "utf8").trim();

// In development and for end-to-end tests the API runs separately (default http://localhost:5080);
// in production it serves the built files itself (WebPages.cs).
const api = process.env.CTRACK_API ?? "http://localhost:5080";
// "^/agent/" is a pattern so the app page /agents is not proxied.
const proxy = { "/api": api, "/auth": api, "^/agent/": api, "/health": api };

// What the PDF viewer loads when a file needs it: decoders for scanned pages, standard fonts, character maps. It asks for them by name,
// so they keep their names, and they come from this server, not from a CDN.
const pdfFiles = (): Plugin => ({
  name: "pdf-files",
  generateBundle() {
    for (const folder of ["wasm", "standard_fonts", "cmaps"])
      for (const name of readdirSync(`node_modules/pdfjs-dist/${folder}`).filter((n) => !n.startsWith("quickjs")))
        this.emitFile({ type: "asset", fileName: `pdfjs/${folder}/${name}`, source: readFileSync(`node_modules/pdfjs-dist/${folder}/${name}`) });
  },
});

export default defineConfig({
  plugins: [react(), pdfFiles()],
  server: { port: 5173, proxy },
  preview: { port: 4173, proxy, headers: { "Content-Security-Policy": csp } },
  // Small fonts would go into the style sheet as data: addresses, which the policy above doesn't allow; it stays as it is.
  build: { outDir: "dist", sourcemap: false, assetsInlineLimit: (file) => (file.endsWith(".woff2") ? false : undefined) },
});
