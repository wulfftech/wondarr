import react from '@vitejs/plugin-react';
import { defineConfig } from 'vite';

/**
 * The request page (ADR-0015): a bundle of its own under `/request`, sharing no code with the main app that
 * knows the API key. `npm run build` runs it after the main build, which empties `wwwroot`.
 */
export default defineConfig(({ command }) => ({
  root: 'request',
  base: command === 'serve' ? '/request/' : './',
  // Everything the page needs is imported, so nothing outside `/request` has to be reachable.
  publicDir: false,
  plugins: [react()],
  build: {
    outDir: '../../src/Wondarr.Api/wwwroot/request',
    emptyOutDir: true,
  },
  server: {
    port: 5174,
    proxy: { '/request/api': { target: 'http://localhost:1077' } },
  },
}));
