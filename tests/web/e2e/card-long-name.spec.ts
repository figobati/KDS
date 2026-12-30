import { Locator, Page } from '@playwright/test';
import { test, expect } from './helpers/fixtures';
import { cancelOrderOnPos, dbNow, dbRun, reloadBoardProjection } from './helpers/admin';
import { DISH, TERMINAL_ID } from './helpers/ids';
import { createOrder, openBoard, setSearch, syncTable, tableCard } from './helpers/pos';

/**
 * 卡 t_b2997c95：桌台卡片「品项名优先显示全」（自动折两行 + 角标减负）。
 *
 * L1 长名不出现截断：放得下一行就一行，放不下自动折第二行（最多 2 行），行高随内容变高。
 * L2 短名仍单行，不白白变高。
 * L3 角标减负：状态类角标只留最高层级 1 个（超时+催 同时命中只显示「超时」）；
 *    多份 2 份未开始不显示 ×2，部分完成后显示 1/2。
 * L4 --fs-scale=1.35 / 固定「每卡行数=2」两种状态下两行菜名都不裁字。
 * L5 旧 localStorage `lines:1` 升级后按「自动」处理（不再默认单行省略）；设置页默认高亮「自动」。
 *
 * 用例桌台用 DiningTable.Sync 自建（p921…），不动种子 ka001–ka006，避免与其他 spec 串台。
 */

const LONG_NAME = '招牌香辣烤鱼（微辣·去葱）'; // 13 汉字（卡面举例）
const LONGER_NAME = '招牌香辣烤鱼（微辣·去葱·多加花生碎）'; // 18 汉字：1366×768 一行放不下 → 折两行
const SHORT_NAME = '烤羊排';

interface RowMetrics {
  lines: number;
  bH: number;
  bSW: number;
  bCW: number;
  bSH: number;
  bCH: number;
  lineH: number;
  rowH: number;
  nmH: number;
  bdSH: number;
  bdCH: number;
}

/** 量一行菜名的排版：折了几行（Range 的 line box 数）、菜名框是否被裁、行高 / 卡身是否放得下。 */
async function metricsOf(row: Locator): Promise<RowMetrics> {
  return await row.evaluate((el) => {
    const node = el as HTMLElement;
    const b = node.querySelector('.wk-nm .ln b') as HTMLElement;
    const nm = node.querySelector('.wk-nm') as HTMLElement;
    const bd = node.closest('.wk-card-bd') as HTMLElement;
    const range = document.createRange();
    range.selectNodeContents(b);
    const tops: number[] = [];
    for (const r of Array.from(range.getClientRects())) {
      if (r.width > 0 && r.height > 0) {
        const t = Math.round(r.top);
        if (!tops.includes(t)) tops.push(t);
      }
    }
    const cs = getComputedStyle(b);
    const lineH = parseFloat(cs.lineHeight) || parseFloat(cs.fontSize);
    return {
      lines: tops.length,
      bH: b.getBoundingClientRect().height,
      bSW: b.scrollWidth,
      bCW: b.clientWidth,
      bSH: b.scrollHeight,
      bCH: b.clientHeight,
      lineH,
      rowH: node.getBoundingClientRect().height,
      nmH: nm.getBoundingClientRect().height,
      bdSH: bd.scrollHeight,
      bdCH: bd.clientHeight,
    };
  });
}

/** 等版面收敛（refit / syncCardRows 在 rAF 里还会再收敛一次）后取度量：卡身不再纵向溢出。 */
async function settledMetrics(row: Locator): Promise<RowMetrics> {
  let last: RowMetrics | null = null;
  await expect
    .poll(
      async () => {
        last = await metricsOf(row);
        return last.bdSH - last.bdCH;
      },
      { message: '等卡片版面收敛（卡身不纵向溢出）' },
    )
    .toBeLessThanOrEqual(2);
  return last!;
}

function waitActiveItems(page: Page) {
  return page.waitForResponse((res) => res.request().method() === 'GET' && res.url().includes('/ActiveItems'));
}

