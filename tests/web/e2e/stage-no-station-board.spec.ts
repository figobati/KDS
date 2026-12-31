import { randomUUID } from 'node:crypto';
import { APIRequestContext, Page } from '@playwright/test';
import { HOST_BASE_URL } from '../support/env';
import { test, expect } from './helpers/fixtures';
import { cancelOrderOnPos } from './helpers/admin';
import { DISH, STORE_ID, TERMINAL_ID } from './helpers/ids';
import {
  createOrder,
  isoWithOffset,
  openBoard,
  selectTable,
  setSearch,
  syncTable,
  tableCard,
} from './helpers/pos';

/**
 * STAGE_NO_STATION 有痕降级 · 卡C（t_6edc827c）：作业屏行级角标「未配档口」+ 划单后 toast + 六语。
 *
 * 依据 docs/Design/stage-no-station-degradation.md §3 D4 / §4.2-4.4 / §9.6：
 * - 事前角标：DetailRowDto.Warnings 含 STAGE_NO_STATION → 行上角标「未配档口」+ 悬浮说明；
 * - 事后 toast：BumpResponse.Warnings 含 STAGE_NO_STATION → toast 告知「已直接完成（未经过档口）」并点明【我的划单记录】；
 * - 客户端不自算：只读服务端 Warnings（测试用 route intercept 在真响应上补 Warnings，其余字段全走真服务端）。
 *
 * 用例桌台用 DiningTable.Sync 自建（p971–p973），不动种子桌 / 其他 spec 的桌。
 */

const TEST_TABLES = ['p971', 'p972', 'p973'];
const PREP_URL = `/app.html?stage=${encodeURIComponent('待切配')}`;
const NO_STATION = 'STAGE_NO_STATION';
const BADGE_TEXT = '未配档口';
const BADGE_HINT = '该品项未配置档口：划单将直接完成，不经过任何档口屏';
const TOAST_TPL = '『{name}』未配档口，已直接完成（未经过档口）· 可在【我的划单记录】撤销';

const createdOrders: string[] = [];

test.afterEach(async ({ request }) => {
  while (createdOrders.length > 0) {
    const posOrderNo = createdOrders.pop()!;
    await cancelOrderOnPos(request, posOrderNo);
  }
});

/** 真服务端响应转发后，给指定菜名的行补上 Warnings:["STAGE_NO_STATION"]（ActiveItems / Poll 增量同一口径）。 */
async function injectRowWarnings(page: Page, dishNames: string[]): Promise<void> {
  const patch = (details: unknown): void => {
    if (!Array.isArray(details)) {
      return;
    }
    for (const d of details as Array<Record<string, unknown>>) {
      if (d && dishNames.includes(String(d.DishName))) {
        d.Warnings = [NO_STATION];
      } else if (d) {
        d.Warnings = [];
      }
    }
  };
  await page.route('**/api/Terminal/*/ActiveItems*', async (route) => {
    const response = await route.fetch();
    const body = (await response.json()) as { Details?: unknown };
    patch(body.Details);
    await route.fulfill({ response, json: body });
  });
  await page.route('**/api/Terminal/*/Poll*', async (route) => {
    const response = await route.fetch();
    const body = (await response.json()) as { UpsertDetails?: unknown };
    patch(body.UpsertDetails);
    await route.fulfill({ response, json: body });
  });
}

/** 真服务端 Bump 成功后，给指定 DetailId 的响应补上 Warnings:["STAGE_NO_STATION"]。 */
async function injectBumpWarnings(page: Page, detailIds: string[]): Promise<void> {
  const ids = new Set(detailIds.map((x) => x.toLowerCase()));
  await page.route('**/api/Terminal/*/Bump', async (route) => {
    const reqBody = (route.request().postDataJSON() || {}) as { DetailId?: string };
    const response = await route.fetch();
    const body = (await response.json()) as Record<string, unknown>;
    if (body && body.ErrorCode === 'OK' && reqBody.DetailId && ids.has(String(reqBody.DetailId).toLowerCase())) {
      body.Warnings = [NO_STATION];
    }
    await route.fulfill({ response, json: body });
  });
}

