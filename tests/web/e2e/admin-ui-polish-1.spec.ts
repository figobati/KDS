import { test, expect } from './helpers/fixtures';
import { adminLogin, ensureAdminAccount, navTo } from './helpers/admin';

/**
 * 管理端 UI 精修批 1（t_e6346f3e）：
 *   P1 默认页面不露开发文案（概览 / 系统设置 / 终端管理）；?debug=1 才显示数据来源与只读说明；
 *   P2 系统设置：[hidden] 提示条全部不渲染、页面上没有空提示条、「播报落点」不再一屏重复；
 *   P3 终端管理：终端卡内下拉宽度统一 / 同高 / 右缘落在两列；顶部 4 个统计卡等高且不再虚高；
 *   P4 概览：KPI 统一两行（对比行单行不折行、卡不溢出）；趋势 Y 轴等距 nice ticks；档口负荷空态有说明；
 *   P5 角标统一（侧栏路由总表 + 路由自检按钮共用 .adm-badge）+ 侧栏细滚动条。
 */

const OWNER = { user: 'e2e_owner_polish', pass: 'E2e#Pass123', role: 'Owner', name: 'UI精修E2E' };

/** 概览 fixture：HasData=true，报损数对比行内容最长（率 + 金额 + 对比），趋势峰值 9。 */
const OVERVIEW_FIXTURE = {
  ErrorCode: 'OK',
  Range: 'today',
  FromDate: '2026-12-30',
  ToDate: '2026-12-30',
  HasData: true,
  PendingCount: 6,
  AvgProducedSeconds: 412,
  TimeoutCount: 2,
  TimeoutRate: 0.0333,
  CancelledCount: 1,
  CancelledRate: 0.0167,
  VoidCount: 3,
  VoidRate: 0.05,
  VoidAmount: 128.5,
  ProducedTrend: [
    { Date: '2026-12-24', ProducedQty: 4, AvgProducedSeconds: 300 },
    { Date: '2026-12-25', ProducedQty: 9, AvgProducedSeconds: 320 },
    { Date: '2026-12-26', ProducedQty: 6, AvgProducedSeconds: 330 },
    { Date: '2026-12-27', ProducedQty: 8, AvgProducedSeconds: 340 },
    { Date: '2026-12-28', ProducedQty: 5, AvgProducedSeconds: 350 },
    { Date: '2026-12-29', ProducedQty: 7, AvgProducedSeconds: 360 },
    { Date: '2026-12-30', ProducedQty: 9, AvgProducedSeconds: 412 },
  ],
  StationLoad: [],
  Alerts: [
    { Type: 'CrossDayOpen', Count: 1 },
    { Type: 'SoldOutPending', Count: 0 },
    { Type: 'PrintBacklog', Count: 0 },
    { Type: 'ArchiveFailed', Count: 0 },
    { Type: 'OutboxDeadLetter', Count: 0 },
  ],
  Comparison: {
    Mode: 'SingleDay',
    DivisorMode: 'EffectiveDays',
    Divisor: 7,
    Metrics: [
      { Metric: 'AvgProducedSeconds', Current: 412, Baseline: 380, DeltaRate: 0.0842 },
      { Metric: 'TimeoutCount', Current: 2, Baseline: 1, DeltaRate: 1.0 },
      { Metric: 'CancelledCount', Current: 1, Baseline: null, DeltaRate: null },
      { Metric: 'VoidCount', Current: 3, Baseline: 0, DeltaRate: 1.0 },
    ],
  },
  UpdatedAt: '2026-12-30T12:34:56+08:00',
};