async function openTable(page: Page, code: string): Promise<void> {
  await openBoard(page, '待切配');
  await setSearch(page, code);
  await expect(tableCard(page, code)).toBeVisible();
}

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

const TEST_TABLES = ['p921', 'p922', 'p923', 'p924', 'p925'];

test.describe('桌台卡 品项名优先显示全（自动折两行 + 角标减负）（t_b2997c95）', () => {
  test.beforeAll(async ({ request }) => {
    for (const code of TEST_TABLES) {
      await syncTable(request, code);
    }
  });

  test('L1 长名不截断：13 字一行放得下就一行、18 字自动折第二行且行高容得下两行字', async ({
    page,
    request,
  }) => {
    await makeOrder(request, 'p921', [
      { ItemCode: DISH.kungpao.ItemCode, DishName: LONG_NAME, Qty: 1 },
      { ItemCode: DISH.cauliflower.ItemCode, DishName: LONGER_NAME, Qty: 1 },
      { ItemCode: DISH.steambass.ItemCode, DishName: SHORT_NAME, Qty: 1 },
    ]);
    await openTable(page, 'p921');

    const card = tableCard(page, 'p921');
    // 13 字：1366×768 桌台卡里一行放得下（不再被 ×N 角标挤成省略号）
    const longRow = card.locator('.wk-row', { hasText: LONG_NAME });
    const m = await settledMetrics(longRow);
    expect(m.lines, '13 字长名应在一到两行内完整显示').toBeGreaterThanOrEqual(1);
    expect(m.lines, '最多两行').toBeLessThanOrEqual(2);
    expect(m.bSW, '菜名不得被横向 ellipsis 截断').toBeLessThanOrEqual(m.bCW + 1);
    expect(m.bSH, '菜名不得被纵向裁掉').toBeLessThanOrEqual(m.bCH + 1);

    // 18 字：一行放不下 → 自动折第二行，不出现省略号；行高随内容变高
    const longerRow = card.locator('.wk-row', { hasText: LONGER_NAME });
    const L = await settledMetrics(longerRow);
    expect(L.lines, '18 字长名应折成两行').toBe(2);
    expect(L.bSW, '两行仍放得下，不得出现横向截断').toBeLessThanOrEqual(L.bCW + 1);
    expect(L.bSH, '两行仍放得下，不得出现纵向截断（省略号）').toBeLessThanOrEqual(L.bCH + 1);
    expect(L.rowH, '两行菜名的行高要容得下两行字').toBeGreaterThanOrEqual(L.bH);
    expect(L.rowH, '两行菜名的行高 ≥ 两行字高').toBeGreaterThanOrEqual(L.lineH * 2 - 1);
    expect(L.bdSH, '卡身不得纵向溢出（最后一行不能被裁）').toBeLessThanOrEqual(L.bdCH + 2);
  });

  test('L2 短名单行、不白白变高（不超过同卡两行名行高，菜名框只有一行字高）', async ({ page, request }) => {
    await makeOrder(request, 'p922', [
      { ItemCode: DISH.cauliflower.ItemCode, DishName: LONGER_NAME, Qty: 1 },
      { ItemCode: DISH.steambass.ItemCode, DishName: SHORT_NAME, Qty: 1 },
    ]);
    await openTable(page, 'p922');

    const card = tableCard(page, 'p922');
    const shortRow = card.locator('.wk-row', { hasText: SHORT_NAME });
    const S = await settledMetrics(shortRow);
    const L = await settledMetrics(card.locator('.wk-row', { hasText: LONGER_NAME }));

    expect(S.lines, '短名仍单行').toBe(1);
    expect(S.bH, '短名的菜名框只占一行字高（不硬占两行）').toBeLessThanOrEqual(S.lineH + 1.5);
    expect(S.rowH, '短名行不白白比两行名行高更高').toBeLessThanOrEqual(L.rowH);
    // 只有一个菜名的卡：行按旧口径撑到上限（约 69~73px），不会因为开了两行名而无端拔高
    await setSearch(page, 'p923');
    await makeOrder(request, 'p923', [{ ItemCode: DISH.steambass.ItemCode, DishName: SHORT_NAME, Qty: 1 }]);
    await openBoard(page, '待切配');
    await setSearch(page, 'p923');
    const single = await settledMetrics(tableCard(page, 'p923').locator('.wk-row', { hasText: SHORT_NAME }));
    expect(single.lines).toBe(1);
    expect(single.rowH, '单行短名的行高保持旧上限附近（≤ 80px）').toBeLessThanOrEqual(80);
  });

  test('L3 角标减负：超时+催只留 1 个状态角标；未开始无 ×2，部分完成后显示 1/2', async ({
    page,
    request,
  }) => {
    const order = await makeOrder(request, 'p923', [
      { ItemCode: DISH.kungpao.ItemCode, DishName: DISH.kungpao.DishName, Qty: 2 },
    ]);
    // 同一行同时命中「超时」与「催」→ 旧版会出两个角标。
    // IsTimeout 是 Master 实时派生量（等叫/出品口径），不落库：把 LastFireAt 拨到 2 小时前
    // （阈值 1200s）即真实超时；IsRemind 直接落库表达「催」。
    const twoHoursAgo = dbNow(new Date(Date.now() - 2 * 3600 * 1000));
    dbRun('UPDATE OrderDetail SET LastFireAt = ?, IsRemind = 1 WHERE DetailId = ?', [
      twoHoursAgo,
      order.detailIds[0].toUpperCase(),
    ]);
    await reloadBoardProjection(request);
    await openTable(page, 'p923');

    const card = tableCard(page, 'p923');
    const row = card.locator('.wk-row', { hasText: DISH.kungpao.DishName });
    await expect(row).toHaveCount(1);

    // 状态角标只留最高层级 1 个（超时 > 催），行底色 / 时长颜色继续表达状态
    const statusBadges = row.locator(
      '.bdg-late, .bdg-urge, .bdg-warn, .bdg-add, .bdg-hold',
    );
    await expect(statusBadges, '状态类角标只显示最高层级 1 个').toHaveCount(1);
    await expect(statusBadges.first()).toHaveText('超时');
    await expect(row).toHaveClass(/\blate\b/);
    await expect(row).toHaveClass(/\bhot\b/);

    // 未开始（completed=0）：份数区已有「2 份」，不再重复一个 ×2 徽标
    await expect(row.locator('.wk-qprog'), '未开始不显示 ×N').toHaveCount(0);
    await expect(row).not.toContainText('×2');

    // 划 1 份 → 部分完成：显示进度 1/2
    const refreshed = waitActiveItems(page);
    await row.locator('.wk-nm').click();
    await refreshed;
    const rowAfter = card.locator('.wk-row', { hasText: DISH.kungpao.DishName });
    await expect(rowAfter).toHaveCount(1);
    await expect(rowAfter.locator('.wk-qprog')).toHaveText('1/2');
    await expect(rowAfter.locator('.wk-qprog')).toHaveClass(/\bpart\b/);
    await expect(
      rowAfter.locator('.bdg-late, .bdg-urge, .bdg-warn, .bdg-add, .bdg-hold'),
      '部分完成后状态角标仍只 1 个',
    ).toHaveCount(1);
  });

  test('L4 字号缩放 1.35 + 固定「每卡行数=2」下两行菜名都不裁字', async ({ page, request }) => {
    await makeOrder(request, 'p924', [
      {
        ItemCode: DISH.kungpao.ItemCode,
        DishName: LONGER_NAME,
        Qty: 2,
        Spec: '大份',
        Taste: '微辣',
      } as { ItemCode: string; DishName: string; Qty: number },
    ]);
    try {
      await openBoard(page, '待切配');
      // 经屏端设置页改：字号缩放 135% + 每卡行数=2
      await page.locator('.wk-rail-item[data-v="settings"]').click();
      await page.locator('[data-act="set:scale"]').evaluate((el) => {
        const inp = el as HTMLInputElement;
        inp.value = '1.35';
        inp.dispatchEvent(new Event('input', { bubbles: true }));
      });
      await expect
        .poll(async () => await page.evaluate(() => document.documentElement.style.getPropertyValue('--fs-scale').trim()))
        .toBe('1.35');
      await page.locator('[data-act="set:cardRowN"][data-v="2"]').click();
      await expect(page.locator('[data-act="set:cardRowN"][data-v="2"]')).toHaveClass(/\bon\b/);
      await page.locator('.setpg-back').click();
      await setSearch(page, 'p924');
      await expect(tableCard(page, 'p924')).toBeVisible();

      const card = tableCard(page, 'p924');
      const row = card.locator('.wk-row', { hasText: LONGER_NAME });
      const M = await settledMetrics(row);
      expect(M.lines, '放大后仍折两行（不超过两行）').toBe(2);
      expect(M.bSW, '放大 1.35 后菜名不得被横向截断').toBeLessThanOrEqual(M.bCW + 1);
      expect(M.bSH, '放大 1.35 后菜名不得被纵向裁掉').toBeLessThanOrEqual(M.bCH + 1);
      expect(M.rowH, '固定每卡 2 行时行高容得下两行字（不裁字）').toBeGreaterThanOrEqual(M.bH);
      expect(M.bdSH, '固定每卡 2 行时卡身不得溢出').toBeLessThanOrEqual(M.bdCH + 2);
    } finally {
      // 屏端「每卡行数」会写回服务端 TerminalConfig.CardRows → 复原为自动（0），不影响后续 spec
      await request.put(`/api/Terminal/${TERMINAL_ID}/CardRows`, { data: { CardRows: 0 } });
    }
  });

  test('L5 旧 localStorage lines:1 升级后按「自动」处理（不再默认单行省略），设置页默认高亮「自动」', async ({
    page,
    request,
  }) => {
    await makeOrder(request, 'p925', [
      { ItemCode: DISH.kungpao.ItemCode, DishName: LONGER_NAME, Qty: 1 },
    ]);
    // 旧版本写进 localStorage 的 lines 是数字 1（单行省略）
    await page.addInitScript(() => {
      try {
        if (!localStorage.getItem('kds.v3.app.settings')) {
          localStorage.setItem('kds.v3.app.settings', JSON.stringify({ lines: 1 }));
        }
      } catch {
        /* ignore */
      }
    });
    await openTable(page, 'p925');

    const row = tableCard(page, 'p925').locator('.wk-row', { hasText: LONGER_NAME });
    const M = await settledMetrics(row);
    expect(M.lines, '旧 lines:1 用户升级后也应是自动折行（两行），不再单行省略').toBe(2);
    expect(M.bSW).toBeLessThanOrEqual(M.bCW + 1);
    expect(M.bSH).toBeLessThanOrEqual(M.bCH + 1);

    // 设置页：桌台卡菜名 = 自动（默认高亮）
    await page.locator('.wk-rail-item[data-v="settings"]').click();
    await expect(page.locator('[data-act="set:lines"][data-v="自动"]')).toHaveClass(/\bon\b/);
    await expect(page.locator('[data-act="set:lines"][data-v="单行省略"]')).not.toHaveClass(/\bon\b/);
    // 切到单行省略仍可用（写回 single → 折行消失，走单行省略）
    await page.locator('[data-act="set:lines"][data-v="单行省略"]').click();
    await expect(page.locator('[data-act="set:lines"][data-v="单行省略"]')).toHaveClass(/\bon\b/);
    await page.locator('.setpg-back').click();
    await setSearch(page, 'p925');
    await expect
      .poll(async () => await page.evaluate(() => document.documentElement.dataset.lines))
      .toBe('single');
  });
});
