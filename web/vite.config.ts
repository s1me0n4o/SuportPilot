import react from '@vitejs/plugin-react';
import { defineConfig } from 'vitest/config';

// Read only here, on the Node side: it has no VITE_ prefix, so it never reaches the bundle.
const gatewayUrl = process.env.SUPPORTPILOT_GATEWAY_URL ?? 'http://localhost:5270';

// The browser calls only same-origin /api/*; the dev and preview servers forward it to the Gateway without the prefix.
const proxy = {
  '/api': {
    target: gatewayUrl,
    changeOrigin: true,
    rewrite: (path: string) => path.replace(/^\/api/, ''),
  },
};

export default defineConfig({
  plugins: [react()],
  server: { proxy },
  preview: { proxy },
  test: {
    environment: 'jsdom',
    setupFiles: ['./tests/setup.ts'],
    include: ['tests/**/*.test.{ts,tsx}'],
    restoreMocks: true,
    unstubGlobals: true,
  },
});
