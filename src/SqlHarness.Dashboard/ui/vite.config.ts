/// <reference types="vitest/config" />
import path from "node:path"
import tailwindcss from "@tailwindcss/vite"
import react from "@vitejs/plugin-react"
import { defineConfig } from "vite"

// Development only: `npm run dev` proxies /api to a running `sqlharness dashboard`.
// Set SQLHARNESS_DASHBOARD_URL (default http://127.0.0.1:47800) and SQLHARNESS_DASHBOARD_TOKEN
// (the t= value it printed); the token is sent as the session cookie by the proxy only.
const target = process.env.SQLHARNESS_DASHBOARD_URL ?? "http://127.0.0.1:47800"
const token = process.env.SQLHARNESS_DASHBOARD_TOKEN ?? ""
const isWindows = process.platform === "win32"

export default defineConfig({
  plugins: [react(), tailwindcss()],
  resolve: {
    alias: { "@": path.resolve(import.meta.dirname, "./src") },
  },
  build: {
    outDir: "dist",
    emptyOutDir: true,
    sourcemap: false,
  },
  server: {
    proxy: {
      "/api": {
        target,
        changeOrigin: true,
        headers: token ? { Cookie: `sqlharness_dashboard=${token}` } : {},
      },
    },
  },
  test: {
    // On Windows, VM contexts retain per-file isolation while forked workers
    // reuse dependency loads across files.
    environment: "happy-dom",
    setupFiles: ["./src/test/setup.ts"],
    css: false,
    restoreMocks: true,
    pool: isWindows ? "vmForks" : "forks",
    maxWorkers: isWindows ? 4 : 1,
    // StatsPage interactions exceed Vitest's 5s default on the Linux gate.
    testTimeout: 20_000,
  },
})
