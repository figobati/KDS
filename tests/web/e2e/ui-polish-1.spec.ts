import type { Page } from '@playwright/test';
import { test, expect } from './helpers/fixtures';
import { cancelOrderOnPos, dbRun, reloadBoardProjection } from './helpers/admin';
import { DISH, TERMINAL_ID } from './helpers/ids';
import { createOrder, openBoard, selectTable, setSearch, syncTable, tableCard } from './helpers/pos';

/**
 * 作业屏 UI 精修批 1（t_be5dfdc3）。
 *
 * P1 跨日条文案去重（跨日未完成 · N 道，不再「跨日未完成 跨日 N 道」）；
 *    顶栏默认只显示状态点 + 状态短语（已连接 / 重连中 / 未连接），
 *    终端 GUID 前 8 位与「N 行」只在 ?debug=1 时出现。
 * P2 「本屏静音」浮标移出操作按钮区（挂详情标题行），与详情栏任何 button 的 boundingBox 不相交。
 * P3 时长格式全屏统一为「分钟+′」（卡片行 / 卡头 / 详情行 / 详情标题同一套）；
 *    单页卡（pages<=1）不渲染 .wk-card-pgbar / <1/1> 分页控件，多页卡仍保留。
 * P4 多份行未开始不显示 ×N，划掉 1 份后显示 1/2（与 t_b2997c95 口径一致，防回归）。
 * P5 字符图标统一换 kdsIcon() SVG（rail 设置 / 换人登录 / 沽清、清搜索 ✕、弹窗关闭 ×）。
 *
 * 用例桌台用 DiningTable.Sync 自建（p931…），不动种子 ka001–ka006，避免与其他 spec 串台。
 */

const TEST_TABLES = ['p931', 'p932', 'p933', 'p934', 'p935', 'p936'];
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

/** 等下一次 ActiveItems 刷新（划单后 force refresh）。 */
function waitActiveItems(page: Page) {
  return page.waitForResponse((res) => res.request().method() === 'GET' && res.url().includes('/ActiveItems'));
}

interface Box {
  x: number;
  y: number;
  width: number;
  height: number;
}

function intersects(a: Box, b: Box): boolean {
  return a.x < b.x + b.width && b.x < a.x + a.width && a.y < b.y + b.height && b.y < a.y + a.height;
}

const PREP_URL = `/app.html?stage=${encodeURIComponent('待切配')}`;
const DUR_RE = /^\d+′$/;

