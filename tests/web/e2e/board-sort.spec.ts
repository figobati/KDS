import { randomUUID } from 'node:crypto';
import type { APIRequestContext, Page } from '@playwright/test';
import { test, expect } from './helpers/fixtures';
import { cancelOrderOnPos, dbNow, dbRun, reloadBoardProjection } from './helpers/admin';
import { DISH, STORE_ID, TERMINAL_ID } from './helpers/ids';
import { createOrder, isoWithOffset, openBoard, setSearch, syncTable } from './helpers/pos';
import { HOST_BASE_URL } from '../support/env';

/**
 * 排序方式可配置 · 屏端（t_435a3df0，docs/Design/sort-modes.md §6.1 / §6.5 / §7）。
 *
 * 顶栏排序控件从两颗按钮改成原生 <select class="wk-sort-sel" data-sel="tsort">：
 *   - 桌台视图 5 项（TableOrder / TableCode / TableName / Area / WaitDuration），菜品（合并）视图 6 项（+DishName）；
 *   - 排序值域与归一在屏端（表级 5 值 / 菜品 6 值），记忆在 TerminalConfig 两列：
 *     TableView_SortMode（桌台卡顺序）与 ItemView_SortMode（合并卡顺序 + 右栏明细）；
 *   - 写回走 PUT /api/Terminal/{id}/SortMode（只带变更那一列）；写失败回滚到最后确认值 + toast「保存失败：…」；
 *   - 右栏不再有自己的排序按钮（.mrd-sort / data-act="msort" 已删），跟随 ItemView_SortMode（表级投影，DishName 回落 TableOrder）；
 *   - 层级永远先于层内键：跨日层 > 堂食层 > 外卖/无桌台层。
 *
 * 用例桌台用 DiningTable.Sync 自建，不动种子 ka001–ka006 / 别的 spec 的 p93x / p94x：
 *   p95a/p95m/p95x/p95z —— 排序号 5/3/1/50（与字符序 a<m<x<z 相反），桌台名 A-桌/B-桌/M-桌/C-桌；
 *   q95a2/q95a10/q95k2/q95k10 —— 自然序用例（字典序会把 …10 排到 …2 前面，自然序相反）；
 *   p95q —— 重桌用例（同 TableCode 两张卡：p95q / p95q#2）。
 * 纯比较器边界（外卖层、跨日外卖、锚桌、空区域、拼音序等）见 board-sort-comparator.spec.ts。
 */

const T = { x: 'p95x', m: 'p95m', a: 'p95a', z: 'p95z' } as const;
const SORT_ORDER: Record<string, number> = { [T.x]: 1, [T.m]: 3, [T.a]: 5, [T.z]: 50 };
/** 桌台展示名（DiningTable.TableName）：A-桌 → B-桌 → C-桌 → M-桌（与排序号、桌台号顺序都不同）。 */
const TABLE_NAME: Record<string, string> = { [T.x]: 'M-桌', [T.m]: 'B-桌', [T.a]: 'A-桌', [T.z]: 'C-桌' };
/** 自然序用例桌台（字典序：q95a10 < q95a2、q95k10 < q95k2；自然序相反）。 */
const N = { a2: 'q95a2', a10: 'q95a10', k2: 'q95k2', k10: 'q95k10' } as const;
const NAT_SORT_ORDER: Record<string, number> = { [N.a2]: 3, [N.a10]: 2, [N.k2]: 4, [N.k10]: 1 };
/** 重桌用例桌台（同 TableCode 两张卡 = 两单拼桌）。 */
const Q = 'p95q';

/** 多屏隔离：搜索词只圈定本 spec 的桌（别的 spec 残留单不匹配）。 */
const SEARCH = 'p95';
const NAT_SEARCH = 'q95';

const PREP_URL = `/app.html?stage=${encodeURIComponent('待切配')}`;

const OPTIONS: ReadonlyArray<{ value: string; label: string }> = [
  { value: 'TableOrder', label: '按桌台排序号' },
  { value: 'TableCode', label: '按桌台号' },
  { value: 'TableName', label: '按桌台名' },
  { value: 'Area', label: '按区域' },
  { value: 'WaitDuration', label: '按等待时长' },
];
const MERGE_OPTIONS = [...OPTIONS, { value: 'DishName', label: '按菜品名' }];

