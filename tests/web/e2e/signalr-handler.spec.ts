import { Page } from '@playwright/test';
import { test, expect } from './helpers/fixtures';
import { cancelOrderOnPos } from './helpers/admin';
import { DISH } from './helpers/ids';
import { createOrder, findDetailId, openBoard, selectTable, setSearch } from './helpers/pos';

/** 读页面上的 KDS_CLIENT.hub() 探针（验收探针，非接口契约）。 */
function hubProbe(page: Page): Promise<{ state: string; applied: number; lastAt: number }> {
  return page.evaluate(
    () =>
      (window as unknown as { KDS_CLIENT: { hub(): { state: string; applied: number; lastAt: number } } })
        .KDS_CLIENT.hub(),
  );
}

/**
 * 卡 t_8a45571e：作业屏 SignalR 推送回调不得返回值。
 *
 * 现象：conn.on('LineCompleted', applyIncrement) 直接挂了返回 true/false 的 applyIncrement，
 * SignalR 客户端在服务端 SendAsync 广播后收到非 undefined 返回值 → console 打
 * 「Result given for 'linecompleted' method but server is not expecting a result.」。
 * 验收：划单触发一次 LineCompleted 后 console 无该字样；toast 照常出现、推送仍生效
 * （待处理列表里该桌台卡消失；另一屏关掉轮询后靠 LineCompleted 推送也能移除）。
 */
test.describe('F 作业屏 SignalR 回调不返回值（t_8a45571e）', () => {
  test('F1 勾行点「选中划」触发 LineCompleted：console 无 Result given for，推送仍生效且另一屏同步移除', async ({
    page,
    context,
    request,
  }) => {
    let posOrderNo = '';
    const pageConsole: string[] = [];
    page.on('console', (msg) => pageConsole.push(msg.text()));

    const page2 = await context.newPage();
    const page2Console: string[] = [];
    page2.on('console', (msg) => page2Console.push(msg.text()));

    try {
      // ka001 只占这一张单（别的用例按字母序在前且已取消自己的单；本用例结束也取消）
      const order = await createOrder(request, 'ka001', [
        { ItemCode: DISH.steambass.ItemCode, DishName: DISH.steambass.DishName, Qty: 1 },
      ]);
      posOrderNo = order.posOrderNo;
      const detailId = await findDetailId(request, 'ka001', DISH.steambass.DishName);

      // 第一屏（被操作屏）
      await openBoard(page);
      await setSearch(page, 'ka001');
      await selectTable(page, 'ka001');
      await expect(page.locator(`.wk-detail .wk-drow[data-v="${detailId}"]`)).toBeVisible();

      // 第二屏（另一屏，同终端）：把轮询间隔放大，确保下面的移除只可能来自 LineCompleted 推送
      await openBoard(page2, '/app.html?poll=600000');
      await setSearch(page2, 'ka001');
      await selectTable(page2, 'ka001');
      await expect(page2.locator(`.wk-detail .wk-drow[data-v="${detailId}"]`)).toBeVisible();
      await expect.poll(async () => (await hubProbe(page2)).state, { timeout: 15_000 }).toBe('on');
      const page2AppliedBefore = (await hubProbe(page2)).applied;

      // 第一屏勾中该行 → 「选中划」可点 → 点击触发 POST /Bump → 服务端广播 LineCompleted
      const row = page.locator(`.wk-detail .wk-drow[data-v="${detailId}"]`);
      await row.locator('.nm').click();
      await expect(page.locator(`.wk-detail .wk-drow[data-v="${detailId}"]`)).toHaveAttribute('aria-checked', 'true');

      const main = page.locator('.wk-detail-ft .wk-split-main');
      await expect(main).toHaveText('选中划');
      await expect(main).toBeEnabled();

      const bumpRequest = page.waitForRequest((req) => req.method() === 'POST' && req.url().includes('/Bump'));
      const bumpResponse = page.waitForResponse(
        (res) => res.request().method() === 'POST' && res.url().includes('/Bump'),
      );
      await main.click();

      const req = await bumpRequest;
      expect((req.postDataJSON() as { DetailId: string; Qty: number }).DetailId).toBe(detailId);
      expect((await bumpResponse).status()).toBe(200);

      // 推送/刷新仍然生效：toast 正常出现，待处理列表里该桌已无待做行（卡消失）
      await expect(page.locator('.wk-toast')).toBeVisible();
      await expect(page.locator('.wk-toast')).toContainText(DISH.steambass.DishName);
      await expect(page.locator('#cards .wk-card.v2card[data-v="ka001"]')).toHaveCount(0);

      // 另一屏（轮询已放大）靠 LineCompleted 推送应用了增量：待处理卡同样消失、hub.applied 增长
      await expect(page2.locator('#cards .wk-card.v2card[data-v="ka001"]')).toHaveCount(0, { timeout: 10_000 });
      await expect.poll(async () => (await hubProbe(page2)).applied).toBeGreaterThan(page2AppliedBefore);

      // 等一拍收齐 console 尾巴，再断言两份屏都没有 SignalR 的「返回了结果」告警
      await page.waitForTimeout(500);
      const offenders = [...pageConsole, ...page2Console].filter((m) => m.includes('Result given for'));
      expect(offenders, `console 不应出现 SignalR Result given for：${offenders.join(' | ')}`).toEqual([]);
    } finally {
      await page2.close();
      if (posOrderNo) {
        await cancelOrderOnPos(request, posOrderNo);
      }
    }
  });
});
