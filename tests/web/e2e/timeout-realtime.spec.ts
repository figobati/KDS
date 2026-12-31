import { test, expect } from './helpers/fixtures';
import { cancelOrderOnPos, dbNow, dbRun, reloadBoardProjection } from './helpers/admin';
import { DISH } from './helpers/ids';
import { createOrder, openBoard, setSearch, syncTable, tableCard } from './helpers/pos';

/**
 * 作业屏行底色 · 超时判定实时化（t_73460897）。
 *
 * 服务端 ActiveItems / Poll 按请求时刻重算 IsTimeout / IsWarn（WarnRatio=StoreConfig 0.8），
 * 前端 toneOf 只信服务端字段，不再用 0.75 自算预警：
 * - 已超时行（> 20′）：class 含 late + hot，行背景 = --tint-timeout（浅红），角标「超时」；
 * - 预警区间行（16′~20′）：class 含 warn（不含 late），行背景 = --tint-warn（浅黄），角标「预警」；
 * - 15.5′（930s）行：0.8×1200=960s 之前，不得进预警（旧前端 0.75=900s 会误报）→ 无 warn / 无 hot，白底。
 *
 * 用例桌台用 DiningTable.Sync 自建（p951–p953），不动种子桌 / 其他 spec 的桌。
 */

const TEST_TABLES = ['p951', 'p952', 'p953'];
const PREP_URL = `/app.html?stage=${encodeURIComponent('待切配')}`;
const createdOrders: string[] = [];

/** 把行的起菜时刻拨到 N 秒前（WaitSeconds = now − LastFireAt，阈值 1200s / WarnRatio 0.8）。 */
function backdateLastFireAt(detailId: string, secondsAgo: number): void {
  const t = new Date(Date.now() - secondsAgo * 1000);
  dbRun('UPDATE OrderDetail SET LastFireAt = ? WHERE DetailId = ?', [dbNow(t), detailId.toUpperCase()]);
}

async function tintRgb(page: import('@playwright/test').Page, varName: string): Promise<string> {
  return page.evaluate((name) => {
    const probe = document.createElement('span');
    probe.style.backgroundColor = `var(${name})`;
    probe.style.display = 'none';
    document.body.appendChild(probe);
    const rgb = getComputedStyle(probe).backgroundColor;
    probe.remove();
    return rgb;
  }, varName);
}

async function rowBg(page: import('@playwright/test').Page, selector: string): Promise<string> {
  return page.locator(selector).first().evaluate((el) => getComputedStyle(el).backgroundColor);
}

test.afterEach(async ({ request }) => {
  while (createdOrders.length > 0) {
    const posOrderNo = createdOrders.pop()!;
    await cancelOrderOnPos(request, posOrderNo);
  }
});

