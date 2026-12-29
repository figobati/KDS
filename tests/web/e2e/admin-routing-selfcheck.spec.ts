import * as crypto from 'node:crypto';
import * as fs from 'node:fs';
import * as path from 'node:path';
import { Page } from '@playwright/test';
import { test, expect } from './helpers/fixtures';
import {
  adminLogin,
  dbNow,
  dbRun,
  ensureAdminAccount,
  navTo,
  reloadBoardProjection,
  STORE_ID,
} from './helpers/admin';
import { REPO_ROOT } from '../support/env';

/**
 * 路由自检-卡13（t_6f380262）：管理端前端 E2E
 *
 * 覆盖：B-19 路由矩阵四态/图例/onlyAbnormal/品类·品名筛选/排序/分页/导出 CSV/追溯面板；
 * B-18 健康页 8 类分组（异常展开、正常折叠、切换展开、Action【去修复】、导出 CSV）；
 * B-12 打印自检 Tab（13 项、无打纸按钮）；连接只读检测页（POST Setup/TestDb 12 项、只读无改配置入口）；
 * 三语切换（zh-CN / zh-TW / en-US）无未译 key，且所有用到的 key 在三份语言包均存在。
 */

const OWNER = { user: 'e2e_owner13', pass: 'E2e#Pass123', role: 'Owner', name: '店长E2E13' };

const GUID = {
  typeOk: '11111111-1111-4111-8111-111111111111',
  typeNos: '22222222-2222-4222-8222-222222222222',
  typeNone: '33333333-3333-4333-8333-333333333333',
  stOk: '44444444-4444-4444-8444-444444444444',
  stNos: '55555555-5555-4555-8555-555555555555',
  term: '66666666-6666-4666-8666-666666666666',
  dishOk: '77777777-7777-4777-8777-777777777777',
  dishNos: '88888888-8888-4888-8888-888888888888',
  dishNone: '99999999-9999-4999-8999-999999999999',
};

function loc(zh: string, en: string): string {
  const m: Record<string, string> = {};
  m['zh-CN'] = zh;
  m['en-US'] = en;
  return JSON.stringify(m);
}

function cleanupScenario(): void {
  dbRun("DELETE FROM DishItem WHERE ItemCode LIKE 'E2E_MAT_%'");
  dbRun("DELETE FROM Station WHERE StationCode LIKE 'ST-E2E-%'");
  dbRun("DELETE FROM DishType WHERE TypeCode LIKE 'TG-E2E-%'");
  dbRun("DELETE FROM TerminalConfig WHERE TerminalCode LIKE 'SCR-E2E-%'");
}

function loadPacks(): Record<string, Record<string, string>> {
  const dir = path.join(REPO_ROOT, 'docs', 'Design', 'lang');
  const out: Record<string, Record<string, string>> = {};
  for (const code of ['zh-CN', 'zh-TW', 'en-US']) {
    out[code] = JSON.parse(fs.readFileSync(path.join(dir, `${code}.json`), 'utf8')) as Record<string, string>;
  }
  return out;
}

const packs = loadPacks();

/** 侧栏有两个 data-v="routing"（配置·路由总表 + 运维·路由自检快捷入口）；点非快捷的那个。 */
async function navRouting(page: Page): Promise<void> {
  await page.locator('.adm-side [data-act="nav"][data-v="routing"]:not(.is-shortcut)').click();
}

