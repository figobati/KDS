import { Page } from '@playwright/test';
import { test, expect } from './helpers/fixtures';
import { cancelOrderOnPos } from './helpers/admin';
import { DISH } from './helpers/ids';
import { findDetailId, openBoard, selectTable, setSearch, syncDish, syncTable, tableCard, createOrder } from './helpers/pos';

/**
 * 卡 t_0e3e2347：桌台卡片份数区 → 数字键盘（部分划）；点行 = 划 1 份；
 * 称重菜（SaleMode=ByWeight）点行 = 整行划完（不再发 Qty=1 被 WEIGHED_ITEM_NOT_SPLITTABLE 拒）。
 *
 * 用例桌台用 DiningTable.Sync 自建（p901…），不动种子 ka001–ka006，避免与其他 spec 串台。
 */

interface BumpCall {
  DetailId: string;
  Qty: number;
  Version: number;
}

/** 收集页面发出的 POST /Bump 载荷。 */
function trackBumps(page: Page): BumpCall[] {
  const calls: BumpCall[] = [];
  page.on('request', (req) => {
    if (req.method() === 'POST' && req.url().includes('/Bump')) {
      calls.push(req.postDataJSON() as BumpCall);
    }
  });
  return calls;
}

/** 等下一次 ActiveItems 刷新（划单后 force refresh）。 */
function waitActiveItems(page: Page) {
  return page.waitForResponse((res) => res.request().method() === 'GET' && res.url().includes('/ActiveItems'));
}

async function openTable(page: Page, code: string): Promise<void> {
  // 固定「待切配」页签：用例里前面的划单会把行推进到后续工序，自动挑工序会飘走
  await openBoard(page, '待切配');
  await setSearch(page, code);
  await expect(tableCard(page, code)).toBeVisible();
}

/** 本 spec 造的单：每个用例结束走真接口 Order.Cancel 清场（等价于 crossday 的 finally），
 *  避免推进到后续工序的行 / 未划完的行残留到后面的 spec（它们会改变自动挑工序与卡数）。 */
const createdOrders: string[] = [];

async function makeOrder(
  request: Parameters<typeof createOrder>[0],
  tableCode: string,
  lines: Parameters<typeof createOrder>[2],
) {
  const order = await createOrder(request, tableCode, lines);
  createdOrders.push(order.posOrderNo);
  return order;
}

test.afterEach(async ({ request }) => {
  while (createdOrders.length > 0) {
    const posOrderNo = createdOrders.pop()!;
    await cancelOrderOnPos(request, posOrderNo);
  }
});

/** 称重菜测试品项（ByWeight + 步长 0.1，称重单位）。 */
const WEIGH_DISH = { ItemCode: 'd_weigh_web', DishName: '称重鲈鱼' };
const WEIGH_DISH_2 = { ItemCode: 'd_weigh_web2', DishName: '称重石斑' };

