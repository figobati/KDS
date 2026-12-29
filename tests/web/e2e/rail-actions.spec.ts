import { HOST_BASE_URL } from '../support/env';
import { test, expect } from './helpers/fixtures';
import { DISH, TERMINAL_ID } from './helpers/ids';
import { createOrder, findDetailId, openBoard, selectTable, setSearch } from './helpers/pos';

/**
 * 卡 t_46fd4433：桌台模式右栏明细（勾选 / 部分划弹窗 / 去「催菜」）。
 * 验收点：底部按钮 = 叫号 / 分裂按钮（选中划）/ 部分划、无「催菜」；点明细行进入选中态；
 * 勾 1 行部分划可点；部分划弹窗带数字键盘、校验 0/超剩余、输 2 确定 → POST /Bump Qty=2 → 剩余减少。
 */
test.describe('B 桌台右栏操作 / 部分划（t_46fd4433）', () => {
  test('B1 右栏底部是 叫号 / 分裂按钮(选中划) / 部分划且无「催菜」；点行选中、勾 1 行部分划可点、勾 2 行禁用', async ({
    page,
    request,
  }) => {
    const order = await createOrder(request, 'ka003', [
      { ItemCode: DISH.kungpao.ItemCode, DishName: DISH.kungpao.DishName, Qty: 3 },
      { ItemCode: DISH.cauliflower.ItemCode, DishName: DISH.cauliflower.DishName, Qty: 1 },
      { ItemCode: DISH.steambass.ItemCode, DishName: DISH.steambass.DishName, Qty: 2 },
    ]);
    const id1 = await findDetailId(request, 'ka003', DISH.kungpao.DishName);
    const id2 = await findDetailId(request, 'ka003', DISH.cauliflower.DishName);
    expect(order.detailIds).toContain(id1);
    expect(order.detailIds).toContain(id2);

    await openBoard(page);
    await setSearch(page, 'ka003');
    await selectTable(page, 'ka003');

    const ft = page.locator('.wk-detail-ft');

    // 底部操作条：叫号 / 分裂按钮（选中划）/ 部分划 —— 没有「催菜」
    await expect(ft.locator('button.wk-call')).toBeVisible();
    await expect(ft.locator('button.wk-call .wk-call-t')).toHaveText('叫号');
    await expect(ft.locator('.wk-split .wk-split-main')).toHaveText('选中划');
    await expect(ft.locator('.wk-split .wk-split-arrow')).toHaveAttribute('aria-haspopup', 'menu');
    await expect(ft.locator('button[data-act="tpart"]')).toHaveText('部分划');
    const labels = (await ft.locator('button').allInnerTexts()).map((s) => s.trim()).filter(Boolean);
    expect(labels).toEqual(['叫号', '选中划', '部分划']);
    expect(await ft.innerText()).not.toContain('催菜');

    // 未勾选：部分划 / 选中划 都禁用
    const tpart = ft.locator('button[data-act="tpart"]');
    const splitMain = ft.locator('.wk-split-main');
    await expect(tpart).toBeDisabled();
    await expect(splitMain).toBeDisabled();

    // 右栏明细行 = 复选框（role=checkbox），该桌 3 行
    const rows = page.locator('.wk-detail .wk-drow[data-act="tpick"]');
    await expect(rows).toHaveCount(3);
    const row1 = page.locator(`.wk-detail .wk-drow[data-v="${id1}"]`);
    const row2 = page.locator(`.wk-detail .wk-drow[data-v="${id2}"]`);
    await expect(row1).toHaveAttribute('role', 'checkbox');
    await expect(row1).toHaveAttribute('aria-checked', 'false');

    // 点明细行（行身）→ 行进入选中态
    await row1.locator('.nm').click();
    await expect(page.locator(`.wk-detail .wk-drow[data-v="${id1}"]`)).toHaveClass(/\bpick\b/);
    await expect(page.locator(`.wk-detail .wk-drow[data-v="${id1}"]`)).toHaveAttribute('aria-checked', 'true');
    await expect(page.locator(`.wk-detail .wk-drow[data-v="${id1}"] .wk-dchk`)).toBeVisible();

    // 勾 1 行 → 「部分划」可点、分裂按钮主按钮（选中划）可点
    await expect(tpart).toBeEnabled();
    await expect(splitMain).toBeEnabled();

    // 再勾第 2 行 → 不是「恰好 1 行」→ 部分划禁用
    await row2.locator('.nm').click();
    await expect(page.locator(`.wk-detail .wk-drow[data-v="${id2}"]`)).toHaveAttribute('aria-checked', 'true');
    await expect(tpart).toBeDisabled();

    // 取消第 2 行 → 回到 1 行 → 又可点
    await row2.locator('.nm').click();
    await expect(page.locator(`.wk-detail .wk-drow[data-v="${id2}"]`)).toHaveAttribute('aria-checked', 'false');
    await expect(tpart).toBeEnabled();
  });

  test('B2 部分划弹窗：数字键盘校验 空/0/超剩余 → 确定禁用并提示；输入 2 → 确定 → POST /Bump Qty=2 → 该行 ×3 变 ×1', async ({
    page,
    request,
  }) => {
    await createOrder(request, 'ka004', [
      { ItemCode: DISH.kungpao.ItemCode, DishName: DISH.kungpao.DishName, Qty: 3 },
      { ItemCode: DISH.cauliflower.ItemCode, DishName: DISH.cauliflower.DishName, Qty: 1 },
    ]);
    const targetId = await findDetailId(request, 'ka004', DISH.kungpao.DishName);

    await openBoard(page);
    await setSearch(page, 'ka004');
    await selectTable(page, 'ka004');

    const row = page.locator(`.wk-detail .wk-drow[data-v="${targetId}"]`);
    await expect(row.locator('.rt')).toContainText('×3');

    // 点行勾中（恰好 1 行）→ 部分划可点
    await row.locator('.nm').click();
    await expect(page.locator(`.wk-detail .wk-drow[data-v="${targetId}"]`)).toHaveAttribute('aria-checked', 'true');
    const tpart = page.locator('.wk-detail-ft button[data-act="tpart"]');
    await expect(tpart).toBeEnabled();
    await tpart.click();

    // 弹窗出现：标题 + 剩余、带数字键盘（0-9 + 退格 + 清空 + 确定）
    const modal = page.locator('#kdsPartModal');
    await expect(modal).toBeVisible();
    await expect(modal.locator('[role="dialog"]')).toBeVisible();
    await expect(modal.locator('.kds-ops-hd b')).toHaveText(`部分划 · ${DISH.kungpao.DishName}`);
    await expect(modal.locator('#kdsPartSub')).toHaveText('剩 3 份');
    for (const digit of '0123456789') {
      await expect(modal.locator(`.kds-part-key[data-v="${digit}"]`)).toBeVisible();
    }
    await expect(modal.locator('.kds-part-key[data-v="del"]')).toBeVisible();

    const disp = modal.locator('#kdsPartDisp');
    const err = modal.locator('#kdsPartErr');
    const ok = modal.locator('#kdsPartOk');
    const key = (v: string) => modal.locator(`[data-part="key"][data-v="${v}"]`);

    // 打开时默认预填该行剩余全部（3）→ 确定可点
    await expect(disp).toHaveText('3');
    await expect(ok).toBeEnabled();

    // ① 清空 → 提示「请输入数量」，确定禁用
    await key('clr').click();
    await expect(disp).toHaveText('');
    await expect(err).toHaveText('请输入数量');
    await expect(ok).toBeDisabled();

    // ② 输入 0 → 提示「数量必须大于 0」，确定禁用
    await key('0').click();
    await expect(disp).toHaveText('0');
    await expect(err).toHaveText('数量必须大于 0');
    await expect(ok).toBeDisabled();

    // ③ 超过剩余（3）→ 提示「不能超过剩余 3」，确定禁用
    await key('clr').click();
    await key('4').click();
    await expect(disp).toHaveText('4');
    await expect(err).toHaveText('不能超过剩余 3');
    await expect(ok).toBeDisabled();

    // ④ 输入 2 → 校验通过 → 确定
    await key('clr').click();
    await key('2').click();
    await expect(disp).toHaveText('2');
    await expect(err).toHaveText('');
    await expect(ok).toBeEnabled();

    const bumpRequest = page.waitForRequest((req) => req.method() === 'POST' && req.url().includes('/Bump'));
    const refreshResponse = page.waitForResponse(
      (res) => res.request().method() === 'GET' && res.url().includes('/ActiveItems'),
    );
    await ok.click();

    const req = await bumpRequest;
    expect(req.url()).toBe(`${HOST_BASE_URL}/api/Terminal/${TERMINAL_ID}/Bump`);
    const payload = req.postDataJSON() as { DetailId: string; Stage: string; Qty: number; Version: number };
    expect(payload.DetailId).toBe(targetId);
    expect(payload.Stage).toBe('Prep');
    expect(payload.Qty).toBe(2);
    expect(payload.Version).toBeGreaterThanOrEqual(1);
    expect((await refreshResponse).status()).toBe(200);

    // 弹窗关闭；toast 报真实份数；该行剩余 3 → 1
    await expect(modal).toHaveCount(0);
    await expect(page.locator('.wk-toast')).toContainText(`${DISH.kungpao.DishName} · 已划 2 份，剩 1 份`);
    await expect(page.locator(`.wk-detail .wk-drow[data-v="${targetId}"] .rt`)).toContainText('×1');
  });
});