test.describe('路由自检-卡13：健康 8 类 / 路由矩阵追溯 / 打印自检 / 连接检测 / 三语', () => {
  test.beforeAll(async ({ request }) => {
    ensureAdminAccount(OWNER.user, OWNER.pass, OWNER.role, OWNER.name);
    cleanupScenario();
    const now = dbNow();
    // 三类品项：正常（命中且全工序有屏 → Active）、命中但无屏（ActiveNoScreen）、无档口（NO_STATION）
    dbRun(
      'INSERT INTO DishType (Uid,StoreId,TypeCode,TypeName,SortOrder,DefaultStagePath,CreatedAt,CreatedBy,UpdatedAt,UpdatedBy,IsDeleted) VALUES (?,?,?,?,?,?,?,?,?,?,0)',
      [GUID.typeOk, STORE_ID, 'TG-E2E-OK', loc('E2E正常类', 'E2E OK Type'), 9901, 'Prep,Cook,Expo', now, 'e2e', now, 'e2e'],
    );
    dbRun(
      'INSERT INTO DishType (Uid,StoreId,TypeCode,TypeName,SortOrder,DefaultStagePath,CreatedAt,CreatedBy,UpdatedAt,UpdatedBy,IsDeleted) VALUES (?,?,?,?,?,?,?,?,?,?,0)',
      [GUID.typeNos, STORE_ID, 'TG-E2E-NOS', loc('E2E无屏类', 'E2E NoScreen Type'), 9902, 'Prep,Cook,Expo', now, 'e2e', now, 'e2e'],
    );
    dbRun(
      'INSERT INTO DishType (Uid,StoreId,TypeCode,TypeName,SortOrder,DefaultStagePath,CreatedAt,CreatedBy,UpdatedAt,UpdatedBy,IsDeleted) VALUES (?,?,?,?,?,?,?,?,?,?,0)',
      [GUID.typeNone, STORE_ID, 'TG-E2E-NONE', loc('E2E无档口类', 'E2E NoStation Type'), 9903, 'Prep,Cook,Expo', now, 'e2e', now, 'e2e'],
    );
    dbRun(
      'INSERT INTO Station (Uid,StoreId,StationCode,Name,SortOrder,IncludeTypeIds,ExcludeItemIds,IncludeItemIds,IsEnabled,EnableVoice,CreatedAt,CreatedBy,UpdatedAt,UpdatedBy,IsDeleted) VALUES (?,?,?,?,?,?,?,?,1,1,?,?,?,?,0)',
      [GUID.stOk, STORE_ID, 'ST-E2E-OK', loc('E2E-OK-站', 'E2E Station OK'), 9901, `,${GUID.typeOk},`, ',,', ',,', now, 'e2e', now, 'e2e'],
    );
    dbRun(
      'INSERT INTO Station (Uid,StoreId,StationCode,Name,SortOrder,IncludeTypeIds,ExcludeItemIds,IncludeItemIds,IsEnabled,EnableVoice,CreatedAt,CreatedBy,UpdatedAt,UpdatedBy,IsDeleted) VALUES (?,?,?,?,?,?,?,?,1,1,?,?,?,?,0)',
      [GUID.stNos, STORE_ID, 'ST-E2E-NOS', loc('E2E-NOS-站', 'E2E Station NoScreen'), 9902, `,${GUID.typeNos},`, ',,', ',,', now, 'e2e', now, 'e2e'],
    );
    dbRun(
      `INSERT INTO TerminalConfig (Uid,StoreId,TerminalCode,TerminalName,TerminalType,Role,VisibleStages,StationIds,CurrentLang,EnableOperate,IsEnabled,EnableVoice,EnableCall,ConfigVersion,CreatedAt,CreatedBy,UpdatedAt,UpdatedBy,IsDeleted)
       VALUES (?,?,'SCR-E2E-ALL','E2E-OK-屏','Station',NULL,'Prep,Cook,Expo',?,'zh-CN',1,1,1,1,1,?,?,?,?,0)`,
      [GUID.term, STORE_ID, `,${GUID.stOk},`, now, 'e2e', now, 'e2e'],
    );
    const dish = (uid: string, code: string, name: string, typeId: string): void => {
      dbRun(
        `INSERT INTO DishItem (Uid,StoreId,ItemCode,ItemName,DishTypeId,SaleMode,QtyStep,Unit,IsEnabled,SortOrder,CreatedAt,CreatedBy,UpdatedAt,UpdatedBy,IsDeleted)
         VALUES (?,?,?,?,?,'ByPiece',1,'份',1,0,?,?,?,?,0)`,
        [uid, STORE_ID, code, loc(name, code), typeId, now, 'e2e', now, 'e2e'],
      );
    };
    dish(GUID.dishOk, 'E2E_MAT_ACTIVE', 'E2E-OK-菜', GUID.typeOk);
    dish(GUID.dishNos, 'E2E_MAT_NOS', 'E2E-NOS-菜', GUID.typeNos);
    dish(GUID.dishNone, 'E2E_MAT_NONE', 'E2E-NONE-菜', GUID.typeNone);
    // 直接写库后触发 Master 重载投影（路由快照按 ConfigRevision 重建）
    await reloadBoardProjection(request);
  });

  test('T1 路由矩阵：四态/图例/onlyAbnormal/品类·档口·品名筛选/排序/分页/导出 CSV/追溯面板', async ({ page }) => {
    await adminLogin(page, OWNER.user, OWNER.pass);
    const first = page.waitForResponse((r) => r.url().includes('/api/Admin/Routing/Matrix?') && !r.url().includes('/Export'));
    await navRouting(page);
    expect((await first).status()).toBe(200);

    const panel = page.locator('#rtPanel');
    await expect(panel).toBeVisible();
    await expect(page.locator('#rtTable')).toBeVisible();
    await expect(page.locator('.adm-wrap h1')).toContainText(packs['zh-CN']['adm.routing.title']);

    // 图例四态（● ◐ ○ ●!）
    const legend = panel.locator('.adm-legend');
    for (const x of ['Active', 'Skipped', 'None', 'ActiveNoScreen']) {
      await expect(legend.locator(`[data-state="${x}"]`)).toBeVisible();
    }
    await expect(legend).toContainText('●');
    await expect(legend).toContainText('◐');
    await expect(legend).toContainText('○');
    await expect(legend).toContainText('●!');

    // 筛选：品名/编码关键词 E2E_MAT → 我们的 3 个造数品项
    const kwResp = page.waitForResponse((r) => r.url().includes('/api/Admin/Routing/Matrix?') && r.url().includes('keyword=E2E_MAT'));
    const kw = page.locator('#rtKw');
    await kw.fill('E2E_MAT');
    await kw.dispatchEvent('change');
    expect((await kwResp).status()).toBe(200);
    const rows = page.locator('#rtTable tbody tr[data-code]');
    await expect(rows).toHaveCount(3);

    // 四态渲染：Active（●）/ ActiveNoScreen（●!）/ None（○）
    const rowOk = page.locator('#rtTable tbody tr[data-code="E2E_MAT_ACTIVE"]');
    await expect(rowOk).toBeVisible();
    await expect(page.locator('#rtTable tbody tr[data-code="E2E_MAT_ACTIVE"] [data-state="Active"]')).toHaveText('●');
    const rowNos = page.locator('#rtTable tbody tr[data-code="E2E_MAT_NOS"]');
    await expect(rowNos.locator('[data-state="ActiveNoScreen"]')).toHaveText('●!');
    await expect(rowNos.locator('[data-abn="ACTIVE_NO_SCREEN"]')).toContainText(packs['zh-CN']['adm.routing.abnormal.ACTIVE_NO_SCREEN']);
    const rowNone = page.locator('#rtTable tbody tr[data-code="E2E_MAT_NONE"]');
    await expect(rowNone.locator('[data-abn="NO_STATION"]')).toContainText(packs['zh-CN']['adm.routing.abnormal.NO_STATION']);
    await expect(rowNone.locator('[data-state="None"]').first()).toHaveText('○');

    // onlyAbnormal 筛选：正常行（Active）被过滤，只剩 2 行异常
    const abnResp = page.waitForResponse((r) => r.url().includes('/api/Admin/Routing/Matrix?') && r.url().includes('onlyAbnormal=true'));
    await panel.locator('[data-act="rt:onlyAbnormal"]').check();
    expect((await abnResp).status()).toBe(200);
    await expect(rows).toHaveCount(2);
    await expect(page.locator('#rtTable tbody tr[data-code="E2E_MAT_ACTIVE"]')).toHaveCount(0);
    await expect(page.locator('#rtTable tbody tr[data-code="E2E_MAT_NOS"]')).toBeVisible();
    await expect(page.locator('#rtTable tbody tr[data-code="E2E_MAT_NONE"]')).toBeVisible();
    const unAbn = page.waitForResponse((r) => r.url().includes('/api/Admin/Routing/Matrix?') && !r.url().includes('onlyAbnormal'));
    await panel.locator('[data-act="rt:onlyAbnormal"]').uncheck();
    expect((await unAbn).status()).toBe(200);
    await expect(rows).toHaveCount(3);

    // 品类筛选：选 E2E正常类 → 只剩 1 行
    const typeResp = page.waitForResponse((r) => r.url().includes(`typeIds=${GUID.typeOk}`));
    await panel.locator('select[data-sel="rt:type"]').selectOption(GUID.typeOk);
    expect((await typeResp).status()).toBe(200);
    await expect(rows).toHaveCount(1);
    await expect(page.locator('#rtTable tbody tr[data-code="E2E_MAT_ACTIVE"]')).toBeVisible();
    const typeReset = page.waitForResponse((r) => r.url().includes('/api/Admin/Routing/Matrix?') && !r.url().includes('typeIds='));
    await panel.locator('select[data-sel="rt:type"]').selectOption('');
    expect((await typeReset).status()).toBe(200);
    await expect(rows).toHaveCount(3);

    // 档口筛选只筛列：列头只留 E2E-OK-站，行数仍 3
    const stResp = page.waitForResponse((r) => r.url().includes(`stationIds=${GUID.stOk}`));
    await panel.locator('select[data-sel="rt:station"]').selectOption(GUID.stOk);
    expect((await stResp).status()).toBe(200);
    await expect(page.locator('#rtTable thead')).toContainText('E2E-OK-站');
    await expect(page.locator('#rtTable thead')).not.toContainText('E2E-NOS-站');
    await expect(rows).toHaveCount(3);
    const stReset = page.waitForResponse((r) => r.url().includes('/api/Admin/Routing/Matrix?') && !r.url().includes('stationIds='));
    await panel.locator('select[data-sel="rt:station"]').selectOption('');
    expect((await stReset).status()).toBe(200);

    // 排序：code 升序 → 第一行 E2E_MAT_ACTIVE
    const sortResp = page.waitForResponse((r) => r.url().includes('/api/Admin/Routing/Matrix?') && r.url().includes('sort=code'));
    await panel.locator('select[data-sel="rt:sort"]').selectOption('code');
    expect((await sortResp).status()).toBe(200);
    await expect(rows.first()).toHaveAttribute('data-code', 'E2E_MAT_ACTIVE');

    // 分页信息（Top 50 全量）与每页条数切换请求携带 pageSize=20
    await expect(page.locator('#rtPageInfo')).toContainText('/');
    const psResp = page.waitForResponse((r) => r.url().includes('/api/Admin/Routing/Matrix?') && r.url().includes('pageSize=20'));
    await panel.locator('select[data-sel="rt:pageSize"]').selectOption('20');
    expect((await psResp).status()).toBe(200);

    // 追溯面板：点品项 → GET Routing/Trace；按阶段列命中档口 / 接收屏 / 命中规则 MatchedBy / TableScope
    const trResp = page.waitForResponse((r) => r.url().includes('/api/Admin/Routing/Trace') && r.url().includes('itemCode=E2E_MAT_ACTIVE'));
    await page.locator('#rtTable tbody tr[data-code="E2E_MAT_ACTIVE"] [data-act="rt:trace"]').click();
    expect((await trResp).status()).toBe(200);
    const trace = page.locator('#rtTracePanel');
    await expect(trace).toBeVisible();
    await expect(trace).toContainText(packs['zh-CN']['adm.routing.trace.title']);
    for (const stage of ['Prep', 'Cook', 'Expo']) {
      await expect(trace.locator(`.rt-stage[data-stage="${stage}"]`)).toBeVisible();
    }
    await expect(trace).toContainText('E2E-OK-站');
    await expect(trace).toContainText('E2E-OK-屏');
    await expect(trace.locator('[data-matched-by="TypeInclude"]').first()).toBeVisible();
    await expect(trace.locator('.rt-scope').first()).toHaveText(packs['zh-CN']['adm.routing.trace.tableScopeAll']);

    // 关闭追溯面板
    await trace.locator('[data-act="rt:traceClose"]').click();
    await expect(page.locator('#rtTracePanel')).toBeHidden();

    // 导出 CSV：下载 routing-matrix-*.csv，含 BOM/表头/四态符号/图例
    const dlPromise = page.waitForEvent('download');
    await page.locator('[data-act="rt:export"]').click();
    const dl = await dlPromise;
    expect(dl.suggestedFilename()).toMatch(/^routing-matrix-\d{8}-\d{6}\.csv$/);
    const saved = await dl.path();
    expect(saved).toBeTruthy();
    const csv = fs.readFileSync(saved!, 'utf8');
    expect(csv.charCodeAt(0)).toBe(0xfeff);
    expect(csv).toContain('品项编码,品项名称,品类,工序路径');
    expect(csv).toContain('E2E_MAT_ACTIVE');
    expect(csv).toContain('#图例');
  });

  test('T2 健康页 B-18：8 类分组（异常展开 / 正常折叠）+ Action【去修复】+ 导出 CSV', async ({ page }) => {
    await adminLogin(page, OWNER.user, OWNER.pass);
    const hpResp = page.waitForResponse((r) => r.url().includes('/api/Admin/Health/SelfCheck') && !r.url().includes('/Report'));
    await navTo(page, 'diag');
    expect((await hpResp).status()).toBe(200);

    const health = page.locator('#diagHealth');
    await expect(health).toBeVisible();
    const order = ['Voice', 'Archive', 'Logs', 'Database', 'CrossDay', 'Routing', 'Printing', 'I18n'];
    await expect(health.locator('[data-cat]')).toHaveCount(8);
    const cats = await health.locator('[data-cat]').evaluateAll((els) => els.map((e) => e.getAttribute('data-cat')));
    expect(cats).toEqual(order);

    // 类别名走语言包 adm.health.cat.*
    for (const cat of order) {
      await expect(health.locator(`[data-cat="${cat}"] .hp-toggle`)).toContainText(packs['zh-CN'][`adm.health.cat.${cat}`]);
    }
    // 总览区：级别计数 + 重新检测 / 导出报告按钮
    await expect(health.locator('#hpSummary')).toContainText(packs['zh-CN']['adm.health.title']);
    await expect(health.locator('#hpSummary [data-act="diag:reload"]')).toContainText(packs['zh-CN']['adm.health.action.recheck']);
    await expect(health.locator('#hpSummary [data-act="hp:export"]')).toContainText(packs['zh-CN']['adm.health.action.exportCsv']);

    // 异常类默认展开（种子含 MULTI_STATION_SAME_STAGE），每条带级别 / 文案 / Action【去修复】
    const routing = health.locator('[data-cat="Routing"]');
    await expect(routing).toHaveAttribute('data-open', '1');
    await expect(routing.locator('.hp-body')).toBeVisible();
    await expect(routing.locator('li[data-code]').first()).toHaveAttribute('data-level', /Error|Warn/);
    await expect(routing.locator('li[data-action] [data-act="hp:fix"]').first()).toContainText(packs['zh-CN']['adm.health.action.fix']);

    // 正常类默认折叠（I18n 语键齐全 → 全通过）
    const i18n = health.locator('[data-cat="I18n"]');
    await expect(i18n).toHaveAttribute('data-open', '0');
    await expect(i18n.locator('.hp-body')).toBeHidden();
    await expect(i18n.locator('.adm-panel-hd')).toContainText(packs['zh-CN']['adm.health.pass']);

    // 折叠/展开切换
    await i18n.locator('[data-act="hp:toggle"]').click();
    await expect(i18n).toHaveAttribute('data-open', '1');
    await expect(i18n.locator('.hp-body')).toBeVisible();
    await i18n.locator('[data-act="hp:toggle"]').click();
    await expect(i18n).toHaveAttribute('data-open', '0');
    await routing.locator('[data-act="hp:toggle"]').click();
    await expect(routing).toHaveAttribute('data-open', '0');
    await expect(routing.locator('.hp-body')).toBeHidden();

    // 导出报告 CSV：下载 selfcheck-report-*.csv（UTF-8 BOM + 4 行 # 头 + 列头 + #签收）
    const dlPromise = page.waitForEvent('download');
    await health.locator('[data-act="hp:export"]').click();
    const dl = await dlPromise;
    expect(dl.suggestedFilename()).toMatch(/^selfcheck-report-\d{8}-\d{6}\.csv$/);
    const saved = await dl.path();
    const csv = fs.readFileSync(saved!, 'utf8');
    expect(csv.charCodeAt(0)).toBe(0xfeff);
    expect(csv).toContain('#KDS 自检报告');
    expect(csv).toContain('类别,级别,代码,说明');
    expect(csv).toContain('#签收');
    expect(csv).toContain('Routing');

    // 【去修复】映射到管理端路由（Config.* → 配置页；Setup.DbSetup → 提示）
    await routing.locator('[data-act="hp:toggle"]').click();
    await expect(routing).toHaveAttribute('data-open', '1');
    const before = page.url();
    await routing.locator('[data-act="hp:fix"]').first().click();
    await page.waitForTimeout(300);
    const moved = page.url() !== before;
    const toastVisible = (await page.locator('#admToast.on').count()) > 0;
    const onNav = await page.locator('.adm-side .adm-nav-item.on').first().getAttribute('data-v').catch(() => null);
    expect(moved || toastVisible, `去修复无效果（onNav=${onNav}）`).toBeTruthy();
  });

  test('T3 打印自检 Tab（B-12）：14 项（本地打印新增 EXECUTOR_WITHOUT_PRINTER）展示，无打纸按钮', async ({ page }) => {
    const probes: string[] = [];
    page.on('request', (req) => {
      if (req.method() === 'POST' && /\/api\/Admin\/Print\/Printers\/.+\/Test/i.test(req.url())) {
        probes.push(req.url());
      }
    });
    await adminLogin(page, OWNER.user, OWNER.pass);
    const resp = page.waitForResponse((r) => r.url().includes('/api/Admin/Print/SelfCheck'));
    await navTo(page, 'print');
    expect((await resp).status()).toBe(200);

    await expect(page.locator('#prView')).toBeVisible();
    await expect(page.locator('#prView [data-tab="selfcheck"]')).toBeVisible();
    // 卡4：B-12 打印配置页先落打印机 Tab，自检 Tab 需点击切换
    await page.locator('#prView [data-tab="selfcheck"]').click();
    await expect(page.locator('#prSelfCheck')).toBeVisible();
    const rows = page.locator('#prTable tbody tr[data-print-code]');
    await expect(rows).toHaveCount(14);
    for (const code of [
      'PRINTER_UNREACHABLE', 'PRINTER_NO_EXECUTOR', 'RULE_WITHOUT_PRINTER', 'TEMPLATE_RENDER_FAIL',
      'ENCODING_MISMATCH', 'QUEUE_BACKLOG', 'DEAD_LETTER', 'RULE_WITHOUT_TEMPLATE',
      'TEMPLATE_NODE_UNSUPPORTED', 'FONT_MISSING', 'FONT_LANG_UNSUPPORTED',
      'RENDER_MODE_DOWNGRADED', 'SECONDARY_LANG_MISSING', 'EXECUTOR_WITHOUT_PRINTER',
    ]) {
      await expect(page.locator(`#prTable tr[data-print-code="${code}"]`)).toBeVisible();
    }
    await expect(page.locator('#prTable tr[data-print-code="PRINTER_UNREACHABLE"]')).toContainText(
      packs['zh-CN']['adm.health.print.PRINTER_UNREACHABLE'],
    );
    // §6.4：自检页不提供打纸 / 试打按钮，也不调用打印测试端点
    const btnTexts = await page.locator('#root button').allInnerTexts();
    expect(btnTexts.some((t) => t.includes('试打') || t.includes(packs['zh-CN']['adm.print.test']))).toBeFalsy();
    expect(probes).toEqual([]);
  });

  test('T4 连接只读检测页：POST Setup/TestDb 显示 12 项；只读无改配置入口', async ({ page }) => {
    await adminLogin(page, OWNER.user, OWNER.pass);
    await navTo(page, 'dbconn');
    const view = page.locator('#dbcView');
    await expect(view).toBeVisible();
    await expect(view).toContainText(packs['zh-CN']['adm.db.readonlyHint']);
    // 只读：页面没有保存 / 写配置 / 建库 / 迁移按钮
    const acts = await view.locator('button[data-act], input[data-act]').evaluateAll((els) =>
      els.map((e) => `${e.getAttribute('data-act')}|${(e as HTMLButtonElement).innerText || e.getAttribute('value') || ''}`),
    );
    expect(acts.some((a) => /save|write|create|migrate|保存|写入|建库|迁移/i.test(a))).toBeFalsy();

    const resp = page.waitForResponse((r) => r.request().method() === 'POST' && r.url().includes('/api/Admin/Setup/TestDb'));
    await page.locator('#dbcRun').click();
    const res = await resp;
    expect(res.status()).toBe(200);
    const body = (await res.json()) as { ErrorCode: string; Item: { Checks: Array<{ No: number }> } };
    expect(body.ErrorCode).toBe('OK');
    expect(body.Item.Checks.length).toBe(12);

    const checks = page.locator('#dbcTable tbody tr[data-no]');
    await expect(checks).toHaveCount(12);
    const nos = await checks.evaluateAll((els) => els.map((e) => Number(e.getAttribute('data-no'))));
    expect(nos).toEqual([1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12]);
    await expect(page.locator('#dbcSummary')).toContainText(packs['zh-CN']['adm.setup.step3']);
    await expect(page.locator('#dbcTable tbody tr[data-no="1"]')).toHaveAttribute('data-level', 'Error');
  });

  test('T5 三语切换（zh-CN / zh-TW / en-US）：无未译 key，所消费 key 三份语言包齐全', async ({ page }) => {
    await adminLogin(page, OWNER.user, OWNER.pass);
    for (const [lang, code] of [['yue', 'zh-TW'], ['en', 'en-US'], ['zh', 'zh-CN']] as Array<[string, string]>) {
      await page.locator('.adm-lang').selectOption(lang);
      await navTo(page, 'diag');
      await expect(page.locator('#diagHealth')).toContainText(packs[code]['adm.health.cat.Routing']);
      await navRouting(page);
      await expect(page.locator('.adm-wrap h1')).toContainText(packs[code]['adm.routing.title']);
      await navTo(page, 'print');
      await expect(page.locator('#prView')).toContainText(packs[code]['adm.print.selfCheck']);
      await navTo(page, 'dbconn');
      await expect(page.locator('#dbcView')).toContainText(packs[code]['adm.setup.step1']);
      const txt = await page.locator('.adm-wrap').innerText();
      expect(txt, `${code} 出现未译 key`).not.toMatch(/adm\.(health|routing|setup|print|db)\./);
    }
    const used = (await page.evaluate(() => (window as unknown as { ADM_USED_KEYS: string[] }).ADM_USED_KEYS || [])) as string[];
    const missing = (await page.evaluate(() => (window as unknown as { ADM_MISSING_KEYS: string[] }).ADM_MISSING_KEYS || [])) as string[];
    expect(missing).toEqual([]);
    expect(used.length).toBeGreaterThan(25);
    for (const key of used) {
      for (const code of ['zh-CN', 'zh-TW', 'en-US']) {
        expect(typeof packs[code][key], `${code} 缺 key: ${key}`).toBe('string');
      }
    }
  });

  test.afterAll(async ({ request }) => {
    cleanupScenario();
    await reloadBoardProjection(request);
  });
});

// 避免未使用告警（crypto 用于后续扩展造数场景）
void crypto;