test.describe('管理端 UI 精修批1（t_e6346f3e）', () => {
  test.beforeAll(() => {
    ensureAdminAccount(OWNER.user, OWNER.pass, OWNER.role, OWNER.name);
  });

  test('P1 默认页面不露开发文案；?debug=1 才显示数据来源 / 只读说明', async ({ page }) => {
    await adminLogin(page, OWNER.user, OWNER.pass);

    for (const view of ['overview', 'store', 'terminals']) {
      await navTo(page, view);
      await expect(page.locator('.adm-wrap')).toBeVisible();
      const body = await page.locator('body').innerText();
      for (const bad of ['api/Admin', '原型样例', '写入端点未实现']) {
        expect(body, `${view} 页默认不该出现「${bad}」`).not.toContain(bad);
      }
    }

    // 默认提示条只留一句中性话 + 刷新按钮
    await navTo(page, 'overview');
    const bar = page.locator('.adm-wrap > .adm-bar').first();
    await expect(bar).toBeVisible();
    const barTxt = (await bar.innerText()).trim();
    expect(barTxt).toContain('更新于');
    expect(barTxt).not.toContain('Kds.Api');
    expect(barTxt).not.toContain('终端');
    await expect(bar.locator('[data-act="adm:reload"]')).toBeVisible();

    // ?debug=1 才把数据来源 / 计数 / 只读说明放出来
    await page.goto('/admin.html?debug=1');
    await expect(page.locator('.adm-side')).toBeVisible({ timeout: 15_000 });
    const dbgBar = page.locator('.adm-wrap > .adm-bar').first();
    await expect(dbgBar).toBeVisible();
    const dbgTxt = (await dbgBar.innerText()).trim();
    expect(dbgTxt).toContain('api/Admin');
    expect(dbgTxt).toContain('原型样例');
    expect(dbgTxt).toContain('写入端点未实现');
  });

  test('P2 系统设置：[hidden] 提示条不渲染、无空提示条、「播报落点」只出现 1 次', async ({ page }) => {
    await adminLogin(page, OWNER.user, OWNER.pass);
    await navTo(page, 'store');
    await expect(page.locator('#voiceOutput')).toBeVisible();
    // 等播报设置回显完成（控件从禁用变为可用）
    await expect(page.locator('#voiceOutput')).toBeEnabled();

    const bars = await page.evaluate(() =>
      [...document.querySelectorAll('.adm-bar')].map((b) => ({
        hidden: (b as HTMLElement).hidden,
        display: getComputedStyle(b).display,
        h: b.getBoundingClientRect().height,
        text: (b as HTMLElement).innerText.trim(),
      })),
    );
    expect(bars.length).toBeGreaterThan(0);
    for (const b of bars) {
      if (b.hidden) {
        expect(b.display, '带 hidden 的提示条必须 display:none').toBe('none');
        expect(b.h, '带 hidden 的提示条不该占高度').toBe(0);
      } else {
        expect(b.text, '可见提示条不该是空内容').not.toBe('');
      }
    }
    const visibleEmpty = bars.filter((b) => !b.hidden && b.h > 0 && b.text === '');
    expect(visibleEmpty.length, '空提示条条数').toBe(0);

    const txt = await page.locator('.adm-wrap').innerText();
    const cnt = (txt.match(/播报落点/g) || []).length;
    expect(cnt, `「播报落点」出现 ${cnt} 次（应只保留字段 label 1 次）`).toBe(1);
  });

  test('P3 终端管理：终端卡下拉宽度 / 高度统一、右缘对齐；统计卡等高且收紧', async ({ page }) => {
    await adminLogin(page, OWNER.user, OWNER.pass);
    await navTo(page, 'terminals');
    await expect(page.locator('article.adm-term').first()).toBeVisible();

    const selects = await page.evaluate(() =>
      [...document.querySelectorAll('article.adm-term .adm-term-cfg select')].map((s) => {
        const r = s.getBoundingClientRect();
        return { w: r.width, h: r.height, right: r.right };
      }),
    );
    expect(selects.length).toBeGreaterThanOrEqual(9);
    const ws = selects.map((s) => s.w);
    expect(
      Math.max(...ws) - Math.min(...ws),
      `终端卡下拉宽度不一致：${[...new Set(ws.map((w) => Math.round(w * 10) / 10))]}`,
    ).toBeLessThanOrEqual(1);
    const hs = selects.map((s) => Math.round(s.h));
    expect(new Set(hs).size, `终端卡下拉高度不一致：${hs}`).toBe(1);

    // 每张卡内下拉右缘只能落在两列（左列 / 右列），不再随 label 长度各走各的
    const perCard = await page.evaluate(() =>
      [...document.querySelectorAll('article.adm-term')].map((card) =>
        [...card.querySelectorAll('.adm-term-cfg select')].map((s) => Math.round(s.getBoundingClientRect().right)),
      ),
    );
    expect(perCard.length).toBeGreaterThanOrEqual(1);
    for (const rights of perCard) {
      expect(rights.length).toBeGreaterThanOrEqual(3);
      expect(new Set(rights).size, `卡内下拉右缘不齐：${rights}`).toBeLessThanOrEqual(2);
    }

    // 顶部 4 个统计卡：等高、右缘对齐、收紧（不再数字贴左上 + 下方大片留白）
    const stats = await page.evaluate(() =>
      [...document.querySelectorAll('.adm-stat')].map((s) => {
        const r = s.getBoundingClientRect();
        return { h: Math.round(r.height), top: Math.round(r.top), w: Math.round(r.width) };
      }),
    );
    expect(stats.length).toBe(4);
    expect(new Set(stats.map((s) => s.h)).size, `统计卡高度不一致：${stats.map((s) => s.h)}`).toBe(1);
    expect(stats[0].h, '统计卡仍偏高（下方大片留白）').toBeLessThanOrEqual(80);
  });

  test('P4 概览：KPI 两行不折行不溢出；趋势 Y 轴等距 ticks；档口负荷空态有说明', async ({ page }) => {
    await page.route('**/api/Admin/overview*', (route) =>
      route.fulfill({
        status: 200,
        contentType: 'application/json',
        body: JSON.stringify(OVERVIEW_FIXTURE),
      }),
    );
    await adminLogin(page, OWNER.user, OWNER.pass);
    await expect(page.locator('.ov-kpi')).toHaveCount(5);
    await expect(page.locator('.ov-kpi .v').first()).toHaveText(/^\d+$/);

    const kpis = await page.evaluate(() =>
      [...document.querySelectorAll('.ov-kpi')].map((k) => {
        const s = k.querySelector('.s') as HTMLElement;
        const v = k.querySelector('.v') as HTMLElement;
        return {
          label: (k.querySelector('.k') as HTMLElement).innerText.trim(),
          cardH: Math.round(k.getBoundingClientRect().height),
          cardScrollH: k.scrollHeight,
          cardClientH: k.clientHeight,
          subH: Math.round(s.getBoundingClientRect().height),
          subScrollH: s.scrollHeight,
          subClientH: s.clientHeight,
          subWhiteSpace: getComputedStyle(s).whiteSpace,
          valueH: Math.round(v.getBoundingClientRect().height),
        };
      }),
    );
    expect(kpis.map((k) => k.label)).toEqual(['待制作', '平均出品', '超时数', '退单数', '报损数']);
    for (const k of kpis) {
      expect(k.cardScrollH, `${k.label} 卡内容溢出`).toBeLessThanOrEqual(k.cardClientH);
      expect(k.subH, `${k.label} 对比行折成多行（${k.subH}px）`).toBeLessThanOrEqual(22);
      expect(k.subScrollH, `${k.label} 对比行溢出`).toBeLessThanOrEqual(k.subClientH);
      expect(k.subWhiteSpace, `${k.label} 对比行未禁止换行`).toBe('nowrap');
    }
    expect(new Set(kpis.map((k) => k.cardH)).size, `KPI 卡高度不一致：${kpis.map((k) => k.cardH)}`).toBe(1);
    expect(new Set(kpis.map((k) => k.valueH)).size, 'KPI 主数字行高不一致').toBe(1);

    // 平均出品占位：无数据时用「—」而不是「--」（fixture 有数据时断言主数字不含 '--'）
    const avgValue = await page.locator('.ov-kpi', { hasText: '平均出品' }).locator('.v').innerText();
    expect(avgValue).not.toContain('--');

    // 趋势 Y 轴：等距 nice ticks（fixture 峰值 9 → 9 / 6 / 3 / 0）
    const ticks = (await page.locator('.ov-chart text[text-anchor="end"]').allTextContents()).map((t) => Number(t.trim()));
    expect(ticks.length).toBeGreaterThanOrEqual(3);
    const diffs = ticks.slice(1).map((v, i) => ticks[i] - v);
    expect(new Set(diffs).size, `Y 轴刻度不等距：${ticks.join(',')}`).toBe(1);
    expect(diffs[0]).toBeGreaterThan(0);

    // 档口负荷空态：一句说明，不是一大片空白只写「暂无数据」
    const loadPanel = page.locator('.ov-grid .adm-panel', { hasText: '档口负荷' });
    const emptyTxt = (await loadPanel.locator('.ov-empty').innerText()).trim();
    expect(emptyTxt).toContain('暂无数据');
    expect(emptyTxt.length, '档口负荷空态只有「暂无数据」').toBeGreaterThan(4);
  });

  test('P5 角标统一（侧栏路由总表 / 路由自检按钮）+ 侧栏细滚动条', async ({ page }) => {
    await adminLogin(page, OWNER.user, OWNER.pass);
    await navTo(page, 'terminals');
    await expect(page.locator('article.adm-term').first()).toBeVisible();

    const badges = await page.evaluate(() =>
      [...document.querySelectorAll('.adm-badge')].map((b) => {
        const r = b.getBoundingClientRect();
        const cs = getComputedStyle(b);
        return {
          w: Math.round(r.width),
          h: Math.round(r.height),
          radius: cs.borderRadius,
          color: cs.color,
          bg: cs.backgroundColor,
          display: cs.display,
        };
      }),
    );
    expect(badges.length, '.adm-badge 应有两处：侧栏路由总表 + 路由自检按钮').toBe(2);
    expect(badges[0].display, '角标应为 grid 居中（不是普通行内文本）').toContain('grid');
    for (const b of badges.slice(1)) {
      expect(b.w, '两处角标宽度不一致').toBe(badges[0].w);
      expect(b.h, '两处角标高度不一致').toBe(badges[0].h);
      expect(b.radius, '两处角标圆角不一致').toBe(badges[0].radius);
      expect(b.color, '两处角标文字色不一致').toBe(badges[0].color);
      expect(b.bg, '两处角标底色不一致').toBe(badges[0].bg);
    }
    expect(badges[0].radius, '角标仍是方框').not.toBe('2px');

    const sw = await page.evaluate(() => getComputedStyle(document.querySelector('.adm-side') as HTMLElement).scrollbarWidth);
    expect(sw, '侧栏滚动条未收细（scrollbar-width 应为 thin）').toBe('thin');
  });
});
