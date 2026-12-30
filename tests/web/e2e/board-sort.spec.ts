import type { APIRequestContext, Page } from '@playwright/test';
import { test, expect } from './helpers/fixtures';
import { cancelOrderOnPos, dbNow, dbRun, reloadBoardProjection } from './helpers/admin';
import { DISH, TERMINAL_ID } from './helpers/ids';
import { createOrder, openBoard, setSearch, syncTable } from './helpers/pos';

/**
 * 排序补齐（t_cf8d030f，PRD 04 §3.1.1 / §3.2.3）。
 *
 * 桌台卡默认排序：跨日卡置顶 → TableSortOrder（DiningTable.SortOrder）升序（null 最后）→ 桌号字符串兜底；
 * 「按等待时长」模式：跨日置顶 → 卡最长等待秒数倒序 → TableSortOrder 升序兜底；
 * 切换写回 TerminalConfig.TableView_SortMode（PUT /api/Terminal/{id}/SortMode）→ 刷新后仍保持；
 * 菜品合并卡：跨日置顶 → 组内最小 TableSortOrder 升序 → 最长等待降序；右栏明细切换仍正常。
 *
 * 用例桌台用 DiningTable.Sync 自建（p95x / p95m / p95a / p95z），不动种子 ka001–ka006 / 其他 spec 的 p93x / p94x。
 * 桌号字符顺序（p95a < p95m < p95x < p95z）故意与排序号（p95x=1 < p95m=3 < p95a=5 < p95z=50）相反。
 */

const T = { x: 'p95x', m: 'p95m', a: 'p95a', z: 'p95z' } as const;
const SORT_ORDER: Record<string, number> = { [T.x]: 1, [T.m]: 3, [T.a]: 5, [T.z]: 50 };
/** 多页/全屏隔离：搜索词只圈定本 spec 的 4 张桌（别的 spec 残留单不匹配）。 */
const SEARCH = 'p95';

const PREP_URL = `/app.html?stage=${encodeURIComponent('待切配')}`;

const createdOrders: string[] = [];

test.afterEach(async ({ request }) => {
  while (createdOrders.length > 0) {
    const posOrderNo = createdOrders.pop()!;
    await cancelOrderOnPos(request, posOrderNo);
  }
  // 排序模式是屏级配置（共享同一终端）：用完恢复默认 TableOrder，避免污染后续 spec
  await putSortMode(request, 'TableOrder');
});

async function putSortMode(request: APIRequestContext, mode: 'TableOrder' | 'WaitDuration'): Promise<void> {
  const res = await request.put(`/api/Terminal/${TERMINAL_ID}/SortMode`, {
    data: { TableView_SortMode: mode },
  });
  expect(res.status(), `PUT SortMode 失败：${await res.text()}`).toBe(200);
}

async function getConfig(request: APIRequestContext): Promise<{ TableView_SortMode?: string }> {
  const res = await request.get(`/api/Terminal/${TERMINAL_ID}/Config`);
  expect(res.status()).toBe(200);
  return (await res.json()) as { TableView_SortMode?: string };
}

/** 把某行等待时长拨到 N 分钟前（WaitSeconds = now − (LastFireAt ?? ProducedAt)，见 DisplayQueryService.ToDto）。 */
function backdateWaitMinutes(detailId: string, minutesAgo: number): void {
  const t = new Date(Date.now() - minutesAgo * 60 * 1000);
  dbRun('UPDATE OrderDetail SET ProducedAt = ?, LastFireAt = NULL WHERE DetailId = ?', [
    dbNow(t),
    detailId.toUpperCase(),
  ]);
}

/** 桌台卡当前顺序（卡片 data-v = 桌号）。 */
async function tableCardOrder(page: Page): Promise<string[]> {
  return page.locator('#cards .wk-card.v2card').evaluateAll((els) =>
    els.map((e) => e.getAttribute('data-v') || ''),
  );
}

/** 菜品合并卡当前顺序（卡片 aria-label = 菜名）。 */
async function mergeCardOrder(page: Page): Promise<string[]> {
  return page.locator('#cards .wk-card.mcard').evaluateAll((els) =>
    els.map((e) => e.getAttribute('aria-label') || ''),
  );
}

