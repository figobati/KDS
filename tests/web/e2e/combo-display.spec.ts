import type { APIRequestContext, Locator } from '@playwright/test';
import { test, expect } from './helpers/fixtures';
import { cancelOrderOnPos, dbNow, dbRun, reloadBoardProjection } from './helpers/admin';
import { DISH } from './helpers/ids';
import {
  createOrder,
  fetchActiveDetails,
  openBoard,
  setSearch,
  syncDish,
  syncTable,
  tableCard,
} from './helpers/pos';

/**
 * 作业屏套餐显示（PRD D17 / 03 §2.12.2 / 08 §10.5.1，t_043b0335；PM 裁定 2026-12-31 以现行 PRD v7.3 为准）。
 *
 * - 行标注：`〔{ComboName}〕`，不显示 `{ComboSeq}/{ComboItemTotal}` 序号、不做单套餐简化；小号灰字、不用彩色标签；
 * - `ComboName` 为空不显示标注（不回退成泛指的「套餐」），不留空白占位；
 * - 同一 `ComboNo` 子项相邻、按 `ComboSeq` 升序；套餐组之间按组内最小等待时长（倒序）；
 * - 菜品模式 · 合并形态：`Merge_ComboAndNormal` 开 → 合并卡显示「含套餐 N 份」聚合标签；
 *   关 → 套餐子项单独成卡、卡片标题带套餐名；
 * - 卡头套餐摘要：v7.3 已取消，不做（断言卡头没有套餐摘要行）。
 *
 * 用例桌台用 DiningTable.Sync 自建（p981–p983），不动种子桌 / 其他 spec 的桌。
 */

const T1 = 'p981';
const T2 = 'p982';
const T3 = 'p983';
const SEARCH1 = 'p981';
const SEARCH2 = 'p982';
const SEARCH3 = 'p983';
const PREP_URL = `/app.html?stage=${encodeURIComponent('待切配')}`;
/** 套餐品类测试菜（只在 T2 当「普通行」用，避开种子 4 道菜重名）。 */
const NORMAL_DISH = { ItemCode: 'd_p98cucumber', DishName: '凉拌黄瓜' } as const;
const TERMINAL_CODE = 'SCR-ALL-01';

const createdOrders: string[] = [];

test.afterEach(async ({ request }) => {
  while (createdOrders.length > 0) {
    const posOrderNo = createdOrders.pop()!;
    await cancelOrderOnPos(request, posOrderNo);
  }
});

/** 把某行等待时长拨到 N 分钟前（WaitSeconds = now − (LastFireAt ?? ProducedAt)）。 */
function backdateWaitMinutes(detailId: string, minutesAgo: number): void {
  const t = new Date(Date.now() - minutesAgo * 60 * 1000);
  dbRun('UPDATE OrderDetail SET ProducedAt = ?, LastFireAt = NULL WHERE DetailId = ?', [
    dbNow(t),
    detailId.toUpperCase(),
  ]);
}

/** 切 TerminalConfig.Merge_ComboAndNormal（真表 + 触发投影重载）。 */
async function setMergeComboAndNormal(request: APIRequestContext, on: boolean): Promise<void> {
  dbRun('UPDATE TerminalConfig SET Merge_ComboAndNormal = ? WHERE TerminalCode = ?', [
    on ? 1 : 0,
    TERMINAL_CODE,
  ]);
  await reloadBoardProjection(request);
}

function rowOf(card: Locator, dishName: string): Locator {
  return card.locator('.wk-row').filter({ has: card.page().locator('b', { hasText: dishName }) });
}