test.describe('作业屏超时实时判定（t_73460897）', () => {
  test.beforeAll(async ({ request }) => {
    for (const code of TEST_TABLES) {
      await syncTable(request, code);
    }
  });

  test('T1 已超时（25′ > 20′）：行 class 含 late/hot、背景 = --tint-timeout 浅红、角标「超时」', async ({
    page,
    request,
  }) => {
    const order = await createOrder(request, 'p951', [
      { ItemCode: DISH.kungpao.ItemCode, DishName: DISH.kungpao.DishName, Qty: 1 },
    ]);
    createdOrders.push(order.posOrderNo);
    backdateLastFireAt(order.detailIds[0], 25 * 60);
    await reloadBoardProjection(request);

    // 服务端契约：IsTimeout=true 且 IsWarn=true（两公式各自独立，超时优先展示）
    const res = await request.get(
      `/api/Terminal/2cc4e7cb-dc62-5a7b-80ee-d6242bca3f9a/ActiveItems`,
    );
    const body = (await res.json()) as { Details: Array<Record<string, unknown>> };
    const detail = body.Details.find(
      (d) => String(d.DetailId).toUpperCase() === order.detailIds[0].toUpperCase(),
    );
    expect(detail, 'ActiveItems 应包含本行').toBeTruthy();
    expect(detail!.IsTimeout, '超过 1200s 阈值 IsTimeout 必须为 true').toBe(true);
    expect(detail!.IsWarn).toBe(true);
    expect(String(detail!.DetailId)).toBeTruthy();

    await openBoard(page, PREP_URL);
    await setSearch(page, 'p951');
    const card = tableCard(page, 'p951');
    await expect(card).toBeVisible();

    const row = card.locator('.wk-row').first();
    await expect(row).toHaveClass(/\blate\b/);
    await expect(row).toHaveClass(/\bhot\b/);
    await expect(row).not.toHaveClass(/\bwarn\b/);
    await expect(row.locator('.bdg-late')).toHaveText('超时');

    const expected = await tintRgb(page, '--tint-timeout');
    expect(expected, '--tint-timeout 应为浅红 #FDEBEC').toBe('rgb(253, 235, 236)');
    await expect
      .poll(async () => rowBg(page, '#cards .wk-card.v2card[data-v="p951"] .wk-row'), {
        message: '超时行背景应为 --tint-timeout 浅红（不是预警浅黄）',
      })
      .toBe(expected);
  });

  test('T2 预警区间（17′ ∈ [16′，20′]）：class warn、背景 = --tint-warn 浅黄、角标「预警」', async ({
    page,
    request,
  }) => {
    const order = await createOrder(request, 'p952', [
      { ItemCode: DISH.cauliflower.ItemCode, DishName: DISH.cauliflower.DishName, Qty: 1 },
    ]);
    createdOrders.push(order.posOrderNo);
    backdateLastFireAt(order.detailIds[0], 17 * 60);
    await reloadBoardProjection(request);

    await openBoard(page, PREP_URL);
    await setSearch(page, 'p952');
    const card = tableCard(page, 'p952');
    await expect(card).toBeVisible();

    const row = card.locator('.wk-row').first();
    await expect(row).toHaveClass(/\bwarn\b/);
    await expect(row).not.toHaveClass(/\blate\b/);
    await expect(row).not.toHaveClass(/\bhot\b/);
    await expect(row.locator('.bdg-warn')).toHaveText('预警');

    const expected = await tintRgb(page, '--tint-warn');
    expect(expected, '--tint-warn 应为浅黄 #FFF6E4').toBe('rgb(255, 246, 228)');
    await expect
      .poll(async () => rowBg(page, '#cards .wk-card.v2card[data-v="p952"] .wk-row'), {
        message: '预警行背景应为 --tint-warn 浅黄',
      })
      .toBe(expected);
  });

  test('T3 未到 0.8×阈值（15.5′ = 930s < 960s）：不得进预警（旧前端 0.75=900s 会误报）', async ({
    page,
    request,
  }) => {
    const order = await createOrder(request, 'p953', [
      { ItemCode: DISH.kungpao.ItemCode, DishName: DISH.kungpao.DishName, Qty: 1 },
    ]);
    createdOrders.push(order.posOrderNo);
    backdateLastFireAt(order.detailIds[0], 930);
    await reloadBoardProjection(request);

    // 服务端：WarnRatio=0.8 → 960s 才预警；930s 不得预警
    const res = await request.get(
      `/api/Terminal/2cc4e7cb-dc62-5a7b-80ee-d6242bca3f9a/ActiveItems`,
    );
    const body = (await res.json()) as { Details: Array<Record<string, unknown>> };
    const detail = body.Details.find(
      (d) => String(d.DetailId).toUpperCase() === order.detailIds[0].toUpperCase(),
    );
    expect(detail).toBeTruthy();
    expect(detail!.IsWarn, '930s < 1200×0.8=960s，IsWarn 必须为 false').toBe(false);
    expect(detail!.IsTimeout).toBe(false);

    await openBoard(page, PREP_URL);
    await setSearch(page, 'p953');
    const card = tableCard(page, 'p953');
    await expect(card).toBeVisible();

    const row = card.locator('.wk-row').first();
    await expect(row).not.toHaveClass(/\bwarn\b/);
    await expect(row).not.toHaveClass(/\blate\b/);
    await expect(row).not.toHaveClass(/\bhot\b/);
    await expect(row.locator('.bdg-warn, .bdg-late')).toHaveCount(0);
  });
});