const createdOrders: string[] = [];
let sharedSeq = 0;
/** 重桌用例桌台的 TableId（beforeAll 里 syncTable 的返回值，拼桌第二单要挂在同一张桌台上）。 */
let qTableId = '';

test.afterEach(async ({ request }) => {
  while (createdOrders.length > 0) {
    const posOrderNo = createdOrders.pop()!;
    await cancelOrderOnPos(request, posOrderNo);
  }
  // 排序方式是屏级配置（共享同一终端）：一次 PUT 还原两列（防污染后续 spec）
  await putSortMode(request, { TableView_SortMode: 'TableOrder', ItemView_SortMode: 'TableOrder' });
});

/** 一次 PUT 写一列或两列（另一列不带 = 不动）。 */
async function putSortMode(
  request: APIRequestContext,
  body: { TableView_SortMode?: string; ItemView_SortMode?: string },
): Promise<void> {
  const res = await request.put(`/api/Terminal/${TERMINAL_ID}/SortMode`, { data: body });
  expect(res.status(), `PUT SortMode 失败：${await res.text()}`).toBe(200);
}

interface TerminalConfig {
  TableView_SortMode?: string;
  ItemView_SortMode?: string;
}

async function getConfig(request: APIRequestContext): Promise<TerminalConfig> {
  const res = await request.get(`/api/Terminal/${TERMINAL_ID}/Config`);
  expect(res.status()).toBe(200);
  return (await res.json()) as TerminalConfig;
}

/** 把某行等待时长拨到 N 分钟前（WaitSeconds = now − (LastFireAt ?? ProducedAt)，见 DisplayQueryService.ToDto）。 */
function backdateWaitMinutes(detailId: string, minutesAgo: number): void {
  const t = new Date(Date.now() - minutesAgo * 60 * 1000);
  dbRun('UPDATE OrderDetail SET ProducedAt = ?, LastFireAt = NULL WHERE DetailId = ?', [
    dbNow(t),
    detailId.toUpperCase(),
  ]);
}

/** 在已 sync 的桌台上再造一单（IsSharedTable=true 拼桌）—— 重桌用例（同 TableCode 两张卡）。 */
async function createSharedOrder(
  request: APIRequestContext,
  tableId: string,
  tableCode: string,
  line: { ItemCode: string; DishName: string; Qty: number },
): Promise<{ posOrderNo: string; detailIds: string[] }> {
  const posOrderNo = `WEB-${tableCode}-SHARED-${Date.now()}-${++sharedSeq}`;
  const now = isoWithOffset();
  const event = {
    EventId: randomUUID(),
    EventType: 'Order.Create',
    PosSource: 'SelfPos01',
    StoreId: STORE_ID,
    Timestamp: now,
    ProtocolVersion: '1.0',
    Payload: {
      PosOrderNo: posOrderNo,
      OrderType: 'DineIn',
      GuestCount: 2,
      OrderCreateTime: now,
      IsSharedTable: true,
      Tables: [{ TableId: tableId, TableCode: tableCode, SortOrder: 1, AreaName: '一楼大厅' }],
      Lines: [{ LineNo: 1, ItemCode: line.ItemCode, DishName: line.DishName, Qty: line.Qty }],
    },
  };
  const res = await request.post(`${HOST_BASE_URL}/api/Pos/Events`, { data: event });
  const body = (await res.json()) as { ErrorCode?: string; ErrorMessage?: string; DetailIds?: string[] };
  expect(res.status(), `Order.Create(拼桌) 失败：${JSON.stringify(body)}`).toBe(200);
  expect(body.ErrorCode, `Order.Create(拼桌) 失败：${JSON.stringify(body)}`).toBe('OK');
  return { posOrderNo, detailIds: body.DetailIds ?? [] };
}

/** 桌台卡当前顺序（卡片 data-v = 显示桌号）。 */
async function tableCardOrder(page: Page): Promise<string[]> {
  return page.locator('#cards .wk-card.v2card').evaluateAll((els) =>
    els.map((e) => e.getAttribute('data-v') || ''),
  );
}

/** 桌台卡当前顺序（带卡面文本：重桌两卡 data-v 只差 #2 后缀，要按内容认单）。 */
async function tableCardsWithText(page: Page): Promise<Array<{ v: string; txt: string }>> {
  return page.locator('#cards .wk-card.v2card').evaluateAll((els) =>
    els.map((e) => ({ v: e.getAttribute('data-v') || '', txt: e.textContent || '' })),
  );
}