/** 读一张桌台卡的全部菜行（跨卡内分页；卡内分页按钮无 disabled 态，按页码 `pg/total` 判到底）。 */
async function cardRowsAll(card: Locator): Promise<Array<{ name: string; combo: string }>> {
  const out: Array<{ name: string; combo: string }> = [];
  for (let guard = 0; guard < 12; guard++) {
    const rows = card.locator('.wk-row');
    const n = await rows.count();
    for (let i = 0; i < n; i++) {
      const row = rows.nth(i);
      const name = (await row.locator('.ln b').first().innerText()).trim();
      const comboEl = row.locator('.wk-combo');
      const combo = (await comboEl.count()) > 0 ? (await comboEl.first().innerText()).trim() : '';
      out.push({ name, combo });
    }
    if (n === 0) {
      break;
    }
    const pgEl = card.locator('.wk-card-pgno');
    if ((await pgEl.count()) === 0) {
      break;
    }
    const m = /^(\d+)\s*\/\s*(\d+)$/.exec((await pgEl.first().innerText()).trim());
    if (!m || Number(m[1]) >= Number(m[2])) {
      break;
    }
    const next = Number(m[1]) + 1;
    await card.locator('.wk-card-pg[data-dir="1"]').first().click();
    await expect(pgEl.first()).toHaveText(new RegExp(`^${next}\\s*/`));
  }
  return out;
}

function mcard(page: Parameters<typeof tableCard>[0], dishName: string): Locator {
  return page.locator(`#cards .wk-card.mcard[aria-label="${dishName}"]`);
}

/** 归一化「含套餐 N 份」标签文案（去空白后逐字比较）。 */
async function comboTagText(card: Locator): Promise<string> {
  const tag = card.locator('.mtag.combo');
  if ((await tag.count()) === 0) {
    return '';
  }
  return (await tag.first().innerText()).replace(/\s+/g, '');
}

