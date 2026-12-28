import { defineConfig } from '@playwright/test';
import { HOST_BASE_URL } from './support/env';

/**
 * 前端原型（docs/ProtoType/app.html）端到端测试配置。
 *
 * - 浏览器：本机已安装的 Microsoft Edge（channel: 'msedge'），**不下载** Playwright 浏览器；
 * - headless、viewport 1366×768（验收机口径）；
 * - baseURL 指向被隔离宿主：http://127.0.0.1:5177（不是 :5000）；
 * - 宿主的起停由 globalSetup / globalTeardown 负责（独立端口 + 独立 SQLite，见 README）；
 * - workers: 1 串行：用例共享同一个宿主数据库，各 spec 独占桌台，串行保证结果稳定。
 */
export default defineConfig({
  testDir: './e2e',
  testMatch: '**/*.spec.ts',
  outputDir: './test-results',
  fullyParallel: false,
  workers: 1,
  retries: 0,
  forbidOnly: !!process.env.CI,
  timeout: 60_000,
  expect: { timeout: 10_000 },
  reporter: [['list']],
  globalSetup: './global-setup.ts',
  globalTeardown: './global-teardown.ts',
  use: {
    baseURL: HOST_BASE_URL,
    channel: 'msedge',
    headless: true,
    viewport: { width: 1366, height: 768 },
    locale: 'zh-CN',
    actionTimeout: 10_000,
    navigationTimeout: 30_000,
    trace: 'retain-on-failure',
    screenshot: 'only-on-failure',
    video: 'off',
  },
});