test.describe('作业屏 UI 精修批 1（t_be5dfdc3）', () => {
  test.beforeAll(async ({ request }) => {
    for (const code of TEST_TABLES) {
      await syncTable(request, code);
    }
  });

  test('P1 跨日条文案去重；顶栏默认隐藏 GUID/行数，?debug=1 时保留', async ({ page, request }) => {
    const order = await makeOrder(request, 'p931', [
      { ItemCode: DISH.steambass.ItemCode, DishName: DISH.steambass.DishName, Qty: 1 },
    ]);
    dbRun('UPDATE OrderDetail SET IsCrossDay = 1, CrossDayDays = 1 WHERE DetailId = ?', [
      order.detailIds[0].toUpperCase(),
    ]);
    await reloadBoardProjection(request);

    await openBoard(page, PREP_URL);
    const bar = page.locator('#wkCrossBar');
    await expect(bar).toBeVisible();
    const barText = (await bar.innerText()).replace(/\s+/g, ' ').trim();
    expect(barText, '跨日条文案应为「跨日未完成 · N 道」形').toMatch(/^跨日未完成 · \d+ 道$/);
    expect(barText, '不得出现「跨日未完成 跨日」重复').not.toContain('跨日未完成 跨日');
    expect((barText.match(/跨日/g) ?? []).length, '中文只保留一个「跨日」').toBe(1);

    // 默认 URL：顶栏只有状态短语，不露终端 GUID 前 8 位与「N 行」
    const chip = page.locator('.wk-top .kds-live');
    await expect(chip).toBeVisible();
    await expect.poll(async () => (await chip.innerText()).trim()).toMatch(/^(已连接|重连中|未连接)( · |$)/);
    const liveText = (await chip.innerText()).trim();
    expect(liveText, '默认不显示终端 GUID 前 8 位').not.toContain(TERMINAL_ID.slice(0, 8));
    expect(liveText, '默认不显示 8 位十六进制调试串').not.toMatch(/\b[0-9a-f]{8}\b/);
    expect(liveText, '默认不显示行数').not.toContain('行');
    expect(liveText.split(' · ')[0], '首个片段就是状态短语').toMatch(/^(已连接|重连中|未连接)$/);

    // ?debug=1：语义保留 —— 仍显示 GUID 前 8 位 + 行数
    await openBoard(page, `${PREP_URL}&debug=1`);
    const chipDbg = page.locator('.wk-top .kds-live');
    await expect
      .poll(async () => (await chipDbg.innerText()).trim())
      .toContain(TERMINAL_ID.slice(0, 8));
    const dbgText = (await chipDbg.innerText()).trim();
    expect(dbgText).toContain(TERMINAL_ID.slice(0, 8));
    expect(dbgText).toMatch(/\d+ 行/);
  });

  test('P2 「本屏静音」标记挂详情标题行，与详情栏任何按钮不重叠', async ({ page, request }) => {
    await makeOrder(request, 'p932', [
      { ItemCode: DISH.kungpao.ItemCode, DishName: DISH.kungpao.DishName, Qty: 1 },
      { ItemCode: DISH.cauliflower.ItemCode, DishName: DISH.cauliflower.DishName, Qty: 1 },
    ]);

    // 真实 /Config 响应 + EnableVoice=false：让「本屏静音」标记显形
    const cfgRes = await request.get(`/api/Terminal/${TERMINAL_ID}/Config`);
    expect(cfgRes.status()).toBe(200);
    const cfg = (await cfgRes.json()) as Record<string, unknown>;
    await page.route(`**/api/Terminal/${TERMINAL_ID}/Config`, (route) =>
      route.fulfill({
        status: 200,
        contentType: 'application/json',
        body: JSON.stringify({ ...cfg, EnableCall: true, EnableVoice: false }),
      }),
    );

    await openBoard(page, PREP_URL);
    await setSearch(page, 'p932');
    await selectTable(page, 'p932');

    const muted = page.locator('#voiceMuted');
    await expect(muted).toBeVisible();
    await expect(muted).toHaveClass(/\bkds-voice-muted\b/);
    expect(
      await muted.evaluate((el) => !!el.closest('.wk-detail-hd')),
      '本屏静音应挂在详情标题行内（不再 fixed 压在操作按钮区）',
    ).toBe(true);

    const box = (await muted.boundingBox())!;
    expect(box.width).toBeGreaterThan(0);
    expect(box.height).toBeGreaterThan(0);

    const buttons = page.locator('.wk-detail button');
    const n = await buttons.count();
    expect(n, '详情栏应至少有操作按钮').toBeGreaterThan(0);
    for (let i = 0; i < n; i++) {
      const btn = buttons.nth(i);
      const b = await btn.boundingBox();
      if (!b) continue;
      expect(intersects(box, b), `本屏静音与详情栏第 ${i} 个按钮重叠`).toBe(false);
    }
    const tpart = page.locator('.wk-detail-ft button[data-act="tpart"]');
    await expect(tpart).toBeVisible();
    expect(intersects(box, (await tpart.boundingBox())!), '本屏静音不得压住「部分划」').toBe(false);
  });

  test('P3 时长格式全屏统一「分钟+′」；单页卡不渲染分页控件，多页卡保留', async ({ page, request }) => {
    await makeOrder(request, 'p933', [
      { ItemCode: DISH.kungpao.ItemCode, DishName: DISH.kungpao.DishName, Qty: 1 },
    ]);
    await makeOrder(request, 'p934', [
      { ItemCode: DISH.kungpao.ItemCode, DishName: DISH.kungpao.DishName, Qty: 1 },
      { ItemCode: DISH.kungpao.ItemCode, DishName: DISH.kungpao.DishName, Qty: 1 },
      { ItemCode: DISH.kungpao.ItemCode, DishName: DISH.kungpao.DishName, Qty: 1 },
      { ItemCode: DISH.kungpao.ItemCode, DishName: DISH.kungpao.DishName, Qty: 1 },
      { ItemCode: DISH.cauliflower.ItemCode, DishName: DISH.cauliflower.DishName, Qty: 1 },
      { ItemCode: DISH.cauliflower.ItemCode, DishName: DISH.cauliflower.DishName, Qty: 1 },
      { ItemCode: DISH.waterfish.ItemCode, DishName: DISH.waterfish.DishName, Qty: 1 },
      { ItemCode: DISH.waterfish.ItemCode, DishName: DISH.waterfish.DishName, Qty: 1 },
    ]);

    await openBoard(page, PREP_URL);
    await setSearch(page, 'p933');
    const single = tableCard(page, 'p933');
    await expect(single).toBeVisible();

    // 单页卡：分页控件整块不渲染（无 .wk-card-pgbar / 卡尾不再出现 <1/1>）
    await expect(single.locator('.wk-card-pgbar'), '单页卡不渲染分页条').toHaveCount(0);
    await expect(single.locator('.wk-card-pg'), '单页卡不渲染翻页按钮').toHaveCount(0);
    await expect(single.locator('.wk-card-pgno'), '单页卡不渲染页码 1/1').toHaveCount(0);
    await expect(single.locator('.wk-card-ft'), '卡尾不再出现 1/1 分页页码').not.toContainText('1/1');

    // 时长：卡头 / 卡内行同一套「分钟+′」
    const waitText = (await single.locator('.wk-card-hd .wait').innerText()).trim();
    const tmText = (await single.locator('.wk-row .wk-tm').first().innerText()).trim();
    expect(waitText, '卡头等待时长应为 分钟+′').toMatch(DUR_RE);
    expect(tmText, '卡片行等待时长应为 分钟+′').toMatch(DUR_RE);

    // 详情栏行 / 详情标题「最长」同一套，并与卡片行一致
    await selectTable(page, 'p933');
    const detailTime = (await page.locator('.wk-detail .wk-drow .rt span').first().innerText()).trim();
    expect(detailTime, '详情栏行等待时长应为 分钟+′').toMatch(DUR_RE);
    expect(detailTime, '详情栏不再出现 分:秒 格式').not.toContain(':');
    expect(detailTime, '同一道菜卡片行与详情栏时长文本一致').toBe(tmText);
    const headMeta = (await page.locator('.wk-detail-hd .meta').innerText()).replace(/\s+/g, ' ');
    expect(headMeta, '详情标题「最长」应为 分钟+′').toMatch(/最长 \d+′/);

    // 多页卡：分页控件仍渲染，翻页箭头是 SVG
    await setSearch(page, 'p934');
    const multi = tableCard(page, 'p934');
    await expect(multi).toBeVisible();
    await expect(multi.locator('.wk-card-pgbar')).toBeVisible();
    await expect(multi.locator('.wk-card-pg')).toHaveCount(2);
    await expect(multi.locator('.wk-card-pg svg.kds-icon')).toHaveCount(2);
    await expect(multi.locator('.wk-card-pgno')).toHaveText(/1\/\d+/);
  });

  test('P4 多份行未开始不显示 ×N，划掉 1 份后显示 1/2', async ({ page, request }) => {
    await makeOrder(request, 'p935', [
      { ItemCode: DISH.kungpao.ItemCode, DishName: DISH.kungpao.DishName, Qty: 2 },
    ]);

    await openBoard(page, PREP_URL);
    await setSearch(page, 'p935');
    const card = tableCard(page, 'p935');
    const row = card.locator('.wk-row', { hasText: DISH.kungpao.DishName });
    await expect(row).toHaveCount(1);
    await expect(row.locator('.wk-qty')).toContainText('2');
    await expect(row.locator('.wk-qprog'), '未开始不显示 ×N / 进度徽标').toHaveCount(0);
    await expect(row, '未开始的 2 份行不含 ×2').not.toContainText('×2');

    const refreshed = waitActiveItems(page);
    await row.locator('.wk-nm').click();
    await refreshed;

    const rowAfter = card.locator('.wk-row', { hasText: DISH.kungpao.DishName });
    await expect(rowAfter).toHaveCount(1);
    await expect(rowAfter.locator('.wk-qprog'), '部分完成后显示 1/2').toHaveText('1/2');
    await expect(rowAfter).not.toContainText('×2');
  });

  test('P5 字符图标统一为 kdsIcon() SVG（rail 设置/换人/沽清、清搜索、弹窗关闭）', async ({ page, request }) => {
    await makeOrder(request, 'p936', [
      { ItemCode: DISH.kungpao.ItemCode, DishName: DISH.kungpao.DishName, Qty: 2 },
    ]);

    await openBoard(page, PREP_URL);

    // rail 系统区三枚：内含 svg.kds-icon，不再是字符字形
    const railIcons: Array<[string, string]> = [
      ['.wk-rail-item[data-v="settings"]', '⚙'],
      ['.wk-rail-item[data-v="login"]', '⏻'],
      ['.wk-rail-item[data-act="soOpen"]', '⊘'],
    ];
    for (const [sel, glyph] of railIcons) {
      const btn = page.locator(sel);
      await expect(btn).toBeVisible();
      await expect(btn.locator('svg.kds-icon'), `${sel} 应含 kdsIcon svg`).toHaveCount(1);
      await expect(btn, `${sel} 不应再含字符 ${glyph}`).not.toContainText(glyph);
      const ib = (await btn.locator('svg.kds-icon').boundingBox())!;
      expect(ib.width, `${sel} 图标宽度`).toBeGreaterThanOrEqual(12);
      expect(ib.height, `${sel} 图标高度`).toBeGreaterThanOrEqual(12);
    }

    // 部分划弹窗关闭按钮：× → svg.kds-icon
    await setSearch(page, 'p936');
    const card = tableCard(page, 'p936');
    await expect(card).toBeVisible();
    const qtyRow = card.locator('.wk-row', { has: page.locator('.wk-qty[data-act="tqty"]') });
    await qtyRow.locator('.wk-qty').click();
    const modal = page.locator('#kdsPartModal');
    await expect(modal).toBeVisible();
    const closeBtn = modal.locator('.kds-ops-x');
    await expect(closeBtn.locator('svg.kds-icon')).toHaveCount(1);
    await expect(closeBtn).not.toContainText('×');
    await closeBtn.click();
    await expect(modal).toHaveCount(0);

    // 清搜索 chip：✕ → svg.kds-icon（键盘收起且仍有搜索词时出现）
    await page.locator('.wk-kb-toggle').click();
    await expect(page.locator('.wk-kbdock')).toHaveCount(0);
    const qchip = page.locator('.wk-qchip');
    await expect(qchip).toBeVisible();
    await expect(qchip.locator('svg.kds-icon')).toHaveCount(1);
    await expect(qchip).not.toContainText('✕');
    await qchip.click();
    await expect(page.locator('.wk-qchip')).toHaveCount(0);
  });
});
