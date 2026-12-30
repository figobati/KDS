import type { Page } from '@playwright/test';
import { test, expect } from './helpers/fixtures';
import { cancelOrderOnPos, dbNow, dbRun, reloadBoardProjection } from './helpers/admin';
import { DISH } from './helpers/ids';
import { createOrder, openBoard, selectTable, setSearch, syncTable, tableCard } from './helpers/pos';

/**
 * 作业屏 UI 精修批 2（t_6cdb8135）。
 *
 * Q1 分页器底部文案改为「当前工序 {n} 条 · 触摸滑动翻页 / 单页显示完整」，
 *    n 仍是 shown.length（当前工序 / 筛选 / 搜索后的可见卡数），不再是「共 N 条」；
 *    单页（pages<=1）与多页（pages>1）两条分支同一口径。
 * Q2 超 24h（≥1440 分钟）的时长统一显示「{N} 天」（向下取整），全屏所有出现处共用 mins()：
 *    卡片行 .wk-tm / 卡头 .wait / 详情标题「最长」/ 详情行 .wk-drow .rt span；
 *    元素 title 保留原始分钟数（"2160 分钟"），文本不再出现 ′。
 * Q3 < 24h 的行保持「{分钟}′」回归不变（卡片行 / 卡头 / 详情标题 / 详情行）。
 * Q4 六语抽查 en：分页文案与「N 天」均随语言切换，无未译中文、无多余 key 原文外露。
 *
 * 用例桌台用 DiningTable.Sync 自建（p941…p948），不动种子 ka001–ka006 / 其他 spec 的 p93x。
 */

const TEST_TABLES = ['p941', 'p942', 'p943', 'p944', 'p945', 'p946', 'p947', 'p948'];
/** 多页分支用搜索词圈定「只有本 spec 的 8 张桌」：全量跑时别的 spec 可能残留单子，不能按全屏卡数断言。 */
const MULTI_SEARCH = 'p94';
const createdOrders: string[] = [];

const PREP_URL = `/app.html?stage=${encodeURIComponent('待切配')}`;
const DAY_RE = /^\d+ 天$/;
const MIN_RE = /^\d+′$/;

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

/** 把某行「等叫前时间」拨到 N 小时前（WaitSeconds = now - ProducedAt，见 DisplayQueryService.ToDto）。 */
function backdateProducedAt(detailId: string, hoursAgo: number): void {
  const t = new Date(Date.now() - hoursAgo * 3600 * 1000);
  dbRun('UPDATE OrderDetail SET ProducedAt = ?, LastFireAt = NULL WHERE DetailId = ?', [
    dbNow(t),
    detailId.toUpperCase(),
  ]);
}

/** 当前网格每页卡数（.wk 上的 --cols × --rows）。 */
async function pageSizeOf(page: Page): Promise<number> {
  return page.evaluate(() => {
    const el = document.querySelector('.wk') as HTMLElement | null;
    if (!el) return 0;
    const cols = parseInt(el.style.getPropertyValue('--cols'), 10) || 0;
    const rows = parseInt(el.style.getPropertyValue('--rows'), 10) || 0;
    return cols * rows;
  });
}