function rowOf(card: ReturnType<typeof tableCard>, dishName: string) {
  return card.locator('.wk-row').filter({ has: card.page().locator('b', { hasText: dishName }) });
}

/**
 * 经 Menu.Sync 建一个「无档口」品项：品类 TypeCode=NS 不在任何启用档口的 IncludeTypeIds 里，
 * 7 个种子档口都不会命中它 → 真后端会在这行上带 STAGE_NO_STATION（卡A 已并入 main）。
 */
async function syncUnmatchedDish(
  request: APIRequestContext,
  itemCode: string,
  dishName: string,
): Promise<void> {
  const event = {
    EventId: randomUUID(),
    EventType: 'Menu.Sync',
    PosSource: 'SelfPos01',
    StoreId: STORE_ID,
    Timestamp: isoWithOffset(),
    ProtocolVersion: '1.0',
    Payload: {
      Items: [{ ItemCode: itemCode, ItemName: { 'zh-CN': dishName }, TypeCode: 'NS', IsEnabled: true }],
    },
  };
  const response = await request.post(`${HOST_BASE_URL}/api/Pos/Events`, { data: event });
  const body = (await response.json()) as { ErrorCode?: string; ErrorMessage?: string };
  expect(response.status(), `Menu.Sync 失败：${JSON.stringify(body)}`).toBe(200);
  expect(body.ErrorCode, `Menu.Sync 失败：${JSON.stringify(body)}`).toBe('OK');
}

