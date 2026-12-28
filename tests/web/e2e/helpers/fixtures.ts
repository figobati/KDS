import { test as base, expect } from '@playwright/test';

/**
 * 每个用例自动收集页面未捕获异常（window.onerror / unhandledrejection → pageerror），
 * 用例结束断言为空：前端卡回归时「控制台报错但界面看着正常」也算失败。
 */
export const test = base.extend<{ pageErrors: string[] }>({
  pageErrors: async ({ page }, use) => {
    const errors: string[] = [];
    page.on('pageerror', (err) => errors.push(err.message));
    await use(errors);
    expect(errors, '页面出现未捕获异常').toEqual([]);
  },
});

export { expect };
