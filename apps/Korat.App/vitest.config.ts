import { defineConfig } from 'vitest/config';
import react from '@vitejs/plugin-react';
import { tanstackRouter } from '@tanstack/router-plugin/vite';
import path from 'node:path';

export default defineConfig({
  plugins: [
    tanstackRouter({
      routesDirectory: './src/routes',
      generatedRouteTree: './src/routeTree.gen.ts',
    }),
    react(),
  ],
  resolve: { alias: { '@': path.resolve(__dirname, './src') } },
  test: {
    environment: 'jsdom',
    // Use https:// so jsdom honours the __Secure- cookie prefix (required for
    // csrf.test.ts which sets __Secure-korat_xsrf cookies via document.cookie).
    environmentOptions: { jsdom: { url: 'https://localhost/' } },
    globals: true,
    // The first render of a file imports the whole route tree. On a busy machine that takes longer
    // than the defaults: 5 s for a test, and 1 s in tests/setup.ts for one query.
    testTimeout: 20_000,
    setupFiles: ['./tests/setup.ts'],
    css: false,
    coverage: {
      provider: 'v8',
      reporter: ['text-summary', 'json-summary'],
      reportsDirectory: './coverage',
      // Keep coverage available for diagnosing a failed run as well.
      reportOnFailure: true,
      // Роуты включаем намеренно: они и есть пользовательская поверхность,
      // которую инвентаризирует реестр, а не просто склейка компонентов.
      include: ['src/**/*.{ts,tsx}'],
      exclude: [
        'src/**/*.test.{ts,tsx}',
        'src/routeTree.gen.ts',
        'src/vite-env.d.ts',
      ],
    },
  },
});