test.describe('桌台卡片 份数区数字键盘 + 称重菜整行划（t_0e3e2347）', () => {
  test.beforeAll(async ({ request }) => {
    // 称重品项：SaleMode=ByWeight，步长 0.1（Menu.Sync 的 QtyStep 只接受 0.1 的倍数）
    await syncDish(request, { ...WEIGH_DISH, SaleMode: 'ByWeight', QtyStep: 0.1, Unit: '千克' });
    await syncDish(request, { ...WEIGH_DISH_2, SaleMode: 'ByWeight', QtyStep: 0.1, Unit: '千克' });
    for (const code of ['p901', 'p902', 'p903', 'p904', 'p905', 'p906', 'p907', 'p908']) {
      await syncTable(request, code);
    }
  });

  test('C1 ×2 的行：点份数区 → 弹窗预填 2 → 确定 → 一次 POST /Bump Qty=2 → 行消失 + toast', async ({
    page,
    request,
  }) => {
    await makeOrder(request, 'p901', [
      { ItemCode: DISH.kungpao.ItemCode, DishName: DISH.kungpao.DishName, Qty: 2 },
    ]);
    const calls = trackBumps(page);
    await openTable(page, 'p901');

    const card = tableCard(page, 'p901');
    const row = card.locator('.wk-row', { hasText: DISH.kungpao.DishName });
    await expect(row).toHaveCount(1);
    // 多份行：份数区带独立入口 + 下拉箭头；未开始不再重复一个 ×N 进度徽标
    // （份数区已有「2 份」，进度徽标只在部分完成后显示 1/2；t_b2997c95 角标减负）
    const qty = row.locator('.wk-qty');
    await expect(qty).toHaveAttribute('data-act', 'tqty');
    await expect(qty.locator('.wk-qchev')).toBeVisible();
    await expect(row.locator('.wk-qprog'), '未开始不显示 ×N').toHaveCount(0);
    await expect(row).not.toContainText('×2');

    // 点份数区 → 数字键盘弹窗（部分划），默认预填剩余全部 2
    await qty.click();
    const modal = page.locator('#kdsPartModal');
    await expect(modal).toBeVisible();
    await expect(modal.locator('#kdsPartDisp')).toHaveText('2');
    await expect(modal.locator('#kdsPartSub')).toHaveText('剩 2 份');
    await expect(modal.locator('#kdsPartOk')).toBeEnabled();
    expect(calls, '只开弹窗不应发划单请求').toHaveLength(0);

    // 确定 → 一次 POST Qty=2
    const refreshed = waitActiveItems(page);
    await modal.locator('#kdsPartOk').click();
    await refreshed;

    expect(calls).toHaveLength(1);
    expect(calls[0].Qty).toBe(2);
    await expect(modal).toHaveCount(0);
    await expect(page.locator('.wk-toast')).toContainText(DISH.kungpao.DishName);
    await expect(row).toHaveCount(0);
  });

  test('C2 点行（非份数区）→ 只划 1 份显示 1/2；剩余=1 无下拉箭头，再点份数区等同点行 → 划完', async ({
    page,
    request,
  }) => {
    await makeOrder(request, 'p902', [
      { ItemCode: DISH.kungpao.ItemCode, DishName: DISH.kungpao.DishName, Qty: 2 },
    ]);
    const calls = trackBumps(page);
    await openTable(page, 'p902');

    const card = tableCard(page, 'p902');
    const row = card.locator('.wk-row', { hasText: DISH.kungpao.DishName });

    // 点行的其他区域（菜名）→ 划 1 份
    let refreshed = waitActiveItems(page);
    await row.locator('.wk-nm').click();
    await refreshed;
    expect(calls).toHaveLength(1);
    expect(calls[0].Qty).toBe(1);

    // 剩 1 份：行还在，进度徽标 1/2，份数区无下拉箭头、无独立入口（A4：剩余=1 点份数区等同点行）
    const rowAfter = card.locator('.wk-row', { hasText: DISH.kungpao.DishName });
    await expect(rowAfter).toHaveCount(1);
    await expect(rowAfter.locator('.wk-qprog')).toHaveText('1/2');
    await expect(rowAfter.locator('.wk-qprog')).toHaveClass(/\bpart\b/);
    await expect(rowAfter.locator('.wk-qty')).toContainText('1');
    await expect(rowAfter.locator('.wk-qchev')).toHaveCount(0);
    await expect(rowAfter.locator('.wk-qty[data-act="tqty"]')).toHaveCount(0);

    // 再点份数区 → 等同点行（不开键盘）→ 划完剩 1 份
    refreshed = waitActiveItems(page);
    await rowAfter.locator('.wk-qty').click();
    await refreshed;
    expect(calls).toHaveLength(2);
    expect(calls[1].Qty).toBe(1);
    await expect(page.locator('#kdsPartModal')).toHaveCount(0);
    await expect(rowAfter).toHaveCount(0);
  });

  test('C3 点份数区只开弹窗不划单；取消后行原样保留（不 POST）', async ({ page, request }) => {
    await makeOrder(request, 'p903', [
      { ItemCode: DISH.kungpao.ItemCode, DishName: DISH.kungpao.DishName, Qty: 2 },
    ]);
    const calls = trackBumps(page);
    await openTable(page, 'p903');

    const card = tableCard(page, 'p903');
    const row = card.locator('.wk-row', { hasText: DISH.kungpao.DishName });
    await row.locator('.wk-qty').click();

    const modal = page.locator('#kdsPartModal');
    await expect(modal).toBeVisible();
    await page.waitForTimeout(250);
    expect(calls, '打开弹窗本身不得触发划 1 份').toHaveLength(0);

    await modal.locator('.kds-ops-x').click();
    await expect(modal).toHaveCount(0);
    expect(calls).toHaveLength(0);
    await expect(row).toHaveCount(1);
    await expect(row.locator('.wk-qprog'), '未开始不显示 ×N（进度徽标只在部分完成后出现）').toHaveCount(0);
  });

  test('C4 单份行：无下拉箭头、无份数区入口；点行即划完（Qty=1）', async ({ page, request }) => {
    await makeOrder(request, 'p904', [
      { ItemCode: DISH.cauliflower.ItemCode, DishName: DISH.cauliflower.DishName, Qty: 1 },
    ]);
    const calls = trackBumps(page);
    await openTable(page, 'p904');

    const card = tableCard(page, 'p904');
    const row = card.locator('.wk-row', { hasText: DISH.cauliflower.DishName });
    await expect(row).toHaveCount(1);
    await expect(row.locator('.wk-qchev')).toHaveCount(0);
    await expect(row.locator('.wk-qty[data-act="tqty"]')).toHaveCount(0);
    await expect(row.locator('.wk-qprog')).toHaveCount(0);

    const refreshed = waitActiveItems(page);
    await row.locator('.wk-nm').click();
    await refreshed;
    expect(calls).toHaveLength(1);
    expect(calls[0].Qty).toBe(1);
    await expect(row).toHaveCount(0);
  });

  test('C5 称重行（ByWeight，1.3 / 步长 0.1）：无下拉箭头；点行 → 一次 POST Qty=1.3 成功、行消失', async ({
    page,
    request,
  }) => {
    await makeOrder(request, 'p905', [
      { ItemCode: WEIGH_DISH.ItemCode, DishName: WEIGH_DISH.DishName, Qty: 1.3 },
    ]);
    const calls = trackBumps(page);
    await openTable(page, 'p905');

    const card = tableCard(page, 'p905');
    const row = card.locator('.wk-row', { hasText: WEIGH_DISH.DishName });
    await expect(row).toHaveCount(1);
    await expect(row.locator('.wk-qty')).toContainText('1.3');
    await expect(row.locator('.wk-qty')).toContainText('千克');
    await expect(row.locator('.wk-qchev')).toHaveCount(0);
    await expect(row.locator('.wk-qty[data-act="tqty"]')).toHaveCount(0);
    await expect(row.locator('.wk-qprog')).toHaveCount(0);

    const bumpResponse = page.waitForResponse((res) => res.request().method() === 'POST' && res.url().includes('/Bump'));
    const refreshed = waitActiveItems(page);
    await row.locator('.wk-nm').click();

    const bumpReq = await bumpResponse;
    expect((await bumpReq.json()).ErrorCode).toBe('OK');
    await refreshed;

    expect(calls).toHaveLength(1);
    expect(calls[0].Qty).toBe(1.3);
    await expect(row).toHaveCount(0);
  });

  test('C5b 称重行点份数区不弹键盘（等同点行 = 整行划完）', async ({ page, request }) => {
    await makeOrder(request, 'p906', [
      { ItemCode: WEIGH_DISH_2.ItemCode, DishName: WEIGH_DISH_2.DishName, Qty: 1.3 },
    ]);
    const calls = trackBumps(page);
    await openTable(page, 'p906');

    const card = tableCard(page, 'p906');
    const row = card.locator('.wk-row', { hasText: WEIGH_DISH_2.DishName });
    await expect(row.locator('.wk-qchev')).toHaveCount(0);
    await expect(row.locator('.wk-qty[data-act="tqty"]')).toHaveCount(0);

    const refreshed = waitActiveItems(page);
    await row.locator('.wk-qty').click();
    await expect(page.locator('#kdsPartModal')).toHaveCount(0);
    await refreshed;

    expect(calls).toHaveLength(1);
    expect(calls[0].Qty).toBe(1.3);
    await expect(row).toHaveCount(0);
  });

  test('C7 称重 1.332 / 步长 0.1：客户端发整行 Qty=1.332（不再 WEIGHED_ITEM_NOT_SPLITTABLE），服务端 ⑦ 步长校验 QTY_STEP_MISMATCH（既有口径）', async ({
    page,
    request,
  }) => {
    await makeOrder(request, 'p907', [
      { ItemCode: WEIGH_DISH.ItemCode, DishName: WEIGH_DISH.DishName, Qty: 1.332 },
    ]);
    const calls = trackBumps(page);
    await openTable(page, 'p907');

    const card = tableCard(page, 'p907');
    const row = card.locator('.wk-row', { hasText: WEIGH_DISH.DishName });
    await expect(row).toHaveCount(1);
    await expect(row.locator('.wk-qty')).toContainText('1.332');

    const bumpResponse = page.waitForResponse((res) => res.request().method() === 'POST' && res.url().includes('/Bump'));
    await row.locator('.wk-nm').click();
    const bumpReq = await bumpResponse;
    const body = (await bumpReq.json()) as { ErrorCode?: string };

    // 客户端已按整行 RemainingQty 发：不再是 Qty=1（WEIGHED_ITEM_NOT_SPLITTABLE 已消除）
    expect(calls).toHaveLength(1);
    expect(calls[0].Qty).toBe(1.332);
    // 既有后端口径：BumpPolicy 第 ⑦ 步先于第 ⑨ 步，1.332 不是步长 0.1 的倍数 → QTY_STEP_MISMATCH
    expect(body.ErrorCode).toBe('QTY_STEP_MISMATCH');
    await expect(page.locator('.wk-toast')).toContainText('划单失败：QTY_STEP_MISMATCH');
    await expect(page.locator('.wk-toast')).not.toContainText('WEIGHED_ITEM_NOT_SPLITTABLE');
    await expect(row).toHaveCount(1);
  });

  test('C6 回归：右栏勾 1 行 → 部分划照旧可用（默认预填剩余）；卡尾【划菜】整桌划照旧', async ({
    page,
    request,
  }) => {
    await makeOrder(request, 'p908', [
      { ItemCode: DISH.kungpao.ItemCode, DishName: DISH.kungpao.DishName, Qty: 2 },
      { ItemCode: DISH.cauliflower.ItemCode, DishName: DISH.cauliflower.DishName, Qty: 1 },
    ]);
    const kungpaoId = await findDetailId(request, 'p908', DISH.kungpao.DishName);
    const calls = trackBumps(page);
    await openBoard(page, '待切配');
    await setSearch(page, 'p908');
    await selectTable(page, 'p908');

    // 右栏勾 1 行 → 「部分划」可点
    const detailRow = page.locator(`.wk-detail .wk-drow[data-v="${kungpaoId}"]`);
    await detailRow.locator('.nm').click();
    const tpart = page.locator('.wk-detail-ft button[data-act="tpart"]');
    await expect(tpart).toBeEnabled();
    await tpart.click();

    const modal = page.locator('#kdsPartModal');
    await expect(modal).toBeVisible();
    await expect(modal.locator('#kdsPartDisp')).toHaveText('2');

    const refreshed = waitActiveItems(page);
    await modal.locator('#kdsPartOk').click();
    await refreshed;
    expect(calls).toHaveLength(1);
    expect(calls[0]).toMatchObject({ DetailId: kungpaoId, Qty: 2 });
    await expect(modal).toHaveCount(0);

    // 卡尾【划菜】= 整桌划：把剩下的 1 道（干锅花菜 1 份）一次划完
    const card = tableCard(page, 'p908');
    await expect(card.locator('.wk-row', { hasText: DISH.kungpao.DishName })).toHaveCount(0);
    await expect(card.locator('.wk-row', { hasText: DISH.cauliflower.DishName })).toHaveCount(1);
    const refreshed2 = waitActiveItems(page);
    await card.locator('.wk-bump[data-act="whole"]').click();
    await refreshed2;
    expect(calls).toHaveLength(2);
    expect(calls[1].Qty).toBe(1);
    await expect(card.locator('.wk-row')).toHaveCount(0);
  });
});
