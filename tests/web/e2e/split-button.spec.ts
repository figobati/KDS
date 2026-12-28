import { test, expect } from './helpers/fixtures';
import { DISH } from './helpers/ids';
import { createOrder, fetchActiveDetails, findDetailId, openBoard, selectTable, setSearch } from './helpers/pos';

/**
 * 卡 t_5c34afdf：桌台右栏「整桌划 / 选中划」合并为带下拉的分裂按钮。
 * 验收点：默认文案「选中划」；箭头弹出菜单（选中划 / 整桌划）；选「整桌划」→ 文案变 → 点主体发整桌 /Bump；
 * 切回「选中划」→ 只划勾中的行；点菜单外 / ESC 关闭。
 */
test.describe('C 分裂按钮（t_5c34afdf）', () => {
  test('C1 默认选中划 + 箭头菜单（ESC/点外关闭）→ 整桌划发整桌 /Bump → 切回选中划只划勾中行', async ({
    page,
    request,
  }) => {
    // ka005：整桌划用（3 条待做行：×2 / ×1 / ×1）
    const whole = await createOrder(request, 'ka005', [
      { ItemCode: DISH.kungpao.ItemCode, DishName: DISH.kungpao.DishName, Qty: 2 },
      { ItemCode: DISH.cauliflower.ItemCode, DishName: DISH.cauliflower.DishName, Qty: 1 },
      { ItemCode: DISH.steambass.ItemCode, DishName: DISH.steambass.DishName, Qty: 1 },
    ]);
    // ka006：切回「选中划」用（2 条待做行：×1 / ×1）
    await createOrder(request, 'ka006', [
      { ItemCode: DISH.kungpao.ItemCode, DishName: DISH.kungpao.DishName, Qty: 1 },
      { ItemCode: DISH.steambass.ItemCode, DishName: DISH.steambass.DishName, Qty: 1 },
    ]);
    const pickTargetId = await findDetailId(request, 'ka006', DISH.kungpao.DishName);
    const pickOtherId = await findDetailId(request, 'ka006', DISH.steambass.DishName);

    const bumpRequests: Array<{ DetailId: string; Qty: number; Stage: string }> = [];
    page.on('request', (req) => {
      if (req.method() === 'POST' && req.url().includes('/Bump')) {
        bumpRequests.push(req.postDataJSON() as { DetailId: string; Qty: number; Stage: string });
      }
    });

    await openBoard(page);
    await setSearch(page, 'ka005');
    await selectTable(page, 'ka005');

    const ft = page.locator('.wk-detail-ft');
    const main = ft.locator('.wk-split-main');
    const arrow = ft.locator('.wk-split-arrow');
    const menu = page.locator('.wk-bumpmenu');

    // 默认文案「选中划」；未勾选主按钮禁用；箭头恒可点
    await expect(main).toHaveText('选中划');
    await expect(main).toHaveAttribute('data-act', 'tpickBump');
    await expect(main).toBeDisabled();
    await expect(arrow).toBeEnabled();
    await expect(arrow).toHaveAttribute('aria-expanded', 'false');
    await expect(menu).toHaveCount(0);

    // 点箭头 → 弹出菜单（选中划 / 整桌划），当前项 aria-checked=true
    await arrow.click();
    await expect(menu).toBeVisible();
    await expect(arrow).toHaveAttribute('aria-expanded', 'true');
    const items = menu.locator('[data-act="tbumpSet"]');
    await expect(items).toHaveCount(2);
    await expect(items.nth(0)).toContainText('选中划');
    await expect(items.nth(1)).toContainText('整桌划');
    await expect(items.nth(0)).toHaveAttribute('data-v', 'pick');
    await expect(items.nth(1)).toHaveAttribute('data-v', 'whole');
    await expect(items.nth(0)).toHaveAttribute('aria-checked', 'true');
    await expect(items.nth(1)).toHaveAttribute('aria-checked', 'false');

    // ESC → 关闭菜单
    await page.keyboard.press('Escape');
    await expect(menu).toHaveCount(0);
    await expect(arrow).toHaveAttribute('aria-expanded', 'false');

    // 点菜单外 → 关闭菜单
    await arrow.click();
    await expect(menu).toBeVisible();
    await page.locator('.wk-top .wk-logo').click();
    await expect(menu).toHaveCount(0);
    await expect(arrow).toHaveAttribute('aria-expanded', 'false');

    // 菜单里选「整桌划」→ 菜单收起；按钮文案 / data-act 变整桌划；不直接划单
    await arrow.click();
    await expect(menu).toBeVisible();
    await menu.locator('[data-act="tbumpSet"][data-v="whole"]').click();
    await expect(menu).toHaveCount(0);
    await expect(main).toHaveText('整桌划');
    await expect(main).toHaveAttribute('data-act', 'twhole');
    await expect(main).toBeEnabled();
    expect(bumpRequests).toHaveLength(0);

    // 点主体 → 整桌 /Bump：ka005 三条待做行各 1 次，Qty = 各行剩余份数（2 / 1 / 1）
    const wholeRefresh = page.waitForResponse(
      (res) => res.request().method() === 'GET' && res.url().includes('/ActiveItems'),
    );
    await main.click();
    await expect.poll(() => bumpRequests.length, { timeout: 20_000 }).toBe(3);
    expect(bumpRequests.map((b) => b.DetailId)).toEqual(whole.detailIds);
    expect(bumpRequests.map((b) => b.Qty)).toEqual([2, 1, 1]);
    expect(bumpRequests.every((b) => b.Stage === 'Prep')).toBe(true);
    expect((await wholeRefresh).status()).toBe(200);

    // 整桌划完：该桌在本工序已无待做行 → 待切配列表里卡消失；落库三条都推进到 Cook（下一工序整份待做）
    await expect(page.locator('#cards .wk-card.v2card[data-v="ka005"]')).toHaveCount(0);
    const activeWhole = await fetchActiveDetails(request);
    const expectedQty: Record<string, number> = {
      [whole.detailIds[0]]: 2,
      [whole.detailIds[1]]: 1,
      [whole.detailIds[2]]: 1,
    };
    for (const detailId of whole.detailIds) {
      const line = activeWhole.find((d) => d.DetailId === detailId);
      expect(line, `ActiveItems 应有 ${detailId}`).toBeTruthy();
      expect(line!.Stage).toBe('Cook');
      expect(line!.Qty).toBe(expectedQty[detailId]);
      expect(line!.RemainingQty).toBe(expectedQty[detailId]);
    }

    // 换到 ka006：S.tbump 保留上次选的「整桌划」；点箭头切回「选中划」
    bumpRequests.length = 0;
    await setSearch(page, 'ka006');
    await selectTable(page, 'ka006');
    await expect(main).toHaveText('整桌划');
    await expect(main).toHaveAttribute('data-act', 'twhole');

    await arrow.click();
    await expect(menu).toBeVisible();
    await menu.locator('[data-act="tbumpSet"][data-v="pick"]').click();
    await expect(menu).toHaveCount(0);
    await expect(main).toHaveText('选中划');
    await expect(main).toHaveAttribute('data-act', 'tpickBump');
    await expect(main).toBeDisabled();

    // 勾中 1 行 → 主按钮可点 → 只划这一行（1 次 /Bump，另一行不动）
    const pickRow = page.locator(`.wk-detail .wk-drow[data-v="${pickTargetId}"]`);
    await pickRow.locator('.nm').click();
    await expect(page.locator(`.wk-detail .wk-drow[data-v="${pickTargetId}"]`)).toHaveAttribute('aria-checked', 'true');
    await expect(main).toBeEnabled();

    const pickRefresh = page.waitForResponse(
      (res) => res.request().method() === 'GET' && res.url().includes('/ActiveItems'),
    );
    await main.click();
    await expect.poll(() => bumpRequests.length, { timeout: 20_000 }).toBe(1);
    expect(bumpRequests[0].DetailId).toBe(pickTargetId);
    expect(bumpRequests[0].Qty).toBe(1);
    expect(bumpRequests[0].Stage).toBe('Prep');
    expect((await pickRefresh).status()).toBe(200);

    // 落库校验：勾中的那行划完推进 Cook；另一行仍在 Prep 待做（未被划）
    const activePick = await fetchActiveDetails(request);
    const picked = activePick.find((d) => d.DetailId === pickTargetId);
    const other = activePick.find((d) => d.DetailId === pickOtherId);
    expect(picked).toBeTruthy();
    expect(other).toBeTruthy();
    expect(picked!.Stage).toBe('Cook');
    expect(picked!.Qty).toBe(1);
    expect(other!.Stage).toBe('Prep');
    expect(other!.RemainingQty).toBe(1);
    // 桌上还有待做行 → 卡还在；右栏两行都在，选中态已清空
    await expect(page.locator('#cards .wk-card.v2card[data-v="ka006"]')).toBeVisible();
    await expect(page.locator('.wk-detail .wk-drow[data-act="tpick"]')).toHaveCount(2);
    await expect(page.locator(`.wk-detail .wk-drow[data-v="${pickOtherId}"]`)).toHaveAttribute('aria-checked', 'false');
  });
});
