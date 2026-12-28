import type { Request } from '@playwright/test';
import { HOST_BASE_URL } from '../support/env';
import { test, expect } from './helpers/fixtures';
import { DISH, TERMINAL_ID } from './helpers/ids';
import { createOrder, openBoard, setSearch, tableCard } from './helpers/pos';

/**
 * 卡 t_e67c15fa：作业屏顶栏「手动刷新」按钮 + 搜索框焦点联动。
 * 验收点：加载后焦点在 .wk-q；输入关键字列表只剩匹配项；点刷新按钮发出一次 GET /ActiveItems。
 */
test.describe('A 顶栏刷新 / 搜索焦点（t_e67c15fa）', () => {
  test('A1 加载完成后 document.activeElement 是搜索框 .wk-q', async ({ page }) => {
    await openBoard(page);

    await expect(page.locator('.wk-kbdock .wk-q')).toBeFocused();
    const active = await page.evaluate(() => {
      const el = document.activeElement as HTMLInputElement | null;
      return {
        tag: el ? el.tagName : '',
        cls: el ? el.className : '',
        act: el && el.dataset ? el.dataset.act : '',
      };
    });
    expect(active).toEqual({ tag: 'INPUT', cls: 'wk-q', act: 'q' });
  });

  test('A2 输入关键字 → 桌台列表被过滤，只剩匹配项；无匹配出空态；清空恢复', async ({ page, request }) => {
    // ka001 只有「宫保鸡丁」；ka002 只有「水煮鱼」（水煮鱼全库唯一，别的用例不点这道菜）
    await createOrder(request, 'ka001', [
      { ItemCode: DISH.kungpao.ItemCode, DishName: DISH.kungpao.DishName, Qty: 1 },
    ]);
    await createOrder(request, 'ka002', [
      { ItemCode: DISH.waterfish.ItemCode, DishName: DISH.waterfish.DishName, Qty: 1 },
    ]);

    await openBoard(page);
    const cards = page.locator('#cards .wk-card.v2card');

    // 关键字 ka00：两张桌都命中（满套跑时还有 ka003–ka006，同样命中）
    await setSearch(page, 'ka00');
    expect(await cards.count()).toBeGreaterThanOrEqual(2);

    // 换成 ka001：只剩 ka001
    await setSearch(page, 'ka001');
    await expect(cards).toHaveCount(1);
    await expect(cards.first()).toHaveAttribute('data-v', 'ka001');
    await expect(cards.first()).toContainText('宫保鸡丁');

    // 换成菜名「水煮鱼」：只剩有这道菜的 ka002（ka001 被过滤掉）
    await setSearch(page, '水煮鱼');
    await expect(cards).toHaveCount(1);
    await expect(cards.first()).toHaveAttribute('data-v', 'ka002');
    await expect(cards.first()).toContainText('水煮鱼');
    await expect(tableCard(page, 'ka001')).toHaveCount(0);

    // 无匹配 → 空态
    await setSearch(page, '没有这道菜');
    await expect(cards).toHaveCount(0);
    await expect(page.locator('#cards .empty')).toBeVisible();

    // 清空 → 列表恢复（多张桌时分页，只断言首页有卡、且再搜水煮鱼仍能找到 ka002）
    await setSearch(page, '');
    await expect(cards.first()).toBeVisible();
    expect(await cards.count()).toBeGreaterThanOrEqual(2);
    await setSearch(page, '水煮鱼');
    await expect(tableCard(page, 'ka002')).toContainText('水煮鱼');
  });

  test('A3 点顶栏「刷新」按钮 → 恰好发出一次 GET /ActiveItems', async ({ page }) => {
    await openBoard(page);
    const btn = page.locator('#wkRefreshBtn');
    await expect(btn).toBeVisible();
    await expect(btn).toHaveAttribute('data-act', 'refresh');
    await expect(btn).toHaveAttribute('aria-label', '刷新数据');
    await expect(btn).toBeEnabled();
    await expect(btn).toHaveAttribute('aria-busy', 'false');

    const activeItemsHits: string[] = [];
    const onRequest = (req: Request): void => {
      if (req.method() === 'GET' && req.url().includes('/ActiveItems')) {
        activeItemsHits.push(req.url());
      }
    };
    page.on('request', onRequest);

    const requestPromise = page.waitForRequest(
      (req) => req.method() === 'GET' && req.url().includes('/ActiveItems'),
    );
    const responsePromise = page.waitForResponse(
      (res) => res.request().method() === 'GET' && res.url().includes('/ActiveItems'),
    );

    await btn.click();

    const request = await requestPromise;
    expect(request.url()).toBe(`${HOST_BASE_URL}/api/Terminal/${TERMINAL_ID}/ActiveItems`);
    const response = await responsePromise;
    expect(response.status()).toBe(200);

    // 刷新结束：按钮恢复可点；这段时间内只多发了这一次 /ActiveItems
    await expect(btn).toBeEnabled();
    await expect(btn).toHaveAttribute('aria-busy', 'false');
    await page.waitForTimeout(700);
    expect(activeItemsHits).toHaveLength(1);
    page.off('request', onRequest);
  });
});
