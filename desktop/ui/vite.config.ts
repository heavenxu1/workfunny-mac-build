import { defineConfig } from 'vite'
import vue from '@vitejs/plugin-vue'
import { fileURLToPath, URL } from 'node:url'

export default defineConfig({
  plugins: [vue()],
  base: './',
  resolve: {
    alias: {
      '@': fileURLToPath(new URL('./src', import.meta.url)),
      'monaco-editor/esm/vs': fileURLToPath(new URL('./node_modules/monaco-editor/esm/vs', import.meta.url)),
    },
  },
  build: {
    outDir: 'dist',
    emptyOutDir: true,
    target: 'es2022',
    minify: 'esbuild',
    rollupOptions: {
      input: {
        main: fileURLToPath(new URL('./index.html', import.meta.url)),
        quickAsk: fileURLToPath(new URL('./quick-ask.html', import.meta.url)),
      },
      output: {
        manualChunks(id) {
          const normalizedId = id.replace(/\\/g, '/')
          if (normalizedId.includes('/node_modules/monaco-editor/')) {
            return 'monaco'
          }
          if (
            normalizedId.includes('/node_modules/vue/') ||
            normalizedId.includes('/node_modules/@vue/') ||
            normalizedId.includes('/node_modules/pinia/')
          ) {
            return 'vendor'
          }
          if (
            normalizedId.includes('/node_modules/marked/') ||
            normalizedId.includes('/node_modules/highlight.js/')
          ) {
            return 'markdown'
          }
          if (normalizedId.includes('/node_modules/lucide-vue-next/')) {
            return 'icons'
          }
        },
      },
    },
  },
})
