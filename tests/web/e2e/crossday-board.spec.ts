import { test, expect } from './helpers/fixtures';
import {
  createOrderOnTable,
  dbRun,
  deleteOrderRows,
  tableUidOf,
} from './helpers/admin';
import { DISH, TERMINAL_ID } from './helpers/ids';
import { openBoard, tableCard } from './helpers/pos';

/**
 * 归档 / 营业日 / 日志-卡12（t_5cb1cbe3）：作业屏（app.html）跨日菜品展示。
 *
 * 覆盖：跨日菜红标（`跨日 N 天`，按 IsCrossDay + CrossDayDays）→ 卡内行置顶 →
 * 桌台卡置顶（跨日桌排到最前）→ 顶部提示条「跨日未完成 · 跨日 N 道」。
 * 只占用 ka001 / ka002，用例结束（含失败）删掉自己造的两张单，不影响后续既有用例。
 */
test.describe('E 作业屏跨日菜品（t_5cb1cbe3）', () => {
  test('E1 跨日菜红标 + 卡内行置顶 + 桌台卡置顶 + 顶部提示条', async ({ page, request }) => {
    const normalDish = DISH.cauliflower.DishName;
    const crossDish = DISH.steambass.DishName;

    // ka001：普通桌（非跨日）
    const ka001 = await createOrderOnTable(request, 'ka001', tableUidOf('ka001'), [
      { ItemCode: DISH.cauliflower.ItemCode, DishName: normalDish, Qty: 1 },
    ]);
    // ka002：第 1 行普通、第 2 行跨日（2 天）
    const ka002 = await createOrderOnTable(request, 'ka002', tableUidOf('ka002'), [
      { ItemCode: DISH.kungpao.ItemCode, DishName: DISH.kungpao.DishName, Qty: 1 },
      { ItemCode: DISH.steambass.ItemCode, DishName: crossDish, Qty: 1 },
    ]);
    const crossDetailId = ka002.detailIds[1];

    try {
      dbRun('UPDATE OrderDetail SET IsCrossDay = 1, CrossDayDays = 2 WHERE DetailId = ?', [crossDetailId]);

      // 接口契约：ActiveItems 的明细已带 IsCrossDay / CrossDayDays（卡 8 字段）
      const apiRes = await request.get(`/api/Terminal/${TERMINAL_ID}/ActiveItems`);
      const apiBody = (await apiRes.json()) as {
        ErrorCode: string;
        Details: Array<{ DetailId: string; IsCrossDay?: boolean; CrossDayDays?: number }>;
      };
      expect(apiBody.ErrorCode).toBe('OK');
      const crossRow = apiBody.Details.find((d) => d.DetailId === crossDetailId);
      expect(crossRow, 'ActiveItems 应有跨日明细').toBeTruthy();
      expect(crossRow!.IsCrossDay).toBe(true);
      expect(crossRow!.CrossDayDays).toBe(2);

      await openBoard(page);

      // 顶部提示条：跨日未完成 · 跨日 1 道
      const crossBar = page.locator('#wkCrossBar');
      await expect(crossBar).toBeVisible();
      await expect(crossBar).toContainText('跨日未完成');
      await expect(crossBar).toContainText('跨日 1 道');

      // 桌台卡置顶：ka002（跨日）排在 ka001（普通）前面
      const cards = page.locator('#cards .wk-card.v2card');
      await expect(cards).toHaveCount(2);
      await expect(cards.nth(0)).toHaveAttribute('data-v', 'ka002');
      await expect(cards.nth(1)).toHaveAttribute('data-v', 'ka001');

      // 卡内行置顶 + 红标：ka002 第 2 行跨日菜排到第一行，带「跨日 2 天」红标
      const crossCard = tableCard(page, 'ka002');
      const rows = crossCard.locator('.wk-row');
      await expect(rows).toHaveCount(2);
      await expect(rows.nth(0)).toContainText(crossDish);
      const badge = rows.nth(0).locator('.bdg-cross');
      await expect(badge).toBeVisible();
      await expect(badge).toHaveText('跨日 2 天');
      await expect(rows.nth(1)).toContainText(DISH.kungpao.DishName);
      await expect(rows.nth(1).locator('.bdg-cross')).toHaveCount(0);

      // 普通桌卡无红标
      const normalCard = tableCard(page, 'ka001');
      await expect(normalCard).toContainText(normalDish);
      await expect(normalCard.locator('.bdg-cross')).toHaveCount(0);
    } finally {
      // 清掉自己造的订单（明细 + 头），避免污染后续用例
      deleteOrderRows(ka001.orderId);
      deleteOrderRows(ka002.orderId);
    }
  });

  test('E2 无跨日菜时顶部提示条不出现', async ({ page, request }) => {
    const ka001 = await createOrderOnTable(request, 'ka001', tableUidOf('ka001'), [
      { ItemCode: DISH.cauliflower.ItemCode, DishName: DISH.cauliflower.DishName, Qty: 1 },
    ]);
    try {
      await openBoard(page);
      await expect(tableCard(page, 'ka001')).toBeVisible();
      await expect(page.locator('#wkCrossBar')).toHaveCount(0);
      await expect(tableCard(page, 'ka001').locator('.bdg-cross')).toHaveCount(0);
    } finally {
      deleteOrderRows(ka001.orderId);
    }
  });
});
