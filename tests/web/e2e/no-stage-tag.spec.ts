import { test, expect } from './helpers/fixtures';
import { cancelOrderOnPos } from './helpers/admin';
import { DISH } from './helpers/ids';
import { createOrder, findDetailId, openBoard, selectTable, setSearch, tableCard } from './helpers/pos';

/**
 * 卡 t_0c4cb7e5：去掉行上重复的工序名（切配 / 制作 / 传菜）。
 * 口径：工序由工序页签表达，待处理各页签的行上不再标工序；只有「已切配 / 已制作 / 已传菜」
 * 完成子视图的行 Stage 不唯一 → 行上标该行「当前实际所在工序」（切配/制作/传菜/完成）。
 */
test.describe('D 行上不重复标工序（t_0c4cb7e5）', () => {
  test('D1 桌台模式·待切配页签：卡片行小字与右栏明细都不含工序名「切配」', async ({ page, request }) => {
    const created: string[] = [];
    try {
      const order = await createOrder(request, 'ka001', [
        { ItemCode: DISH.kungpao.ItemCode, DishName: DISH.kungpao.DishName, Qty: 1 },
        { ItemCode: DISH.cauliflower.ItemCode, DishName: DISH.cauliflower.DishName, Qty: 1 },
      ]);
      created.push(order.posOrderNo);

      await openBoard(page);
      await setSearch(page, 'ka001');
      await selectTable(page, 'ka001');

      // 卡片：两行菜（无规格 / 口味 / 做法）→ 没有第二行小字，整张卡不含「切配」
      const card = tableCard(page, 'ka001');
      const rows = card.locator('.wk-row');
      await expect(rows).toHaveCount(2);
      await expect(card.locator('.wk-row small')).toHaveCount(0);
      await expect(card).not.toContainText('切配');

      // 右栏明细：两行都不含工序名（sub 只剩规格/口味/做法，没有则显示「—」）
      const drow = page.locator('.wk-detail .wk-drow[data-act="tpick"]');
      await expect(drow).toHaveCount(2);
      for (const i of [0, 1]) {
        await expect(drow.nth(i).locator('.nm small')).not.toContainText('切配');
        await expect(drow.nth(i)).not.toContainText('切配');
      }
    } finally {
      for (const posOrderNo of created) {
        await cancelOrderOnPos(request, posOrderNo);
      }
    }
  });

  test('D2 菜品模式（合并）：卡片 mtag 不含「切配」；右栏明细行不渲染工序小徽标 mrd-stg', async ({
    page,
    request,
  }) => {
    const created: string[] = [];
    try {
      const order = await createOrder(request, 'ka001', [
        { ItemCode: DISH.kungpao.ItemCode, DishName: DISH.kungpao.DishName, Qty: 1 },
        { ItemCode: DISH.cauliflower.ItemCode, DishName: DISH.cauliflower.DishName, Qty: 1 },
      ]);
      created.push(order.posOrderNo);

      await openBoard(page);
      await setSearch(page, 'ka001');
      // 切到菜品模式（合并形态）
      await page.locator('[data-act="view"][data-v="merge"]').click();

      const cards = page.locator('#cards .wk-card.mcard');
      await expect(cards).toHaveCount(2);
      // 两道菜都只有菜名 + 桌数（没有规格/口味/做法，也没有工序聚合标签）
      await expect(cards.locator('.mtag')).toHaveCount(0);
      await expect(page.locator('#cards')).not.toContainText('切配');

      // 选中一张合并卡 → 右栏逐桌明细：待处理视角不渲染工序小徽标
      await cards.first().click();
      const mrows = page.locator('.wk-detail .mrd-row');
      await expect(mrows).toHaveCount(1);
      await expect(page.locator('.wk-detail .mrd-stg')).toHaveCount(0);
      await expect(mrows.first()).not.toContainText('切配');
    } finally {
      for (const posOrderNo of created) {
        await cancelOrderOnPos(request, posOrderNo);
      }
    }
  });

  test('D3 完成子视图「已切配」：行上标该行当前实际工序（制作），不是页签工序「切配」；右栏 mrd-stg 显示「制」', async ({
    page,
    request,
  }) => {
    const created: string[] = [];
    try {
      const order = await createOrder(request, 'ka002', [
        { ItemCode: DISH.kungpao.ItemCode, DishName: DISH.kungpao.DishName, Qty: 1 },
        { ItemCode: DISH.cauliflower.ItemCode, DishName: DISH.cauliflower.DishName, Qty: 1 },
      ]);
      created.push(order.posOrderNo);
      const bumpedId = await findDetailId(request, 'ka002', DISH.kungpao.DishName);

      await openBoard(page);
      await setSearch(page, 'ka002');
      await selectTable(page, 'ka002');

      // 待处理视角：两行都无工序小字（D1 同口径）
      const card = tableCard(page, 'ka002');
      await expect(card.locator('.wk-row')).toHaveCount(2);
      await expect(card.locator('.wk-row small')).toHaveCount(0);

      // 勾中「宫保鸡丁」→ 选中划 → 该行推进到下一工序（Cook = 制作）
      const rail = page.locator(`.wk-detail .wk-drow[data-v="${bumpedId}"]`);
      await rail.locator('.nm').click();
      await expect(page.locator(`.wk-detail .wk-drow[data-v="${bumpedId}"]`)).toHaveAttribute('aria-checked', 'true');
      const refresh = page.waitForResponse(
        (res) => res.request().method() === 'GET' && res.url().includes('/ActiveItems'),
      );
      await page.locator('.wk-detail-ft .wk-split-main').click();
      expect((await refresh).status()).toBe(200);

      // 待处理卡片只剩未划的「干锅花菜」
      await expect(card.locator('.wk-row')).toHaveCount(1);
      await expect(card).toContainText(DISH.cauliflower.DishName);

      // 工序页签（待切配）箭头 → 菜单选「已切配」完成子视图
      const arrow = page.locator('.v2-arrowbtn[data-v="待切配"]');
      await expect(arrow).toBeVisible();
      await arrow.click();
      const menu = page.locator('.v2-menu');
      await expect(menu).toBeVisible();
      await menu.locator('button', { hasText: '已切配' }).click();
      await expect(menu).toHaveCount(0);

      // 已切配子视图：行上是该行「当前实际工序」= 制作，不是页签工序「切配」
      await expect(card.locator('.wk-row')).toHaveCount(1);
      const doneRow = card.locator('.wk-row');
      await expect(doneRow).toContainText(DISH.kungpao.DishName);
      await expect(doneRow.locator('small')).toHaveText('制作');
      await expect(doneRow).not.toContainText('切配');
      // 右栏明细 sub 同步显示该行实际工序
      await expect(page.locator(`.wk-detail .wk-drow[data-v="${bumpedId}"] .nm small`)).toHaveText('制作');

      // 菜品模式（合并）· 已切配：右栏逐桌明细的工序小徽标标该行实际工序（制 / 制作，s-cook），不是页签工序（切）
      await page.locator('[data-act="view"][data-v="merge"]').click();
      const mcard = page.locator('#cards .wk-card.mcard', { hasText: DISH.kungpao.DishName });
      await expect(mcard).toBeVisible();
      await mcard.click();
      const mrow = page.locator('.wk-detail .mrd-row');
      await expect(mrow).toHaveCount(1);
      const stg = mrow.locator('.mrd-stg');
      await expect(stg).toHaveCount(1);
      await expect(stg).toHaveText('制');
      await expect(stg).toHaveAttribute('title', '制作');
      await expect(stg).toHaveClass(/\bs-cook\b/);
      await expect(mrow).not.toContainText('切配');
    } finally {
      for (const posOrderNo of created) {
        await cancelOrderOnPos(request, posOrderNo);
      }
    }
  });
});
