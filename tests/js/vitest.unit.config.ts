/// <reference types="vitest" />
import { defineConfig } from 'vitest/config';

export default defineConfig({
  test: {
    globals: true,
    environment: 'node',
    testTimeout: 15000,
    passWithNoTests: false,
    allowOnly: false,
    include: [
      'cert-reporters.test.ts',
      'openlayers/rendering/fixture-geometry-oracle.test.ts',
      'openlayers/rendering/rendering-oracle.test.ts',
      'openlayers/shared/evidence.test.ts',
      'openlayers/shared/pagination.test.ts',
    ],
    exclude: ['**/node_modules/**', '**/dist/**'],
    reporters: ['verbose'],
  },
});