test.describe('作业屏排序补齐（t_cf8d030f）', () => {
  test.beforeAll(async ({ request }) => {
    for (const code of Object.keys(SORT_ORDER)) {
      await syncTable(request, code, '一楼大厅', SORT_ORDER[code]);
    }
  });

  test('S1 桌台卡：默认按 TableSortOrder 升序 + 跨日置顶；切「按等待时长」→ 最久置顶；写回配置且刷新保持', async ({
    page,
    request,
  }) => {
    // 建单顺序故意按字符序（a → m → x → z），与排序号（x=1, m=3, a=5, z=50）相反
    const oa = await createOrder(request, T.a, [{ ItemCode: DISH.cauliflower.ItemCode, DishName: DISH.cauliflower.DishName, Qty: 1 }]);
    createdOrders.push(oa.posOrderNo);
    const om = await createOrder(request, T.m, [{ ItemCode: DISH.cauliflower.ItemCode, DishName: DISH.cauliflower.DishName, Qty: 1 }]);
    createdOrders.push(om.posOrderNo);
    const ox = await createOrder(request, T.x, [{ ItemCode: DISH.cauliflower.ItemCode, DishName: DISH.cauliflower.DishName, Qty: 1 }]);
    createdOrders.push(ox.posOrderNo);
    const oz = await createOrder(request, T.z, [{ ItemCode: DISH.kungpao.ItemCode, DishName: DISH.kungpao.DishName, Qty: 1 }]);
    createdOrders.push(oz.posOrderNo);

    // 等待时长：a = 40 分钟 > x = 25 分钟 > m = 5 分钟；z 为跨日桌（2 天）
    backdateWaitMinutes(oa.detailIds[0], 40);
    backdateWaitMinutes(ox.detailIds[0], 25);
    backdateWaitMinutes(om.detailIds[0], 5);
    dbRun('UPDATE OrderDetail SET IsCrossDay = 1, CrossDayDays = 2 WHERE DetailId = ?', [oz.detailIds[0].toUpperCase()]);
    await reloadBoardProjection(request);

    // 接口契约：DetailRowDto 带 TableSortOrder（堂食来自 DiningTable.SortOrder）
    const apiRes = await request.get(`/api/Terminal/${TERMINAL_ID}/ActiveItems`);
    const apiBody = (await apiRes.json()) as {
      ErrorCode: string;
      Details: Array<{ TableNo?: string; TableSortOrder?: number | null }>;
    };
    expect(apiBody.ErrorCode).toBe('OK');
    for (const code of [T.x, T.m, T.a, T.z]) {
      const row = apiBody.Details.find((d) => d.TableNo === code);
      expect(row, `ActiveItems 应有 ${code} 的行`).toBeTruthy();
      expect(row!.TableSortOrder, `${code} 的 TableSortOrder 应等于 DiningTable.SortOrder`).toBe(SORT_ORDER[code]);
    }

    await openBoard(page, PREP_URL);
    await setSearch(page, SEARCH);

    // 默认（TableOrder）：跨日 z 置顶 → x(1) → m(3) → a(5)
    await expect.poll(async () => (await tableCardOrder(page)).join(','), {
      message: '默认应按跨日置顶 → TableSortOrder 升序（1→3→5）',
    }).toBe([T.z, T.x, T.m, T.a].join(','));
    // 顶栏存在排序切换，默认「按桌台号」选中
    const waitBtn = page.locator('.wk-tsort [data-act="tsort"][data-v="wait"]');
    const tableBtn = page.locator('.wk-tsort [data-act="tsort"][data-v="table"]');
    await expect(waitBtn).toHaveAttribute('aria-pressed', 'false');
    await expect(tableBtn).toHaveAttribute('aria-pressed', 'true');

    // 切「按等待时长」：跨日 z 仍置顶 → a(40 分) → x(25 分) → m(5 分)
    await waitBtn.click();
    await expect(waitBtn).toHaveAttribute('aria-pressed', 'true');
    await expect.poll(async () => (await tableCardOrder(page)).join(','), {
      message: '按等待时长：跨日置顶 → 等待最久 a 在前 → x → m',
    }).toBe([T.z, T.a, T.x, T.m].join(','));

    // 写回 TerminalConfig.TableView_SortMode
    await expect.poll(async () => (await getConfig(request)).TableView_SortMode).toBe('WaitDuration');

    // 刷新（重开页面）后仍按等待时长记忆
    await page.reload();
    await expect(page.locator('.kds-boot')).toHaveCount(0, { timeout: 30_000 });
    await setSearch(page, SEARCH);
    await expect.poll(async () => (await tableCardOrder(page)).join(','), {
      message: '刷新后应按 TableView_SortMode=WaitDuration 保持等待时长排序',
    }).toBe([T.z, T.a, T.x, T.m].join(','));
    await expect(page.locator('.wk-tsort [data-act="tsort"][data-v="wait"]')).toHaveAttribute('aria-pressed', 'true');

    // 切回「按桌台号」：恢复排序号顺序并写回 TableOrder
    await page.locator('.wk-tsort [data-act="tsort"][data-v="table"]').click();
    await expect.poll(async () => (await tableCardOrder(page)).join(','), {
      message: '切回按桌台号应恢复 TableSortOrder 升序',
    }).toBe([T.z, T.x, T.m, T.a].join(','));
    await expect.poll(async () => (await getConfig(request)).TableView_SortMode).toBe('TableOrder');
  });

  test('S2 菜品合并卡：按组内最小 TableSortOrder（不是数组下标）排；右栏明细切换仍正常', async ({
    page,
    request,
  }) => {
    // 先建 干锅花菜（p95m，排序号 3），再建 宫保鸡丁（p95a=5 与 p95x=1 两桌）
    // → 宫保鸡丁组内最小排序号 1，干锅花菜 3；按首现下标排会反成「干锅花菜在前」
    const om = await createOrder(request, T.m, [
      { ItemCode: DISH.cauliflower.ItemCode, DishName: DISH.cauliflower.DishName, Qty: 1 },
    ]);
    createdOrders.push(om.posOrderNo);
    const oa = await createOrder(request, T.a, [
      { ItemCode: DISH.kungpao.ItemCode, DishName: DISH.kungpao.DishName, Qty: 1 },
    ]);
    createdOrders.push(oa.posOrderNo);
    const ox = await createOrder(request, T.x, [
      { ItemCode: DISH.kungpao.ItemCode, DishName: DISH.kungpao.DishName, Qty: 1 },
    ]);
    createdOrders.push(ox.posOrderNo);

    // 等待时长：a(宫保鸡丁) 40 分钟 > x(宫保鸡丁) 5 分钟 > m(干锅花菜) 1 分钟
    backdateWaitMinutes(oa.detailIds[0], 40);
    backdateWaitMinutes(ox.detailIds[0], 5);
    backdateWaitMinutes(om.detailIds[0], 1);
    await reloadBoardProjection(request);

    await openBoard(page, PREP_URL);
    await page.locator('[data-act="view"][data-v="merge"]').click();
    await setSearch(page, SEARCH);

    // 合并卡：宫保鸡丁（min 1）在 干锅花菜（min 3）之前
    const kungpao = DISH.kungpao.DishName;
    const cauliflower = DISH.cauliflower.DishName;
    await expect.poll(async () => (await mergeCardOrder(page)).join(','), {
      message: '合并卡应按组内最小 TableSortOrder 升序（宫保鸡丁 min=1 → 干锅花菜 min=3）',
    }).toBe([kungpao, cauliflower].join(','));

    // 选中宫保鸡丁卡 → 右栏逐桌明细：默认按桌台排序号（x=1 在前，a=5 在后）
    await page.locator(`#cards .wk-card.mcard[aria-label="${kungpao}"]`).click();
    const rows = page.locator('.wk-detail .mrd-row .mrd-tb');
    await expect(rows).toHaveCount(2);
    await expect.poll(async () => (await rows.allInnerTexts()).join(','), {
      message: '右栏默认「按桌台号」：p95x（排序号 1）应在 p95a（排序号 5）之前',
    }).toBe([T.x, T.a].join(','));

    // 切「按等待时长」：等待最久 a(40 分) 置顶，x(5 分) 在后
    await page.locator('.wk-detail [data-act="msort"][data-v="wait"]').click();
    await expect.poll(async () => (await rows.allInnerTexts()).join(','), {
      message: '右栏切「按等待时长」：p95a（等待最久）应置顶',
    }).toBe([T.a, T.x].join(','));

    // 切回「按桌台号」仍正常恢复
    await page.locator('.wk-detail [data-act="msort"][data-v="table"]').click();
    await expect.poll(async () => (await rows.allInnerTexts()).join(','), {
      message: '右栏切回「按桌台号」应恢复 p95x 在前',
    }).toBe([T.x, T.a].join(','));
  });
});
