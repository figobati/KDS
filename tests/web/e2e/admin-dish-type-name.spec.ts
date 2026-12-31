import * as crypto from 'node:crypto';
import { test, expect } from './helpers/fixtures';
import { adminLogin, dbNow, dbRun, ensureAdminAccount, navTo, reloadBoardProjection, STORE_ID } from './helpers/admin';

/**
 * 菜品管理「流程工序」页品类名改为 POS 品项类型名称（t_79e343b6）：
 *   后端 GET /api/Admin/dishes 下发 DishTypeName（DishType.TypeName 主语言解析），
 *   前端 admMapDishes 用 DishTypeName 替换「品类N」，缺名时才回落「品类N」。
 *
 * 用例造一个 POS 同步形态的品类「橙汁」（TypeName 本地化 JSON）+ 24 个品项，
 * 断言左侧品类导航出现真实名、不出现「品类1」，点品类仍能切到对应品项列表（24 项对得上）。
 */

const OWNER = { user: 'e2e_owner_typename', pass: 'E2e#Pass123', role: 'Owner', name: '品类名E2E' };

const TYPE_OJ = '12121212-1212-4121-8121-121212121212';
const TYPE_CODE_OJ = 'TG-E2E-OJ';
const OJ_ITEM_COUNT = 24;

function loc(zh: string, en: string): string {
  const m: Record<string, string> = {};
  m['zh-CN'] = zh;
  m['en-US'] = en;
  return JSON.stringify(m);
}

function cleanupScenario(): void {
  dbRun("DELETE FROM DishItem WHERE ItemCode LIKE 'E2E_OJ_%'");
  dbRun('DELETE FROM DishType WHERE TypeCode = ?', [TYPE_CODE_OJ]);
}

test.describe('菜品管理品类名显示 POS 品项类型名称（t_79e343b6）', () => {
  test.beforeAll(async ({ request }) => {
    ensureAdminAccount(OWNER.user, OWNER.pass, OWNER.role, OWNER.name);
    cleanupScenario();
    const now = dbNow();
    // 模拟 POS 同步来的品类：TypeName 是 LocalizedText JSON（与真实库 DishType.TypeName 同形）
    dbRun(
      'INSERT INTO DishType (Uid,StoreId,TypeCode,TypeName,SortOrder,DefaultStagePath,CreatedAt,CreatedBy,UpdatedAt,UpdatedBy,IsDeleted) VALUES (?,?,?,?,?,?,?,?,?,?,0)',
      [TYPE_OJ, STORE_ID, TYPE_CODE_OJ, loc('橙汁', 'Orange Juice'), 9801, 'Prep,Cook', now, 'e2e', now, 'e2e'],
    );
    for (let i = 1; i <= OJ_ITEM_COUNT; i++) {
      dbRun(
        `INSERT INTO DishItem (Uid,StoreId,ItemCode,ItemName,DishTypeId,SaleMode,QtyStep,Unit,IsEnabled,SortOrder,CreatedAt,CreatedBy,UpdatedAt,UpdatedBy,IsDeleted)
         VALUES (?,?,?,?,?,'ByPiece',1,'杯',1,?,?,?,?,?,0)`,
        [
          crypto.randomUUID().toUpperCase(),
          STORE_ID,
          `E2E_OJ_${String(i).padStart(2, '0')}`,
          loc(`测试橙汁品项${i}`, `Test OJ Item ${i}`),
          TYPE_OJ,
          i,
          now,
          'e2e',
          now,
          'e2e',
        ],
      );
    }
    // 直接写库后触发 Master 重载投影（管理端 GET /api/Admin/dishes 读内存快照）
    await reloadBoardProjection(request);
  });

  test.afterAll(async ({ request }) => {
    cleanupScenario();
    await reloadBoardProjection(request);
  });

  test('T1 左侧品类导航显示 POS 品项类型名：橙汁存在、不出现「品类1」、点橙汁显示 24 项', async ({
    page,
  }) => {
    const dishesResp = page.waitForResponse(
      (r) => r.url().includes('/api/Admin/dishes') && r.status() === 200,
    );
    await adminLogin(page, OWNER.user, OWNER.pass);
    const body = (await (await dishesResp).json()) as {
      Items: Array<{ ItemCode: string; DishTypeId: string | null; DishTypeName: string | null }>;
    };

    // 接口层：橙汁品项下发 DishTypeName=橙汁（不是 JSON 原文、不是空），无品类品项为 null
    const ojItems = body.Items.filter((d) => d.DishTypeId === TYPE_OJ);
    expect(ojItems.length).toBe(OJ_ITEM_COUNT);
    for (const item of ojItems) {
      expect(item.DishTypeName, `${item.ItemCode} 的 DishTypeName`).toBe('橙汁');
    }
    // 种子品类同样带出真实名；无品类品项（DishTypeId=null）→ DishTypeName=null
    expect(body.Items.find((d) => d.ItemCode === 'd_kungpao')?.DishTypeName).toBe('热菜');
    expect(body.Items.filter((d) => d.DishTypeId === null).every((d) => d.DishTypeName === null)).toBe(true);

    await navTo(page, 'dishes');
    const nav = page.locator('.cat-nav');
    await expect(nav).toBeVisible();

    // 真实名出现：造数的橙汁 + 种子品类热菜
    const ojBtn = nav.locator('.cat-btn', { hasText: '橙汁' });
    await expect(ojBtn).toBeVisible();
    await expect(ojBtn.locator('.cnt')).toHaveText(String(OJ_ITEM_COUNT));
    const hotBtn = nav.locator('.cat-btn', { hasText: '热菜' });
    await expect(hotBtn).toBeVisible();
    await expect(hotBtn.locator('.cnt')).toHaveText('4');

    // 不再出现占位名「品类N」
    const navText = await nav.innerText();
    expect(navText).not.toContain('品类1');
    expect(navText).not.toMatch(/品类\d+/);

    // 点橙汁：切到对应品项列表（24 行），标题与品项名正确
    await ojBtn.click();
    await expect(page.locator('.cat-editor-hd strong')).toContainText('橙汁');
    const rows = page.locator('.dish-list .dish-row');
    await expect(rows).toHaveCount(OJ_ITEM_COUNT);
    await expect(rows.first()).toContainText('测试橙汁品项1');

    // 点种子品类热菜：仍切到对应 4 项（搜索/选中逻辑不变）
    await hotBtn.click();
    await expect(page.locator('.cat-editor-hd strong')).toContainText('热菜');
    await expect(page.locator('.dish-list .dish-row')).toHaveCount(4);
    await expect(page.locator('.dish-list')).toContainText('宫保鸡丁');
  });
});