/** 菜品合并卡当前顺序（卡片 aria-label = 菜名）。 */
async function mergeCardOrder(page: Page): Promise<string[]> {
  return page.locator('#cards .wk-card.mcard').evaluateAll((els) =>
    els.map((e) => e.getAttribute('aria-label') || ''),
  );
}

/** 顶栏排序下拉的选项（value + 文本，按 DOM 顺序）。 */
async function selectOptions(page: Page): Promise<Array<{ value: string; text: string }>> {
  return page.locator('.wk-tsort select option').evaluateAll((els) =>
    els.map((e) => ({
      value: (e as HTMLOptionElement).value,
      text: (e.textContent || '').trim(),
    })),
  );
}

function order(page: Page, expected: string[], message: string) {
  return expect.poll(async () => (await tableCardOrder(page)).join(','), { message }).toBe(expected.join(','));
}

function assertOptionList(actual: Array<{ value: string; text: string }>, expected: ReadonlyArray<{ value: string; label: string }>, message: string): void {
  expect(actual.map((o) => o.value), `${message}（value 顺序）`).toEqual(expected.map((o) => o.value));
  expect(actual.map((o) => o.text), `${message}（选项文案）`).toEqual(expected.map((o) => o.label));
}

test.describe('作业屏排序方式可配置（t_435a3df0）', () => {
  test.beforeAll(async ({ request }) => {
    for (const code of Object.keys(SORT_ORDER)) {
      await syncTable(request, code, '一楼大厅', SORT_ORDER[code], TABLE_NAME[code]);
    }
    for (const code of Object.keys(NAT_SORT_ORDER)) {
      await syncTable(request, code, '一楼大厅', NAT_SORT_ORDER[code]);
    }
    await syncTable(request, Q, '一楼大厅', 7, '重桌测试').then((id) => {
      qTableId = id;
    });
  });
  test('S1 桌台卡：默认 TableOrder + 跨日置顶；顶栏下拉切 WaitDuration / TableCode，写回 TableView_SortMode 且刷新保持', async ({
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

    // 接口契约：DetailRowDto 带排序所需的 TableNo / TableName（已解析展示名，非 JSON 原文）/ AreaName / TableSortOrder
    const apiRes = await request.get(`/api/Terminal/${TERMINAL_ID}/ActiveItems`);
    const apiBody = (await apiRes.json()) as {
      ErrorCode: string;
      Details: Array<{ TableNo?: string; TableName?: string; AreaName?: string; TableSortOrder?: number | null }>;
    };
    expect(apiBody.ErrorCode).toBe('OK');
    for (const code of [T.x, T.m, T.a, T.z]) {
      const row = apiBody.Details.find((d) => d.TableNo === code);
      expect(row, `ActiveItems 应有 ${code} 的行`).toBeTruthy();
      expect(row!.TableSortOrder, `${code} 的 TableSortOrder 应等于 DiningTable.SortOrder`).toBe(SORT_ORDER[code]);
      expect(row!.TableName, `${code} 的 TableName 应为已解析展示名（不是 {"zh-CN":…} 原文）`).toBe(TABLE_NAME[code]);
      expect(row!.AreaName, `${code} 的 AreaName 应为一楼大厅`).toBe('一楼大厅');
    }
    expect((await getConfig(request)).TableView_SortMode).toBe('TableOrder');

    await openBoard(page, PREP_URL);
    await setSearch(page, SEARCH);

    // 默认（TableOrder）：跨日 z 置顶 → x(1) → m(3) → a(5)
    await order(page, [T.z, T.x, T.m, T.a], '默认应按跨日置顶 → TableSortOrder 升序（1→3→5）');

    // 顶栏是原生下拉（旧两颗按钮已删，也没有升降序开关）；桌台视图 5 项、顺序固定、文案为中文原文
    const sel = page.locator('.wk-tsort select');
    await expect(sel).toHaveCount(1);
    await expect(page.locator('.wk-tsort button')).toHaveCount(0);
    await expect(sel).toHaveAttribute('aria-label', '排序');
    await expect(sel).toHaveValue('TableOrder');
    assertOptionList(await selectOptions(page), OPTIONS, '桌台视图选项应为表级 5 值（无 DishName）');

    // 切「按等待时长」：跨日 z 仍置顶 → a(40 分) → x(25 分) → m(5 分)
    await sel.selectOption('WaitDuration');
    await expect(sel).toHaveValue('WaitDuration');
    await order(page, [T.z, T.a, T.x, T.m], '按等待时长：跨日置顶 → 等待最久 a 在前 → x → m');

    // 写回 TerminalConfig.TableView_SortMode（只改这一列，ItemView 不动）
    await expect.poll(async () => (await getConfig(request)).TableView_SortMode).toBe('WaitDuration');
    expect((await getConfig(request)).ItemView_SortMode, '桌台视图切换不得改 ItemView_SortMode').toBe('TableOrder');

    // 刷新（重开页面）后仍按等待时长记忆（/Config → S.tsort → 下拉选中项 + 卡顺序）
    await page.reload();
    await expect(page.locator('.kds-boot')).toHaveCount(0, { timeout: 30_000 });
    await setSearch(page, SEARCH);
    await expect(page.locator('.wk-tsort select')).toHaveValue('WaitDuration');
    await order(page, [T.z, T.a, T.x, T.m], '刷新后应按 TableView_SortMode=WaitDuration 保持等待时长排序');

    // 切「按桌台号」（TableCode = 自然序）：跨日 z 置顶 → p95a < p95m < p95x
    await page.locator('.wk-tsort select').selectOption('TableCode');
    await expect(page.locator('.wk-tsort select')).toHaveValue('TableCode');
    await order(page, [T.z, T.a, T.m, T.x], 'TableCode 应按桌台号自然序（与排序号顺序相反）');
    await expect.poll(async () => (await getConfig(request)).TableView_SortMode).toBe('TableCode');

    // 切回「按桌台排序号」：恢复 TableSortOrder 顺序并写回 TableOrder
    await page.locator('.wk-tsort select').selectOption('TableOrder');
    await order(page, [T.z, T.x, T.m, T.a], '切回按桌台排序号应恢复 TableSortOrder 升序');
    await expect.poll(async () => (await getConfig(request)).TableView_SortMode).toBe('TableOrder');
  });

  test('S2 桌台卡：按桌台名（TableName）/ 按区域（Area）—— 同名按桌台号兜底、同区域按桌台号兜底', async ({ page, request }) => {
    for (const code of [T.a, T.m, T.x, T.z]) {
      const o = await createOrder(request, code, [
        { ItemCode: DISH.cauliflower.ItemCode, DishName: DISH.cauliflower.DishName, Qty: 1 },
      ]);
      createdOrders.push(o.posOrderNo);
    }

    await openBoard(page, PREP_URL);
    await setSearch(page, SEARCH);
    const sel = page.locator('.wk-tsort select');
    await order(page, [T.x, T.m, T.a, T.z], '默认 TableOrder：排序号 1→3→5→50');

    // 按桌台名：A-桌(a) → B-桌(m) → C-桌(z) → M-桌(x)（与排序号 / 桌台号顺序都不同）
    await sel.selectOption('TableName');
    await expect(sel).toHaveValue('TableName');
    await expect.poll(async () => (await tableCardOrder(page)).join(','), {
      message: '按桌台名：A-桌 < B-桌 < C-桌 < M-桌',
    }).toBe([T.a, T.m, T.z, T.x].join(','));
    await expect.poll(async () => (await getConfig(request)).TableView_SortMode).toBe('TableName');

    // 按区域：本屏（SCR-ALL-01）只看一楼大厅，区域名的第 ② 键退化为桌台号自然序 a < m < x < z
    await sel.selectOption('Area');
    await expect(sel).toHaveValue('Area');
    await expect.poll(async () => (await tableCardOrder(page)).join(','), {
      message: '按区域：同区域 → cmpNatural(tableNo) 兜底 a < m < x < z',
    }).toBe([T.a, T.m, T.x, T.z].join(','));
    await expect.poll(async () => (await getConfig(request)).TableView_SortMode).toBe('Area');

    await sel.selectOption('TableOrder');
    await order(page, [T.x, T.m, T.a, T.z], '切回 TableOrder 应恢复排序号顺序');
  });

  test('S3 菜品合并卡：锚桌法（TableOrder/TableName 锚桌不同）+ DishName 拼音 + WaitDuration；右栏跟随顶栏下拉（无 .mrd-sort）', async ({
    page,
    request,
  }) => {
    // 先建 干锅花菜（p95m，排序号 3），再建 宫保鸡丁（p95a=5 与 p95x=1 两桌）
    // 锚桌（TableOrder 行键）：宫保鸡丁取 p95x(1) → 在 干锅花菜（p95m=3）前；
    // 锚桌（TableName 行键）：宫保鸡丁在 p95a('A-桌')/p95x('M-桌') 里取 A-桌 → 在 干锅花菜（p95m='B-桌'）前仍在前，但锚桌换成了 p95a。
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

    const kungpao = DISH.kungpao.DishName;
    const cauliflower = DISH.cauliflower.DishName;

    await openBoard(page, PREP_URL);
    await page.locator('[data-act="view"][data-v="merge"]').click();
    await setSearch(page, SEARCH);

    const sel = page.locator('.wk-tsort select');
    await expect(sel).toHaveCount(1);
    await expect(sel).toHaveValue('TableOrder');
    assertOptionList(await selectOptions(page), MERGE_OPTIONS, '菜品（合并）视图选项应为 6 值（含 DishName）');

    // 默认 TableOrder：宫保鸡丁锚桌 p95x(1) 在 干锅花菜 锚桌 p95m(3) 之前（按首现下标排会反）
    await expect.poll(async () => (await mergeCardOrder(page)).join(','), {
      message: '合并卡默认 TableOrder：宫保鸡丁（锚桌 p95x=1）→ 干锅花菜（锚桌 p95m=3）',
    }).toBe([kungpao, cauliflower].join(','));

    // 右栏不再有自有排序控件（.mrd-sort / data-act="msort" 已删）
    await page.locator(`#cards .wk-card.mcard[aria-label="${kungpao}"]`).click();
    const rows = page.locator('.wk-detail .mrd-row .mrd-tb');
    await expect(rows).toHaveCount(2);
    await expect(page.locator('.wk-detail .mrd-sort')).toHaveCount(0);
    await expect(page.locator('.wk-detail [data-act="msort"]')).toHaveCount(0);
    await expect.poll(async () => (await rows.allInnerTexts()).join(','), {
      message: '右栏默认 TableOrder：p95x（排序号 1）在 p95a（排序号 5）之前',
    }).toBe([T.x, T.a].join(','));

    // DishName（仅合并视图有）：菜名拼音 gan < gong → 干锅花菜在前；右栏按表级投影回落 TableOrder（仍是 p95x, p95a）
    await sel.selectOption('DishName');
    await expect(sel).toHaveValue('DishName');
    await expect.poll(async () => (await mergeCardOrder(page)).join(','), {
      message: 'DishName：干锅花菜（gan）< 宫保鸡丁（gong）',
    }).toBe([cauliflower, kungpao].join(','));
    await expect.poll(async () => (await rows.allInnerTexts()).join(','), {
      message: 'DishName 模式下右栏回落 TableOrder（不是拿菜名比行）',
    }).toBe([T.x, T.a].join(','));
    await expect.poll(async () => (await getConfig(request)).ItemView_SortMode).toBe('DishName');
    expect((await getConfig(request)).TableView_SortMode, '菜品视图切换不得改 TableView_SortMode').toBe('TableOrder');

    // TableName：宫保鸡丁锚桌换成 p95a（A-桌）仍 < 干锅花菜（p95m=B-桌）→ 仍在前；锚桌取的是 TableName 行键最小行
    await sel.selectOption('TableName');
    await expect(sel).toHaveValue('TableName');
    await expect.poll(async () => (await mergeCardOrder(page)).join(','), {
      message: 'TableName：宫保鸡丁锚桌取 p95a(A-桌) → 在 干锅花菜(B-桌) 之前',
    }).toBe([kungpao, cauliflower].join(','));
    // 右栏同步换成 TableName 投影：p95a(A-桌) 在 p95x(M-桌) 之前
    await expect.poll(async () => (await rows.allInnerTexts()).join(','), {
      message: 'TableName 右栏：p95a(A-桌) 在 p95x(M-桌) 之前',
    }).toBe([T.a, T.x].join(','));

    // WaitDuration：最长等待倒序 —— 宫保鸡丁 maxWait 40 分 > 干锅花菜 1 分；右栏 a(40) 置顶
    await sel.selectOption('WaitDuration');
    await expect(sel).toHaveValue('WaitDuration');
    await expect.poll(async () => (await mergeCardOrder(page)).join(','), {
      message: 'WaitDuration：宫保鸡丁（maxWait 40 分）在 干锅花菜（1 分）之前',
    }).toBe([kungpao, cauliflower].join(','));
    await expect.poll(async () => (await rows.allInnerTexts()).join(','), {
      message: 'WaitDuration 右栏：p95a（等待最久）置顶',
    }).toBe([T.a, T.x].join(','));

    // 切回 TableOrder：合并卡与右栏都回到排序号口径
    await sel.selectOption('TableOrder');
    await expect.poll(async () => (await mergeCardOrder(page)).join(','), {
      message: '切回 TableOrder 应恢复锚桌排序号口径',
    }).toBe([kungpao, cauliflower].join(','));
    await expect.poll(async () => (await rows.allInnerTexts()).join(','), {
      message: '右栏切回 TableOrder 应恢复 p95x 在前',
    }).toBe([T.x, T.a].join(','));

    // 两列各自记忆：回桌台视图，下拉回到 S.tsort（没被菜品视图的选择覆盖）
    await page.locator('[data-act="view"][data-v="table"]').click();
    await setSearch(page, SEARCH);
    await expect(page.locator('.wk-tsort select')).toHaveValue('TableOrder');
  });

  test('S4 自然序（TableCode）：q95a2 < q95a10、q95k2 < q95k10（字典序相反）', async ({ page, request }) => {
    for (const code of [N.a2, N.a10, N.k2, N.k10]) {
      const o = await createOrder(request, code, [
        { ItemCode: DISH.cauliflower.ItemCode, DishName: DISH.cauliflower.DishName, Qty: 1 },
      ]);
      createdOrders.push(o.posOrderNo);
    }

    await openBoard(page, PREP_URL);
    await setSearch(page, NAT_SEARCH);
    const sel = page.locator('.wk-tsort select');

    // TableOrder：排序号 1(k10) → 2(a10) → 3(a2) → 4(k2)
    await order(page, [N.k10, N.a10, N.a2, N.k2], 'TableOrder 应按排序号 1→2→3→4');
    await expect(sel).toHaveValue('TableOrder');

    // TableCode：自然序（数字段按数值比）—— a2 < a10、k2 < k10；用 localeCompare/字典序会排出 a10 在 a2 前
    await sel.selectOption('TableCode');
    await order(page, [N.a2, N.a10, N.k2, N.k10], 'TableCode 必须自然序：q95a2 < q95a10 < q95k2 < q95k10');
    await expect.poll(async () => (await getConfig(request)).TableView_SortMode).toBe('TableCode');

    await sel.selectOption('TableOrder');
    await order(page, [N.k10, N.a10, N.a2, N.k2], '切回 TableOrder 应恢复排序号顺序');
  });

  test('S5 层级优先：跨日卡（只等 1 分钟）仍排在非跨日卡（等 40 分钟）之前 —— WaitDuration / TableCode 都是', async ({
    page,
    request,
  }) => {
    const oa = await createOrder(request, T.a, [
      { ItemCode: DISH.cauliflower.ItemCode, DishName: DISH.cauliflower.DishName, Qty: 1 },
    ]);
    createdOrders.push(oa.posOrderNo);
    const om = await createOrder(request, T.m, [
      { ItemCode: DISH.cauliflower.ItemCode, DishName: DISH.cauliflower.DishName, Qty: 1 },
    ]);
    createdOrders.push(om.posOrderNo);
    // a 等 40 分钟（非跨日）；m 只等 1 分钟但跨日
    backdateWaitMinutes(oa.detailIds[0], 40);
    backdateWaitMinutes(om.detailIds[0], 1);
    dbRun('UPDATE OrderDetail SET IsCrossDay = 1, CrossDayDays = 1 WHERE DetailId = ?', [om.detailIds[0].toUpperCase()]);
    await reloadBoardProjection(request);

    await openBoard(page, PREP_URL);
    await setSearch(page, SEARCH);
    const sel = page.locator('.wk-tsort select');

    // TableCode：非跨日时自然序 a < m；跨日层先把 m 顶到第 0 层
    await sel.selectOption('TableCode');
    await order(page, [T.m, T.a], '跨日层优先于层内键：跨日 m 在前（TableCode）');

    // WaitDuration：层内按等待倒序 a(40) 本该在前，但 m 在跨日层 → 仍 m 在前
    await sel.selectOption('WaitDuration');
    await order(page, [T.m, T.a], '跨日层优先于等待时长：跨日 m 仍在前（WaitDuration）');

    await sel.selectOption('TableOrder');
  });

  test('S6 重桌（同 TableCode 两单）：排序用原始 tableNo（两卡同键）→ 再按等待倒序，不是带 #2 的显示号', async ({
    page,
    request,
  }) => {
    const tableId = qTableId;
    // 第一单：干锅花菜（等 2 分钟）；第二单（拼桌）：宫保鸡丁（等 30 分钟）
    const o1 = await createOrder(request, Q, [
      { ItemCode: DISH.cauliflower.ItemCode, DishName: DISH.cauliflower.DishName, Qty: 1 },
    ]);
    createdOrders.push(o1.posOrderNo);
    const o2 = await createSharedOrder(request, tableId, Q, {
      ItemCode: DISH.kungpao.ItemCode,
      DishName: DISH.kungpao.DishName,
      Qty: 1,
    });
    createdOrders.push(o2.posOrderNo);
    backdateWaitMinutes(o1.detailIds[0], 2);
    backdateWaitMinutes(o2.detailIds[0], 30);
    await reloadBoardProjection(request);

    await openBoard(page, PREP_URL);
    await setSearch(page, Q); // 只圈定这一桌的两张卡（p95q / p95q#2）
    await expect.poll(async () => (await tableCardsWithText(page)).length, {
      message: '同 TableCode 两单应出两张卡（显示号 p95q / p95q#2）',
    }).toBe(2);

    for (const mode of ['TableCode', 'TableOrder'] as const) {
      await page.locator('.wk-tsort select').selectOption(mode);
      await expect(page.locator('.wk-tsort select')).toHaveValue(mode);
      const cards = await tableCardsWithText(page);
      expect(cards.map((c) => c.v).sort(), '两张卡的显示号应为 p95q 与 p95q#2').toEqual([Q, `${Q}#2`]);
      // 原始 tableNo 都是 p95q（同键）、sortOrder 都是 7（同键）→ 落到 wait 倒序：等待 30 分钟的宫保鸡丁在前。
      // 若按带后缀的显示号比（p95q < p95q#2 恒成立），顺序就与等待时长无关了。
      expect(cards[0].txt, `重桌按原始 tableNo + 等待倒序：${mode} 下等待 30 分钟的宫保鸡丁应在前`).toContain(
        DISH.kungpao.DishName,
      );
    }
    await page.locator('.wk-tsort select').selectOption('TableOrder');
  });

  test('S7 写失败回滚：PUT 返回 400 SortModeInvalid → 下拉 / 卡顺序回退 + toast「保存失败：…」+ /Config 不变', async ({
    page,
    request,
  }) => {
    const ox = await createOrder(request, T.x, [
      { ItemCode: DISH.cauliflower.ItemCode, DishName: DISH.cauliflower.DishName, Qty: 1 },
    ]);
    createdOrders.push(ox.posOrderNo);
    const oa = await createOrder(request, T.a, [
      { ItemCode: DISH.cauliflower.ItemCode, DishName: DISH.cauliflower.DishName, Qty: 1 },
    ]);
    createdOrders.push(oa.posOrderNo);

    await openBoard(page, PREP_URL);
    await setSearch(page, SEARCH);
    const sel = page.locator('.wk-tsort select');
    await expect.poll(async () => (await tableCardOrder(page)).join(','), {
      message: '默认 TableOrder：p95x(1) 在 p95a(5) 之前',
    }).toBe([T.x, T.a].join(','));
    await expect(sel).toHaveValue('TableOrder');

    // 拦截屏端窄写端点，返回 400 SortModeInvalid
    await page.route('**/api/Terminal/*/SortMode', (route) =>
      route.fulfill({
        status: 400,
        contentType: 'application/json',
        body: JSON.stringify({ ErrorCode: 'VALIDATION_FAILED', Reason: 'SortModeInvalid' }),
      }),
    );

    await sel.selectOption('TableCode');

    // toast 告知（保存失败：SortModeInvalid）
    await expect(page.locator('.wk-toast')).toBeVisible();
    await expect(page.locator('.wk-toast')).toContainText('保存失败');
    await expect(page.locator('.wk-toast')).toContainText('SortModeInvalid');

    // 下拉回退到服务端最后确认值 + 卡顺序回退（仍 TableOrder：x 在前）
    await expect(page.locator('.wk-tsort select')).toHaveValue('TableOrder');
    await expect.poll(async () => (await tableCardOrder(page)).join(','), {
      message: '写失败后卡顺序应回退到 TableOrder（p95x 在 p95a 之前）',
    }).toBe([T.x, T.a].join(','));
    expect((await getConfig(request)).TableView_SortMode, '写失败后 /Config 不变').toBe('TableOrder');

    await page.unroute('**/api/Terminal/*/SortMode');
  });

  test('S8 搜索命中面：排序切换不改命中集合；切换排序后搜索 / 筛选仍生效且顺序按新排序', async ({ page, request }) => {
    for (const code of [T.a, T.m, T.x]) {
      const o = await createOrder(request, code, [
        { ItemCode: DISH.cauliflower.ItemCode, DishName: DISH.cauliflower.DishName, Qty: 1 },
      ]);
      createdOrders.push(o.posOrderNo);
    }

    await openBoard(page, PREP_URL);
    await setSearch(page, SEARCH);
    const sel = page.locator('.wk-tsort select');
    await order(page, [T.x, T.m, T.a], '默认 TableOrder：x(1) → m(3) → a(5)');

    // 搜索 'p95' 下的命中集合 = 3 张；切 TableCode 后命中集合不变、顺序按新排序
    await expect(page.locator('#cards .wk-card.v2card')).toHaveCount(3);
    await sel.selectOption('TableCode');
    await order(page, [T.a, T.m, T.x], '搜索 ' + SEARCH + ' 生效时 TableCode 仍把三张卡按桌台号自然序排');
    await expect(page.locator('#cards .wk-card.v2card')).toHaveCount(3);

    // 收紧搜索词：只命中一张（搜索仍生效，排序不越权改变命中面）
    await setSearch(page, T.m);
    await expect.poll(async () => (await tableCardOrder(page)).join(','), {
      message: '搜索 p95m 只应命中 p95m 一张卡',
    }).toBe(T.m);

    // 搜「一楼大厅」（新增排序字段 areaName 的值）命中集合不因排序切换而变（E10）
    await setSearch(page, '一楼大厅');
    const hitBefore = await page.locator('#cards .wk-card.v2card').count();
    expect(hitBefore, '一楼大厅 搜索命中数应 > 0（至少有本 spec 的卡）').toBeGreaterThan(0);
    await sel.selectOption('WaitDuration');
    await expect(sel).toHaveValue('WaitDuration');
    expect(
      await page.locator('#cards .wk-card.v2card').count(),
      '切换排序不得改变「一楼大厅」的命中集合（只改顺序）',
    ).toBe(hitBefore);

    // 清空搜索回到全部：顺序按新排序（TableOrder 顺序 x < m < a 的排序号）
    await setSearch(page, SEARCH);
    await sel.selectOption('TableOrder');
    await order(page, [T.x, T.m, T.a], '切回 TableOrder 应恢复排序号顺序');
  });

  test('S9 六语：顶栏排序下拉选项随界面语言切换（en/de/ru/ar/yue，无中文残留）', async ({ page }) => {
    const langs: Array<[string, string[]]> = [
      ['en', ['By table order', 'By table', 'By table name', 'By area', 'By wait']],
      ['de', ['Nach Tischreihenfolge', 'Nach Tisch', 'Nach Tischname', 'Nach Bereich', 'Nach Wartezeit']],
      ['ru', ['По порядку столов', 'По столу', 'По названию стола', 'По зоне', 'По ожиданию']],
      ['ar', ['حسب ترتيب الطاولة', 'حسب الطاولة', 'حسب اسم الطاولة', 'حسب المنطقة', 'حسب الانتظار']],
      ['yue', ['按桌位排序號', '按檯號', '按桌位名稱', '按區域', '按等候時間']],
    ];
    await openBoard(page, PREP_URL);
    for (const [lang, labels] of langs) {
      await page.locator('.wk-rail-item[data-v="settings"]').click();
      await page.locator(`[data-act="set:lang"][data-v="${lang}"]`).click();
      await page.locator('.setpg-back').click();
      const opts = await selectOptions(page);
      expect(opts.map((o) => o.text), `${lang} 下 5 个排序选项文案`).toEqual(labels);
      for (const o of opts) {
        expect(o.text, `${lang} 下选项文案不得留中文`).not.toMatch(/按桌台|按区域|按等待|按菜品/);
      }
    }
  });
});
