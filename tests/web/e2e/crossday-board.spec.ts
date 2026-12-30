import type { Page } from '@playwright/test';
import { test, expect } from './helpers/fixtures';
import { cancelOrderOnPos, dbRun, reloadBoardProjection } from './helpers/admin';
import { DISH, TERMINAL_ID } from './helpers/ids';
import { createOrder, openBoard, setSearch, tableCard } from './helpers/pos';

/**
 * 归档 / 营业日 / 日志-卡12（t_5cb1cbe3）：作业屏（app.html）跨日菜品展示。
 *
 * 覆盖：跨日菜红标（`跨日 N 天`，按 IsCrossDay + CrossDayDays）→ 卡内行置顶 →
 * 桌台卡置顶（跨日桌排到最前）→ 顶部提示条「跨日未完成 · 跨日 N 道」。
 * 只占用 ka001 / ka002（大厅综合屏可见）；用例结束（含失败）走真接口 Order.Cancel 取消
 * 自己造的两张单（DB 与内存投影同步清零），不影响后续既有用例。
 */
/** 提示条版面断言（t_9af04ecf）：卡片区顶部的矮横条——横跨卡片区整宽、一行高、在卡片区上方。 */
async function expectCrossBarAboveCards(page: Page) {
  const bar = page.locator('#wkCrossBar');
  const grid = page.locator('#cards');
  await expect(bar).toBeVisible();
  // renderBoard 里 rAF 会再重绘一次 → 等版面收敛后再量
  await expect
    .poll(
      async () => {
        const b = await bar.boundingBox();
        const g = await grid.boundingBox();
        return b && g ? b.width / g.width : 0;
      },
      { message: '提示条应横跨卡片区（宽度 ≥ #cards 宽的 95%）' },
    )
    .toBeGreaterThanOrEqual(0.95);
  const b = (await bar.boundingBox())!;
  const g = (await grid.boundingBox())!;
  expect(b.height, '提示条应是一行矮横条（高度 ≤ 48px）').toBeLessThanOrEqual(48);
  expect(b.y, '提示条应在卡片区上方，而不是键盘与卡片区之间的窄竖列').toBeLessThan(g.y);
  return { bar: b, grid: g };
}