test.describe('作业屏 UI 精修批 2（t_6cdb8135）', () => {
  test.beforeAll(async ({ request }) => {
    for (const code of TEST_TABLES) {
      await syncTable(request, code);
    }
  });

  test('Q1 分页文案「当前工序 {n} 条」：单页 / 多页两条分支都不再出现「共 N 条」', async ({
    page,
    request,
  }) => {
    // 8 张桌各 1 道待切配菜：搜索单桌看单页分支，搜索 p94 圈定这 8 张看多页分支
    for (const code of TEST_TABLES) {
      await makeOrder(request, code, [
        { ItemCode: DISH.kungpao.ItemCode, DishName: DISH.kungpao.DishName, Qty: 1 },
      ]);
    }

    await openBoard(page, PREP_URL);
    const info = page.locator('.wk-pager .pg-info');

    // 单页分支：搜索 p941 只剩 1 张卡 → n = shown.length = 1
    await setSearch(page, 'p941');
    await expect(tableCard(page, 'p941')).toBeVisible();
    const single = (await info.innerText()).replace(/\s+/g, ' ').trim();
    expect(single, '单页分支文案应为「当前工序 1 条 · 单页显示完整」').toContain('当前工序 1 条');
    expect(single, '单页分支仍写「单页显示完整」').toContain('单页显示完整');
    expect(single, '不得再出现「共 N 条」').not.toContain('共 ');
    expect(single).not.toMatch(/共\s*\d+\s*条/);

    // 多页分支：搜索 p94 → 只有本 spec 的 8 张卡（别的 spec 残留单不匹配），pages = ceil(8 / 每页卡数) ≥ 2
    await setSearch(page, MULTI_SEARCH);
    await expect(page.locator('#cards .wk-card.v2card[data-v^="p94"]')).not.toHaveCount(0);
    const size = await pageSizeOf(page);
    expect(size, '网格每页卡数应可读出').toBeGreaterThan(0);
    const pages = Math.ceil(TEST_TABLES.length / size);
    expect(pages, '8 张卡在 1366×768 下应超过一页（否则测不到多页分支）').toBeGreaterThan(1);

    await expect(info).toContainText('触摸滑动翻页');
    const multi = (await info.innerText()).replace(/\s+/g, ' ').trim();
    expect(multi, '多页分支文案应为「当前工序 8 条 · 触摸滑动翻页」').toContain(
      `当前工序 ${TEST_TABLES.length} 条 · 触摸滑动翻页`,
    );
    expect(multi, '多页分支仍显示当前页码 / 总页数').toContain(`1 / ${pages}`);
    expect(multi, '多页分支不得再出现「共 N 条」').not.toMatch(/共\s*\d+\s*条/);
  });

  test('Q2 ≥24h 时长显示「N 天」（向下取整）：卡片行 / 卡头 / 详情标题 / 详情行一致，且不含 ′', async ({
    page,
    request,
  }) => {
    // p941：一行 36h 前落单（2160 分钟 = 1.5 天 → 向下取整 1 天；四舍五入会变 2 天，用来钉死取整规则）
    const old = await makeOrder(request, 'p941', [
      { ItemCode: DISH.kungpao.ItemCode, DishName: DISH.kungpao.DishName, Qty: 1 },
    ]);
    backdateProducedAt(old.detailIds[0], 36);
    await reloadBoardProjection(request);

    await openBoard(page, PREP_URL);
    await setSearch(page, 'p941');
    const card = tableCard(page, 'p941');
    await expect(card).toBeVisible();

    const tm = card.locator('.wk-row .wk-tm').first();
    await expect(tm, '卡片行时长应为「1 天」').toHaveText('1 天');
    const tmText = (await tm.innerText()).trim();
    expect(tmText, '≥24h 时长应为 N 天').toMatch(DAY_RE);
    expect(tmText, '≥24h 时长不得再带分钟符号 ′').not.toContain('′');
    expect(await tm.getAttribute('title'), 'title 保留原始分钟数便于排查').toMatch(/^\d+ 分钟$/);

    const headWait = card.locator('.wk-card-hd .wait');
    await expect(headWait, '卡头时长应与行同一口径').toHaveText('1 天');
    await expect(headWait).not.toContainText('′');

    // 详情标题「最长」+ 详情行
    await selectTable(page, 'p941');
    const headTag = page.locator('.wk-detail .wk-detail-hd .meta');
    await expect(headTag, '详情标题「最长」应为「最长 1 天」').toContainText('最长 1 天');
    await expect(headTag, '详情标题不得再带分钟符号 ′').not.toContainText('′');
    const drow = page.locator('.wk-detail .wk-drow .rt span').first();
    await expect(drow, '详情行时长应为「1 天」').toHaveText('1 天');
    expect((await drow.innerText()).trim()).toMatch(DAY_RE);
    expect(await drow.getAttribute('title')).toMatch(/^\d+ 分钟$/);
  });

  test('Q3 <24h 时长保持「{分钟}′」回归不变（卡片行 / 卡头 / 详情标题 / 详情行）', async ({
    page,
    request,
  }) => {
    await makeOrder(request, 'p942', [
      { ItemCode: DISH.cauliflower.ItemCode, DishName: DISH.cauliflower.DishName, Qty: 1 },
    ]);

    await openBoard(page, PREP_URL);
    await setSearch(page, 'p942');
    const card = tableCard(page, 'p942');
    await expect(card).toBeVisible();

    const tm = card.locator('.wk-row .wk-tm').first();
    const tmText = (await tm.innerText()).trim();
    expect(tmText, '<24h 仍为 分钟+′').toMatch(MIN_RE);
    expect(tmText).not.toContain('天');
    expect(await tm.getAttribute('title'), '<24h 不挂原始分钟 title').toBeNull();

    const headWait = (await card.locator('.wk-card-hd .wait').innerText()).trim();
    expect(headWait, '卡头 <24h 仍为 分钟+′').toMatch(MIN_RE);

    await selectTable(page, 'p942');
    const headMeta = (await page.locator('.wk-detail .wk-detail-hd .meta').innerText()).replace(/\s+/g, ' ');
    expect(headMeta, '详情标题「最长」<24h 仍为 分钟+′').toMatch(/最长 \d+′/);
    const drow = (await page.locator('.wk-detail .wk-drow .rt span').first().innerText()).trim();
    expect(drow, '详情行 <24h 仍为 分钟+′').toMatch(MIN_RE);
    expect(drow, '同一道菜卡片行与详情行时长一致').toBe(tmText);
  });

  test('Q4 六语抽查 en：分页文案与「N 天」随语言切换，无未译中文', async ({ page, request }) => {
    const old = await makeOrder(request, 'p943', [
      { ItemCode: DISH.kungpao.ItemCode, DishName: DISH.kungpao.DishName, Qty: 1 },
    ]);
    backdateProducedAt(old.detailIds[0], 36); // ≥24h → en 走「{n} days」
    await reloadBoardProjection(request);

    await openBoard(page, PREP_URL);
    // 语言切换走屏端设置（?lang= 深链会被 /Config.CurrentLang 覆盖回 zh）
    await page.locator('.wk-rail-item[data-v="settings"]').click();
    await page.locator('[data-act="set:lang"][data-v="en"]').click();
    await page.locator('.setpg-back').click();
    await expect(page.locator('html')).toHaveAttribute('lang', 'en');

    await setSearch(page, 'p943');
    const card = tableCard(page, 'p943');
    await expect(card).toBeVisible();

    // 分页文案：单页分支走英译，不留中文
    const info = (await page.locator('.wk-pager .pg-info').innerText()).replace(/\s+/g, ' ').trim();
    expect(info, 'en 分页文案为 Current stage · N items').toContain('Current stage · 1 items');
    expect(info, 'en 单页分支应为 all on one page').toContain('all on one page');
    expect(info, 'en 下不得留中文「当前工序」').not.toContain('当前工序');
    expect(info, 'en 下不得留中文「无需翻页」').not.toContain('无需翻页');

    // ≥24h 时长：en 走「{n} days」（无中文「天」/无 ′）
    const tmText = (await card.locator('.wk-row .wk-tm').first().innerText()).trim();
    expect(tmText, 'en ≥24h 时长应为「1 days」').toMatch(/^\d+ days$/);
    expect(tmText).not.toContain('天');
    expect(tmText).not.toContain('′');
    // title 仍保留原始分钟数（en 单位 min）
    expect(await card.locator('.wk-row .wk-tm').first().getAttribute('title')).toMatch(/^\d+ min$/);
  });
});
