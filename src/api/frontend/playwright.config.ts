// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { defineConfig } from '@playwright/test'

// UI tests render the ui-test build (`npm run build:ui-test`) against a fake API; see docs/testing.md.
export default defineConfig({
  testDir: './ui-tests',
  globalSetup: './ui-tests/support/globalSetup.ts',
  fullyParallel: true,
  forbidOnly: true,
  retries: 0,
  workers: process.env.CI ? 2 : 4,
  timeout: 30_000,
  expect: { timeout: 5_000 },
  reporter: [
    ['list'],
    // The gate points PLAYWRIGHT_JUNIT_OUTPUT_FILE into its evidence directory.
    [
      'junit',
      { outputFile: process.env.PLAYWRIGHT_JUNIT_OUTPUT_FILE ?? 'test-results/ui-tests.junit.xml' },
    ],
  ],
  use: {
    trace: 'retain-on-failure',
    screenshot: 'only-on-failure',
    viewport: { width: 1440, height: 900 },
  },
})