test.describe('E 作业屏跨日菜品（t_5cb1cbe3）', () => {
  test('E1 跨日菜红标 + 卡内行置顶 + 桌台卡置顶 + 顶部提示条', async ({ page, request }) => {
    const normalDish = DISH.cauliflower.DishName;
    const crossDish = DISH.steambass.DishName;
    const created: string[] = [];

    try {
      // ka001：普通桌（非跨日）
      const ka001 = await createOrder(request, 'ka001', [
        { ItemCode: DISH.cauliflower.ItemCode, DishName: normalDish, Qty: 1 },
      ]);
      created.push(ka001.posOrderNo);
      // ka002：第 1 行普通、第 2 行跨日（2 天）
      const ka002 = await createOrder(request, 'ka002', [
        { ItemCode: DISH.kungpao.ItemCode, DishName: DISH.kungpao.DishName, Qty: 1 },
        { ItemCode: DISH.steambass.ItemCode, DishName: crossDish, Qty: 1 },
      ]);
      created.push(ka002.posOrderNo);
      const crossDetailId = ka002.detailIds[1];

      // EF 把 Guid 存大写 TEXT（接口 JSON 小写），改库参数统一大写；再重载 Master 投影让 ActiveItems 带上标记
      dbRun('UPDATE OrderDetail SET IsCrossDay = 1, CrossDayDays = 2 WHERE DetailId = ?', [
        crossDetailId.toUpperCase(),
      ]);
      await reloadBoardProjection(request);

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

      // 顶部提示条（t_be5dfdc3 文案去重）：跨日未完成 · 1 道（中文只保留一个「跨日」）
      const crossBar = page.locator('#wkCrossBar');
      await expect(crossBar).toBeVisible();
      await expect(crossBar).toHaveText('跨日未完成 · 1 道');
      await expect(crossBar).not.toContainText('跨日未完成 跨日');

      // 版面（t_9af04ecf）：提示条是卡片区顶部的矮横条，不是键盘与卡片区之间的窄竖柱
      const cardsEl = page.locator('#cards');
      // renderBoard 里 rAF 会再重绘一次 → 等版面收敛后再量
      await expect
        .poll(
          async () => {
            const b = await crossBar.boundingBox();
            const g = await cardsEl.boundingBox();
            return b && g ? b.width / g.width : 0;
          },
          { message: '提示条应横跨卡片区（宽度 ≥ #cards 宽的 95%）' },
        )
        .toBeGreaterThanOrEqual(0.95);
      const barBox = (await crossBar.boundingBox())!;
      const gridBox = (await cardsEl.boundingBox())!;
      expect(barBox.height, '提示条应是一行矮横条（高度 ≤ 48px）').toBeLessThanOrEqual(48);
      expect(barBox.y, '提示条应在卡片区上方，而不是左侧窄列').toBeLessThan(gridBox.y);
      expect(Math.abs(barBox.x - gridBox.x), '提示条 x 应与卡片区对齐').toBeLessThanOrEqual(2);
      // 不占横向宽度：同一帧内把提示条藏掉，卡片区宽度不应变化（旧版竖列一藏，卡片区立刻变宽）
      const widthDelta = await page.evaluate(() => {
        const bar = document.getElementById('wkCrossBar')!;
        const grid = document.getElementById('cards')!;
        const before = grid.getBoundingClientRect().width;
        bar.style.display = 'none';
        const after = grid.getBoundingClientRect().width;
        bar.style.display = '';
        return after - before;
      });
      expect(Math.abs(widthDelta), '提示条不应挤占卡片区宽度').toBeLessThanOrEqual(1);
      // 键盘默认展开：提示条不挤占、不遮挡底座
      await expect(page.locator('.wk-kbdock')).toBeVisible();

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
      for (const posOrderNo of created) {
        await cancelOrderOnPos(request, posOrderNo);
      }
    }
  });

  test('E2 无跨日菜时顶部提示条不出现', async ({ page, request }) => {
    let posOrderNo = '';
    try {
      const ka001 = await createOrder(request, 'ka001', [
        { ItemCode: DISH.cauliflower.ItemCode, DishName: DISH.cauliflower.DishName, Qty: 1 },
      ]);
      posOrderNo = ka001.posOrderNo;
      await openBoard(page);
      await expect(tableCard(page, 'ka001')).toBeVisible();
      await expect(page.locator('#wkCrossBar')).toHaveCount(0);
      await expect(tableCard(page, 'ka001').locator('.bdg-cross')).toHaveCount(0);
    } finally {
      if (posOrderNo) {
        await cancelOrderOnPos(request, posOrderNo);
      }
    }
  });

  test('E3 键盘收起 / RTL 下顶部提示条仍是卡片区上方横条（t_9af04ecf）', async ({ page, request }) => {
    let posOrderNo = '';
    try {
      const ka001 = await createOrder(request, 'ka001', [
        { ItemCode: DISH.steambass.ItemCode, DishName: DISH.steambass.DishName, Qty: 1 },
      ]);
      posOrderNo = ka001.posOrderNo;
      dbRun('UPDATE OrderDetail SET IsCrossDay = 1, CrossDayDays = 1 WHERE DetailId = ?', [
        ka001.detailIds[0].toUpperCase(),
      ]);
      await reloadBoardProjection(request);

      // RTL：经屏端设置把语言切到 ar（?lang=ar 深链会被 /Config.CurrentLang 覆盖回 zh）
      await openBoard(page);
      await page.locator('.wk-rail-item[data-v="settings"]').click();
      await page.locator('[data-act="set:lang"][data-v="ar"]').click();
      await page.locator('.setpg-back').click();
      await expect(page.locator('html')).toHaveAttribute('dir', 'rtl');
      const rtl = await expectCrossBarAboveCards(page);
      expect(
        Math.abs(rtl.bar.x + rtl.bar.width - (rtl.grid.x + rtl.grid.width)),
        'RTL 下提示条应与卡片区右缘对齐',
      ).toBeLessThanOrEqual(2);

      // 空态（筛不到桌台 → 卡片区只剩空态占位）下提示条仍在卡片区上方
      await setSearch(page, 'zzz-no-such-table');
      await expect(page.locator('#cards .empty')).toBeVisible();
      await expectCrossBarAboveCards(page);
      await setSearch(page, '');
      await expect(page.locator('#cards .wk-card.v2card')).toHaveCount(1);

      // 键盘收起（底座不在）：提示条仍横在卡片区上方
      await page.locator('.wk-kb-toggle').click();
      await expect(page.locator('.wk-kbdock')).toHaveCount(0);
      await expectCrossBarAboveCards(page);
    } finally {
      if (posOrderNo) {
        await cancelOrderOnPos(request, posOrderNo);
      }
    }
  });
});