test.describe('STAGE_NO_STATION 屏端有痕降级（t_6edc827c）', () => {
  test.beforeAll(async ({ request }) => {
    for (const code of TEST_TABLES) {
      await syncTable(request, code);
    }
  });

  test('T1 行级角标：带码行出「未配档口」+ 悬浮说明，正常行无角标；右栏明细同源', async ({
    page,
    request,
  }) => {
    const order = await createOrder(request, 'p971', [
      { ItemCode: DISH.kungpao.ItemCode, DishName: DISH.kungpao.DishName, Qty: 1 },
      { ItemCode: DISH.cauliflower.ItemCode, DishName: DISH.cauliflower.DishName, Qty: 1 },
    ]);
    createdOrders.push(order.posOrderNo);

    await injectRowWarnings(page, [DISH.kungpao.DishName]);
    await openBoard(page, PREP_URL);
    await setSearch(page, 'p971');

    const card = tableCard(page, 'p971');
    await expect(card.locator('.wk-row')).toHaveCount(2);

    const flagged = rowOf(card, DISH.kungpao.DishName);
    await expect(flagged).toHaveCount(1);
    const badge = flagged.locator('.bdg-nostation');
    await expect(badge).toHaveCount(1);
    await expect(badge).toHaveText(BADGE_TEXT);
    await expect(badge).toHaveAttribute('title', BADGE_HINT);

    const normal = rowOf(card, DISH.cauliflower.DishName);
    await expect(normal).toHaveCount(1);
    await expect(normal.locator('.bdg-nostation')).toHaveCount(0);

    // 右栏明细同一份行数据（不是第二套判定）
    await selectTable(page, 'p971');
    const drow = page.locator('.wk-detail .wk-drow.tpickable');
    await expect(drow).toHaveCount(2);
    // data-v = DetailId（大小写以页面下发串为准，属性选择器加 i 标志忽略大小写）
    const flaggedRail = page.locator(`.wk-detail .wk-drow[data-v="${order.detailIds[0]}" i]`);
    await expect(flaggedRail.locator('.bdg-nostation')).toHaveCount(1);
    await expect(flaggedRail.locator('.bdg-nostation')).toHaveAttribute('title', BADGE_HINT);
    const normalRail = page.locator(`.wk-detail .wk-drow[data-v="${order.detailIds[1]}" i]`);
    await expect(normalRail.locator('.bdg-nostation')).toHaveCount(0);
  });

  test('T2 单行划单带码：toast「已直接完成（未经过档口）」+ 点明【我的划单记录】', async ({
    page,
    request,
  }) => {
    const order = await createOrder(request, 'p972', [
      { ItemCode: DISH.kungpao.ItemCode, DishName: DISH.kungpao.DishName, Qty: 1 },
    ]);
    createdOrders.push(order.posOrderNo);

    await injectRowWarnings(page, [DISH.kungpao.DishName]);
    await injectBumpWarnings(page, [order.detailIds[0]]);
    await openBoard(page, PREP_URL);
    await setSearch(page, 'p972');

    const card = tableCard(page, 'p972');
    await expect(card.locator('.wk-row')).toHaveCount(1);
    await expect(card.locator('.wk-row .bdg-nostation')).toHaveText(BADGE_TEXT);

    await card.locator('.wk-row').first().click();

    const toast = page.locator('.wk-toast');
    await expect(toast).toBeVisible();
    await expect(toast).toContainText(
      `『${DISH.kungpao.DishName}』未配档口，已直接完成（未经过档口）· 可在【我的划单记录】撤销`,
    );
    await expect(toast).toHaveClass(/\bwk-toast\b/);
    await expect(toast).not.toHaveClass(/\bbad\b/);
    // 补救入口照旧可点（撤回按钮仍在）
    await expect(toast.locator('.wk-toast-undo')).toHaveCount(1);
  });

  test('T3 划单无码：不出现降级 toast，走既有成功提示', async ({ page, request }) => {
    const order = await createOrder(request, 'p973', [
      { ItemCode: DISH.cauliflower.ItemCode, DishName: DISH.cauliflower.DishName, Qty: 1 },
    ]);
    createdOrders.push(order.posOrderNo);

    await openBoard(page, PREP_URL);
    await setSearch(page, 'p973');

    const card = tableCard(page, 'p973');
    await expect(card.locator('.wk-row')).toHaveCount(1);
    await expect(card.locator('.bdg-nostation')).toHaveCount(0);

    await card.locator('.wk-row').first().click();

    const toast = page.locator('.wk-toast');
    await expect(toast).toBeVisible();
    await expect(toast).not.toContainText(BADGE_TEXT);
    await expect(toast).not.toContainText('未经过档口');
    await expect(toast).not.toContainText('我的划单记录');
    await expect(toast).toContainText(DISH.cauliflower.DishName);
  });

  test('T4 整桌划（混批）：只对带码的行提示，不整批红、不当失败', async ({ page, request }) => {
    const order = await createOrder(request, 'p971', [
      { ItemCode: DISH.kungpao.ItemCode, DishName: DISH.kungpao.DishName, Qty: 1 },
      { ItemCode: DISH.cauliflower.ItemCode, DishName: DISH.cauliflower.DishName, Qty: 1 },
    ]);
    createdOrders.push(order.posOrderNo);

    await injectRowWarnings(page, [DISH.kungpao.DishName]);
    await injectBumpWarnings(page, [order.detailIds[0]]);
    await openBoard(page, PREP_URL);
    await setSearch(page, 'p971');

    const card = tableCard(page, 'p971');
    await expect(card.locator('.wk-row')).toHaveCount(2);

    // 卡尾【划菜】= 整桌划：两行顺序各发一笔 Bump，只有宫保鸡丁带码
    await card.locator('.wk-bump').click();

    const toast = page.locator('.wk-toast');
    await expect(toast).toBeVisible();
    await expect(toast).toContainText(
      `『${DISH.kungpao.DishName}』未配档口，已直接完成（未经过档口）· 可在【我的划单记录】撤销`,
    );
    await expect(toast).not.toContainText('失败');
    await expect(toast).not.toContainText(DISH.cauliflower.DishName);
    await expect(toast).not.toHaveClass(/\bbad\b/);
  });

  test('T6 真后端（不拦截）：无档口品项 → ActiveItems 行带 Warnings、Bump 真带码 → 角标 + toast', async ({
    page,
    request,
  }) => {
    const stamp = Date.now();
    const itemCode = `d_nostation_${stamp}`;
    const dishName = `无档口菜${stamp % 10000}`;
    await syncUnmatchedDish(request, itemCode, dishName);
    const order = await createOrder(request, 'p973', [{ ItemCode: itemCode, DishName: dishName, Qty: 1 }]);
    createdOrders.push(order.posOrderNo);

    // 服务端契约自证：真 ActiveItems 这一行 Warnings=["STAGE_NO_STATION"]
    const activeRes = await request.get(`/api/Terminal/${TERMINAL_ID}/ActiveItems`);
    const active = (await activeRes.json()) as { Details?: Array<Record<string, unknown>> };
    const serverRow = (active.Details || []).find((d) => String(d.DishName) === dishName);
    expect(serverRow, 'ActiveItems 应包含无档口行').toBeTruthy();
    expect(serverRow!.Warnings, '真后端应给无档口行带 STAGE_NO_STATION').toEqual([NO_STATION]);

    await openBoard(page, PREP_URL);
    await setSearch(page, 'p973');
    const card = tableCard(page, 'p973');
    const target = rowOf(card, dishName);
    await expect(target).toHaveCount(1);
    await expect(target.locator('.bdg-nostation')).toHaveText(BADGE_TEXT);
    await expect(target.locator('.bdg-nostation')).toHaveAttribute('title', BADGE_HINT);

    // 点行划单（Qty=1 → 划满）：真 Bump 返回 Warnings=["STAGE_NO_STATION"]
    const bumpPromise = page.waitForResponse(
      (res) => res.request().method() === 'POST' && res.url().includes('/Bump'),
    );
    await target.click();
    const bumpBody = (await (await bumpPromise).json()) as { ErrorCode?: string; Warnings?: string[] };
    expect(bumpBody.ErrorCode, '划单仍应 200 OK（降级不是失败）').toBe('OK');
    expect(bumpBody.Warnings, '真后端 BumpResponse 应带 STAGE_NO_STATION').toEqual([NO_STATION]);

    const toast = page.locator('.wk-toast');
    await expect(toast).toBeVisible();
    await expect(toast).toContainText(
      `『${dishName}』未配档口，已直接完成（未经过档口）· 可在【我的划单记录】撤销`,
    );
  });

  test('T5 六语：3 条新增 key 在 yue/en/de/ru/ar 全部有译文，拉丁语系不含顿号', async ({
    page,
    request,
  }) => {
    const order = await createOrder(request, 'p972', [
      { ItemCode: DISH.kungpao.ItemCode, DishName: DISH.kungpao.DishName, Qty: 1 },
    ]);
    createdOrders.push(order.posOrderNo);

    await openBoard(page, PREP_URL);

    const report = await page.evaluate(
      (keys: string[]) => {
        const tr = (window as unknown as { KDSText: (zh: string, lang: string) => string | null }).KDSText;
        const langs = ['yue', 'en', 'de', 'ru', 'ar'];
        const out: Record<string, Record<string, string | null>> = {};
        for (const k of keys) {
          out[k] = {};
          for (const l of langs) {
            out[k][l] = tr(k, l);
          }
        }
        return out;
      },
      [BADGE_TEXT, BADGE_HINT, TOAST_TPL],
    );

    for (const key of [BADGE_TEXT, BADGE_HINT, TOAST_TPL]) {
      for (const lang of ['yue', 'en', 'de', 'ru', 'ar']) {
        const v = report[key][lang];
        expect(v, `${lang} 缺译文：${key}`).toBeTruthy();
        expect(v, `${lang} 译文与中文 key 相同：${key}`).not.toBe(key);
        if (lang === 'en' || lang === 'de' || lang === 'ru') {
          expect(String(v), `拉丁语系不得用顿号：${lang} ${key}`).not.toContain('、');
        }
      }
      // toast 模板必须保留 {name} 占位（appTr 回填菜名）
      if (key === TOAST_TPL) {
        for (const lang of ['yue', 'en', 'de', 'ru', 'ar']) {
          expect(String(report[key][lang]), `${lang} toast 模板丢占位`).toContain('{name}');
        }
      }
    }
  });
});