test.describe('作业屏套餐显示（t_043b0335）', () => {
  test.beforeAll(async ({ request }) => {
    for (const code of [T1, T2, T3]) {
      await syncTable(request, code);
    }
    await syncDish(request, { ItemCode: NORMAL_DISH.ItemCode, DishName: NORMAL_DISH.DishName });
  });

  test('C1 行标注：〔套餐名〕小号灰字无序号；ComboName 空不标注；普通行无标注；卡头无套餐摘要', async ({
    page,
    request,
  }) => {
    // 每张卡 ≤2 行（1366×768 每卡每页约 2 行），避免卡内翻页影响逐行断言
    const comboOrder = await createOrder(request, T1, [
      {
        ItemCode: DISH.waterfish.ItemCode,
        DishName: DISH.waterfish.DishName,
        Qty: 2,
        IsComboItem: true,
        ComboNo: 'P981-C1',
        ComboName: '双人商务餐',
        ComboSeq: 1,
        ComboItemTotal: 2,
      },
      {
        ItemCode: DISH.cauliflower.ItemCode,
        DishName: DISH.cauliflower.DishName,
        Qty: 2,
        IsComboItem: true,
        ComboNo: 'P981-C1',
        ComboName: '双人商务餐',
        ComboSeq: 2,
        ComboItemTotal: 2,
      },
    ]);
    createdOrders.push(comboOrder.posOrderNo);

    const normalOrder = await createOrder(request, T2, [
      { ItemCode: DISH.kungpao.ItemCode, DishName: DISH.kungpao.DishName, Qty: 1 },
    ]);
    createdOrders.push(normalOrder.posOrderNo);

    // 套餐子项但 ComboName 空：不显示标注（不回退成泛指「套餐」），不留空白占位
    const namelessOrder = await createOrder(request, T3, [
      {
        ItemCode: DISH.steambass.ItemCode,
        DishName: DISH.steambass.DishName,
        Qty: 1,
        IsComboItem: true,
        ComboNo: 'P981-C2',
        ComboSeq: 1,
        ComboItemTotal: 1,
      },
    ]);
    createdOrders.push(namelessOrder.posOrderNo);

    await openBoard(page, PREP_URL);

    // 1) 套餐子项卡（T1）：菜名后追加〔双人商务餐〕小号灰字标注；不显示 1/2 序号
    await setSearch(page, SEARCH1);
    const comboCard = tableCard(page, T1);
    await expect(comboCard.locator('.wk-row')).toHaveCount(2);
    for (const dishName of [DISH.waterfish.DishName, DISH.cauliflower.DishName]) {
      const combo = rowOf(comboCard, dishName).locator('.wk-combo');
      await expect(combo).toHaveText('〔双人商务餐〕');
      const comboText = await combo.innerText();
      expect(comboText, '标注只含套餐名，不含序号').not.toMatch(/\d/);
      expect(comboText).not.toContain('/');
      expect(comboText).not.toContain('套餐 ');

      // 样式：小号灰字，不用彩色标签（无底色、字号小于菜名、颜色区别于菜名）
      const style = await combo.evaluate((el) => {
        const cs = getComputedStyle(el);
        const name = el.closest('.ln')?.querySelector('b') ?? el.parentElement?.querySelector('b');
        const ns = name ? getComputedStyle(name) : null;
        return {
          fontSize: parseFloat(cs.fontSize),
          nameFontSize: ns ? parseFloat(ns.fontSize) : 0,
          color: cs.color,
          nameColor: ns ? ns.color : '',
          background: cs.backgroundColor,
        };
      });
      expect(style.fontSize, '标注字号小于菜名').toBeLessThan(style.nameFontSize);
      expect(style.color, '标注颜色区别于菜名（灰字）').not.toBe(style.nameColor);
      expect(['transparent', 'rgba(0, 0, 0, 0)']).toContain(style.background);
    }
    // 卡头套餐摘要（v7.3 取消）：整张卡没有套餐摘要行
    expect(await comboCard.innerText()).not.toContain('套餐：');

    // 2) 普通行（T2）：无标注
    await setSearch(page, SEARCH2);
    const normalCard = tableCard(page, T2);
    await expect(normalCard.locator('.wk-row')).toHaveCount(1);
    const normalRow = rowOf(normalCard, DISH.kungpao.DishName);
    await expect(normalRow.locator('.wk-combo')).toHaveCount(0);
    expect(await normalRow.innerText()).not.toContain('〔');

    // 3) ComboName 空的套餐子项（T3）：无标注、无「〔〕」空壳、不出现「套餐」
    await setSearch(page, SEARCH3);
    const namelessCard = tableCard(page, T3);
    await expect(namelessCard.locator('.wk-row')).toHaveCount(1);
    const namelessRow = rowOf(namelessCard, DISH.steambass.DishName);
    await expect(namelessRow.locator('.wk-combo')).toHaveCount(0);
    const namelessText = await namelessRow.innerText();
    expect(namelessText).not.toContain('〔');
    expect(namelessText).not.toContain('套餐');
    expect(await namelessCard.innerText()).not.toContain('套餐：');
  });

  test('C2 卡内排序：同 ComboNo 子项相邻 + ComboSeq 升序；套餐组之间按组内最小等待时长排序', async ({
    page,
    request,
  }) => {
    const order = await createOrder(request, T2, [
      { ItemCode: NORMAL_DISH.ItemCode, DishName: NORMAL_DISH.DishName, Qty: 1 },
      {
        ItemCode: DISH.waterfish.ItemCode,
        DishName: DISH.waterfish.DishName,
        Qty: 1,
        IsComboItem: true,
        ComboNo: 'P982-C2',
        ComboName: '双人商务餐',
        ComboSeq: 2,
        ComboItemTotal: 2,
      },
      {
        ItemCode: DISH.steambass.ItemCode,
        DishName: DISH.steambass.DishName,
        Qty: 1,
        IsComboItem: true,
        ComboNo: 'P982-C3',
        ComboName: '三人套餐',
        ComboSeq: 2,
        ComboItemTotal: 2,
      },
      {
        ItemCode: DISH.kungpao.ItemCode,
        DishName: DISH.kungpao.DishName,
        Qty: 1,
        IsComboItem: true,
        ComboNo: 'P982-C2',
        ComboName: '双人商务餐',
        ComboSeq: 1,
        ComboItemTotal: 2,
      },
      {
        ItemCode: DISH.cauliflower.ItemCode,
        DishName: DISH.cauliflower.DishName,
        Qty: 1,
        IsComboItem: true,
        ComboNo: 'P982-C3',
        ComboName: '三人套餐',
        ComboSeq: 1,
        ComboItemTotal: 2,
      },
    ]);
    createdOrders.push(order.posOrderNo);

    // 等待时长：C3（三人套餐）组内最小等待 20 分钟 > C2（双人商务餐）2 分钟；普通行 0 分钟
    backdateWaitMinutes(order.detailIds[2], 20);
    backdateWaitMinutes(order.detailIds[4], 20);
    backdateWaitMinutes(order.detailIds[1], 2);
    backdateWaitMinutes(order.detailIds[3], 2);
    await reloadBoardProjection(request);

    await openBoard(page, PREP_URL);
    await setSearch(page, SEARCH2);

    const card = tableCard(page, T2);
    await expect(card.locator('.wk-row').first()).toBeVisible();
    const rows = await cardRowsAll(card);

    // 期望顺序：普通行保持原位；C3 块（等待更久，排前）整体相邻 + ComboSeq 1→2；C2 块同理
    expect(
      rows.map((r) => r.name),
      '套餐组相邻 + ComboSeq 升序（干锅花菜=1 在 清蒸鲈鱼=2 前；宫保鸡丁=1 在水煮鱼=2 前）+ 组间按组内最小等待倒序',
    ).toEqual([
      NORMAL_DISH.DishName,
      DISH.cauliflower.DishName,
      DISH.steambass.DishName,
      DISH.kungpao.DishName,
      DISH.waterfish.DishName,
    ]);
    expect(rows.map((r) => r.combo)).toEqual([
      '',
      '〔三人套餐〕',
      '〔三人套餐〕',
      '〔双人商务餐〕',
      '〔双人商务餐〕',
    ]);
    // 同 ComboNo 子项相邻（块内下标连续）
    expect(rows.findIndex((r) => r.name === DISH.cauliflower.DishName) + 1).toBe(
      rows.findIndex((r) => r.name === DISH.steambass.DishName),
    );
    expect(rows.findIndex((r) => r.name === DISH.kungpao.DishName) + 1).toBe(
      rows.findIndex((r) => r.name === DISH.waterfish.DishName),
    );
  });

  test('C3 合并形态（Merge_ComboAndNormal 开）：合并卡显示「含套餐 N 份」聚合标签；套餐子项行内标注', async ({
    page,
    request,
  }) => {
    const order = await createOrder(request, T3, [
      { ItemCode: DISH.kungpao.ItemCode, DishName: DISH.kungpao.DishName, Qty: 2 },
      {
        ItemCode: DISH.kungpao.ItemCode,
        DishName: DISH.kungpao.DishName,
        Qty: 2,
        IsComboItem: true,
        ComboNo: 'P983-C1',
        ComboName: '双人商务餐',
        ComboSeq: 1,
        ComboItemTotal: 2,
      },
      {
        ItemCode: DISH.waterfish.ItemCode,
        DishName: DISH.waterfish.DishName,
        Qty: 2,
        IsComboItem: true,
        ComboNo: 'P983-C1',
        ComboName: '双人商务餐',
        ComboSeq: 2,
        ComboItemTotal: 2,
      },
      { ItemCode: DISH.cauliflower.ItemCode, DishName: DISH.cauliflower.DishName, Qty: 1 },
    ]);
    createdOrders.push(order.posOrderNo);

    // 服务端下发的 MergeKey 是「现成 Merge 标记」：开 Merge_ComboAndNormal 时 c 段为空
    const details = await fetchActiveDetails(request);
    const comboDetail = details.find((d) => d.ComboNo === 'P983-C1' && d.DishName === DISH.waterfish.DishName);
    expect(comboDetail?.IsComboItem, '服务端下发 IsComboItem').toBe(true);
    expect(comboDetail?.ComboName, '服务端按主语言解析 ComboName').toBe('双人商务餐');
    expect(comboDetail?.ComboSeq).toBe(2);
    expect(comboDetail?.MergeKey, 'Merge_ComboAndNormal 开时 c 段为空').toMatch(/\|c=\|/);

    await openBoard(page, PREP_URL);
    await page.locator('[data-act="view"][data-v="merge"]').click();
    await setSearch(page, SEARCH3);

    // 合并卡：宫保鸡丁（普通 2 份 + 套餐 2 份）→ 显示「含套餐 2 份」
    const merged = mcard(page, DISH.kungpao.DishName);
    await expect(merged).toHaveCount(1);
    expect(await comboTagText(merged)).toBe('含套餐2份');

    // 纯套餐卡的合并形态同样带「含套餐 N 份」
    const waterfish = mcard(page, DISH.waterfish.DishName);
    await expect(waterfish).toHaveCount(1);
    expect(await comboTagText(waterfish)).toBe('含套餐2份');

    // 普通卡（无套餐子项）不带该标签
    const plain = mcard(page, DISH.cauliflower.DishName);
    await expect(plain).toHaveCount(1);
    await expect(plain.locator('.mtag.combo')).toHaveCount(0);

    // 右栏明细（合并卡逐桌明细）：套餐子项行内带〔双人商务餐〕标注
    await waterfish.click();
    const railCombo = page.locator('.wk-detail .mrd-row .mrd-nm .wk-combo');
    await expect(railCombo).toHaveCount(1);
    await expect(railCombo).toHaveText('〔双人商务餐〕');
  });

  test('C4 合并形态（Merge_ComboAndNormal 关）：套餐子项单独成卡、卡片标题带套餐名，不显示「含套餐 N 份」标签', async ({
    page,
    request,
  }) => {
    const order = await createOrder(request, T3, [
      { ItemCode: DISH.kungpao.ItemCode, DishName: DISH.kungpao.DishName, Qty: 2 },
      {
        ItemCode: DISH.kungpao.ItemCode,
        DishName: DISH.kungpao.DishName,
        Qty: 2,
        IsComboItem: true,
        ComboNo: 'P983-C2',
        ComboName: '双人商务餐',
        ComboSeq: 1,
        ComboItemTotal: 2,
      },
      {
        ItemCode: DISH.waterfish.ItemCode,
        DishName: DISH.waterfish.DishName,
        Qty: 2,
        IsComboItem: true,
        ComboNo: 'P983-C2',
        ComboName: '双人商务餐',
        ComboSeq: 2,
        ComboItemTotal: 2,
      },
    ]);
    createdOrders.push(order.posOrderNo);

    try {
      await setMergeComboAndNormal(request, false);

      // 服务端现成 Merge 标记：关 Merge_ComboAndNormal → 套餐子项 c=1、普通行 c=0
      const details = await fetchActiveDetails(request);
      const comboKungpao = details.find(
        (d) => d.DishName === DISH.kungpao.DishName && d.ComboNo === 'P983-C2',
      );
      const normalKungpao = details.find(
        (d) => d.DishName === DISH.kungpao.DishName && !d.ComboNo,
      );
      expect(comboKungpao?.MergeKey, '套餐子项 MergeKey c=1').toMatch(/\|c=1\|/);
      expect(normalKungpao?.MergeKey, '普通行 MergeKey c=0').toMatch(/\|c=0\|/);

      await openBoard(page, PREP_URL);
      await page.locator('[data-act="view"][data-v="merge"]').click();
      await setSearch(page, SEARCH3);

      // 宫保鸡丁：普通卡 + 套餐卡分开两张
      const kungpaoCards = page.locator(`#cards .wk-card.mcard[aria-label="${DISH.kungpao.DishName}"]`);
      await expect(kungpaoCards, '宫保鸡丁普通卡与套餐卡分开').toHaveCount(2);

      const comboCard = kungpaoCards.filter({ has: page.locator('.m-name .wk-combo') });
      const normalCard = kungpaoCards.filter({ hasNot: page.locator('.wk-combo') });
      await expect(comboCard, '含套餐名的卡片 = 套餐子项单独成卡').toHaveCount(1);
      await expect(normalCard, '普通卡不带套餐名').toHaveCount(1);
      await expect(comboCard.locator('.m-name .wk-combo')).toHaveText('〔双人商务餐〕');
      await expect(normalCard.locator('.wk-combo')).toHaveCount(0);
      // 关闭形态不显示「含套餐 N 份」聚合标签
      await expect(comboCard.locator('.mtag.combo')).toHaveCount(0);
      await expect(normalCard.locator('.mtag.combo')).toHaveCount(0);

      // 水煮鱼只有套餐子项一张卡，标题带套餐名
      const waterfishCard = mcard(page, DISH.waterfish.DishName);
      await expect(waterfishCard).toHaveCount(1);
      await expect(waterfishCard.locator('.m-name .wk-combo')).toHaveText('〔双人商务餐〕');
    } finally {
      await setMergeComboAndNormal(request, true);
    }
  });
});
