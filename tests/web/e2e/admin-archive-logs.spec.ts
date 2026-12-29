import * as fs from 'node:fs';
import { test, expect } from './helpers/fixtures';
import {
  activeOrderNoOnTable,
  adminLogin,
  businessToday,
  cancelOrderOnPos,
  createArchiveVolumeWithOrder,
  createOrderOnTable,
  dbRun,
  deleteOrderRows,
  ensureAdminAccount,
  insertBusinessDaySwitchLog,
  navTo,
  shiftDate,
  tableUidOf,
  type ArchiveScenario,
} from './helpers/admin';

/**
 * 归档 / 营业日 / 日志-卡12（t_5cb1cbe3）：管理端前端 E2E。
 *
 * 覆盖：归档卷列表 / 历史查询（主库 + 归档卷）/ 导出按钮（真 POST Export + 下载 CSV）、
 * 跨日未完成（切换提示条 / Open 清单 / 关闭 → Closed 清单 / 恢复）、
 * 日志（Operation 过滤 + Event 载荷）、诊断（健康检查 5 类 / Db 状态卡 / 诊断包下载）、
 * Viewer 权限（按钮禁用 / 导航隐藏 + 业务文案）。
 *
 * 数据造在二楼包间 ka007–ka010（不在大厅综合屏 TableAreaIds 内），不会影响 app.html 的既有用例。
 */

const OWNER = { user: 'e2e_owner', pass: 'E2e#Pass123', role: 'Owner', name: '店长E2E' };
const VIEWER = { user: 'e2e_viewer', pass: 'E2e#Pass123', role: 'Viewer', name: '看数E2E' };

let today = '';
let archive: ArchiveScenario = { month: '', from: '', to: '', volumePath: '' };
let archiveOrderNo = '';
let archiveDishName = '';
let mainOrderNo = '';
let mainDishName = '';
let crossDayOrderId = '';
let crossDayDetailId = '';
let crossDayOrderNo = '';
let crossDayDishName = '';

test.describe('D 归档 / 跨日 / 日志 / 诊断（t_5cb1cbe3）', () => {
  test.beforeAll(async ({ request }) => {
    today = businessToday();
    const yesterday = shiftDate(today, -1);

    ensureAdminAccount(OWNER.user, OWNER.pass, OWNER.role, OWNER.name);
    ensureAdminAccount(VIEWER.user, VIEWER.pass, VIEWER.role, VIEWER.name);

    // 卷月取「today − 125 天」所在自然月 → 月末 ≤ today − 95 天 < today − 90 天（OrderRetentionDays 默认 90，导出范围合法）。
    const monthProbe = shiftDate(today, -125);
    const month = monthProbe.slice(0, 7);
    const businessDate = `${month}-15`;

    // 归档功能开关（种子默认 ArchiveEnabled=false）→ 打开才能查卷/导出
    dbRun('UPDATE StoreConfig SET ArchiveEnabled = 1');
    // 切换提示条开关（种子默认 0）→ 打开才能验证 CrossDay/List 的 SwitchPrompt
    dbRun('UPDATE StoreConfig SET CrossDayPromptOnSwitch = 1');
    // 幂等清理上次失败残留（Playwright 失败后会重启 worker 重跑 beforeAll）：
    // 桌台上仍 Active 的测试单走真接口取消；同月 ArchiveVolume 行先删（卷文件由 helper 覆盖）。
    for (const tc of ['ka007', 'ka009', 'ka010']) {
      const stale = activeOrderNoOnTable(tc);
      if (stale) {
        await cancelOrderOnPos(request, stale);
      }
    }
    dbRun('DELETE FROM ArchiveVolume WHERE VolumeMonth = ?', [month]);

    // ① 归档卷订单（ka007）：造单 → 复制进卷 → 从主库删掉（模拟已 MOVE → 只能从卷查）。
    archiveDishName = '清蒸鲈鱼';
    const archOrder = await createOrderOnTable(request, 'ka007', tableUidOf('ka007'), [
      { ItemCode: 'd_steambass', DishName: archiveDishName, Qty: 2 },
    ]);
    archiveOrderNo = archOrder.posOrderNo;
    archive = createArchiveVolumeWithOrder(month, archOrder.orderId, businessDate, { removeFromMain: true });

    // ② 主库订单（ka009）：仍留在主库 → 历史查询走「先查主库」分支（Source=Main）。
    mainDishName = '宫保鸡丁';
    const mainOrder = await createOrderOnTable(request, 'ka009', tableUidOf('ka009'), [
      { ItemCode: 'd_kungpao', DishName: mainDishName, Qty: 1 },
    ]);
    mainOrderNo = mainOrder.posOrderNo;

    // ③ 跨日未完成订单（ka010）：营业日改成昨天、阶段改成 Cook，供清单/关闭/恢复用。
    crossDayDishName = '慢炖牛腩';
    const cdOrder = await createOrderOnTable(request, 'ka010', tableUidOf('ka010'), [
      { ItemCode: 'd_caizhu', DishName: crossDayDishName, Qty: 2 },
    ]);
    crossDayOrderId = cdOrder.orderId;
    crossDayDetailId = cdOrder.detailIds[0];
    crossDayOrderNo = cdOrder.posOrderNo;
    dbRun('UPDATE OrderHeader SET BusinessDate = ? WHERE OrderId = ?', [yesterday, crossDayOrderId.toUpperCase()]);
    dbRun(
      'UPDATE OrderDetail SET BusinessDate = ?, WorkflowStage = ?, StageStatus = ?, IsCrossDay = 0, CrossDayDays = 0 WHERE DetailId = ?',
      [yesterday, 'Cook', 'Waiting', crossDayDetailId.toUpperCase()],
    );

    // ④ 写「营业日已切换」标记（BusinessDate = 今日）→ CrossDay/List 的 SwitchPrompt.Show = true。
    insertBusinessDaySwitchLog(today);
  });

  test('D1 归档页：卷列表 / 历史查询（主库 + 归档卷）/ 导出按钮真实下载 CSV', async ({ page }) => {
    await adminLogin(page, OWNER.user, OWNER.pass);
    await navTo(page, 'archive');

    // 归档卷列表：本卷可见，显示营业月 / 已封卷 / 可查询
    await expect(page.locator('#arListPanel')).toBeVisible();
    const volRow = page.locator(`#arVolTable tbody tr[data-month="${archive.month}"]`);
    await expect(volRow).toBeVisible();
    await expect(volRow).toContainText(archive.month);
    await expect(volRow).toContainText('已封卷');
    await expect(volRow).toContainText('可查询');
    await expect(page.locator('#arDisabledBar')).toHaveCount(0);

    // 历史查询：主库命中 → 「当前库」
    const queryInput = page.locator('#arQueryPanel input[data-f="ar:posOrderNo"]');
    await queryInput.fill(mainOrderNo);
    await page.locator('#arQueryPanel [data-act="ar:query"]').click();
    const queryResult = page.locator('#arQueryResult');
    await expect(queryResult).toContainText(`查询来源：当前库`);
    await expect(queryResult).toContainText(mainOrderNo);
    await expect(queryResult).toContainText(mainDishName);

    // 历史查询：归档卷命中 → 「归档卷 {月}」
    await queryInput.fill(archiveOrderNo);
    await page.locator('#arQueryPanel [data-act="ar:query"]').click();
    await expect(queryResult).toContainText(`查询来源：归档卷 ${archive.month}`);
    await expect(queryResult).toContainText(archiveOrderNo);
    await expect(queryResult).toContainText(archiveDishName);
    await expect(queryResult).toContainText(`归档卷 ${archive.month}`);

    // 历史查询：不存在的单号 → 业务文案（不给客户错误码 / 技术字段名）
    await queryInput.fill('E2E-NOT-EXIST-0001');
    await page.locator('#arQueryPanel [data-act="ar:query"]').click();
    const msg = page.locator('#arQueryMsg');
    await expect(msg).toContainText('没有找到该单号的历史数据');
    await expect(msg).not.toContainText('ORDER_NOT_FOUND');

    // 导出：空区间 → 业务校验文案
    await page.locator('#arExportPanel [data-act="ar:export"]').click();
    await expect(page.locator('#arExportMsg')).toContainText('请选择导出区间');

    // 导出：归档区间 + CSV + 明细 → POST /api/Admin/Archive/Export → 浏览器下载
    const fromInput = page.locator('#arExportPanel input[data-sel="ar:exFrom"]');
    const toInput = page.locator('#arExportPanel input[data-sel="ar:exTo"]');
    await fromInput.fill(archive.from);
    await fromInput.dispatchEvent('change');
    await toInput.fill(archive.to);
    await toInput.dispatchEvent('change');

    const downloadPromise = page.waitForEvent('download');
    await page.locator('#arExportBtn').click();
    const download = await downloadPromise;
    expect(download.suggestedFilename()).toBe(`archive-${archive.from}_${archive.to}.csv`);

    const saved = await download.path();
    expect(saved).toBeTruthy();
    const csv = fs.readFileSync(saved!, 'utf8');
    expect(csv).toContain('OrderId,PosOrderNo,LineNo,DetailId,DishName');
    expect(csv).toContain(archiveOrderNo);
    expect(csv).toContain(archiveDishName);

    await expect(page.locator('#arExportMsg')).toContainText('已导出 1 行');
  });

  test('D2 跨日未完成页：切换提示条 → Open 清单 → 关闭 → Closed 清单 → 恢复', async ({ page }) => {
    await adminLogin(page, OWNER.user, OWNER.pass);
    await navTo(page, 'crossday');

    // 切换提示条（营业日已切换 + 仍有 N 道跨日未完成菜品）；点「知道了」收起
    const prompt = page.locator('#cdPrompt');
    await expect(prompt).toBeVisible();
    await expect(prompt).toContainText(`营业日已切换至 ${today}`);
    await expect(prompt).toContainText('仍有 1 道跨日未完成菜品');
    await prompt.locator('[data-act="cd:dismissPrompt"]').click();
    await expect(page.locator('#cdPrompt')).toHaveCount(0);

    // Open 清单：显示该行（实时跨日天数 = 1）
    const row = page.locator(`#cdTable tbody tr[data-detail="${crossDayDetailId}"]`);
    await expect(row).toBeVisible();
    await expect(row).toContainText(crossDayOrderNo);
    await expect(row).toContainText(crossDayDishName);
    await expect(row).toContainText('跨日 1 天');
    await expect(row).toContainText('待制作');
    await expect(page.locator('.adm-hd [data-act="cd:tab"][data-v="Open"]')).toContainText('(1)');

    // 关闭该行 → POST /api/Admin/CrossDay/Close → Open 清单清空、Closed 计数 +1
    const closeResp = page.waitForResponse(
      (res) => res.request().method() === 'POST' && /\/api\/Admin\/CrossDay\/Close$/i.test(res.url()),
    );
    await row.locator('[data-act="cd:close"]').click();
    expect((await closeResp).status()).toBe(200);
    await expect(page.locator('#admToast')).toContainText('已关闭该跨日菜品');
    await expect(page.locator('#cdTable tbody tr[data-detail]')).toHaveCount(0);
    await expect(page.locator('#cdTable')).toContainText('暂无跨日未完成菜品');
    await expect(page.locator('.adm-hd [data-act="cd:tab"][data-v="Open"]')).toContainText('(0)');
    await expect(page.locator('.adm-hd [data-act="cd:tab"][data-v="Closed"]')).toContainText('(1)');

    // 切「已关闭」→ 该行显示关闭原因（手工关闭）+ 关闭人 + 恢复按钮
    await page.locator('.adm-hd [data-act="cd:tab"][data-v="Closed"]').click();
    const closedRow = page.locator(`#cdTable tbody tr[data-detail="${crossDayDetailId}"]`);
    await expect(closedRow).toBeVisible();
    await expect(closedRow).toContainText(crossDayDishName);
    await expect(closedRow).toContainText('手工关闭');
    await expect(closedRow).toContainText(OWNER.name);

    // 恢复 → POST /api/Admin/CrossDay/Resume → 回到 Open 清单，阶段还原为「待制作」
    const resumeResp = page.waitForResponse(
      (res) => res.request().method() === 'POST' && /\/api\/Admin\/CrossDay\/Resume$/i.test(res.url()),
    );
    await closedRow.locator('[data-act="cd:resume"]').click();
    expect((await resumeResp).status()).toBe(200);
    await expect(page.locator('#admToast')).toContainText('已恢复该跨日菜品');
    await expect(page.locator('.adm-hd [data-act="cd:tab"][data-v="Open"]')).toContainText('(1)');
    await expect(page.locator('.adm-hd [data-act="cd:tab"][data-v="Closed"]')).toContainText('(0)');

    await page.locator('.adm-hd [data-act="cd:tab"][data-v="Open"]').click();
    const restored = page.locator(`#cdTable tbody tr[data-detail="${crossDayDetailId}"]`);
    await expect(restored).toBeVisible();
    await expect(restored).toContainText(crossDayDishName);
    await expect(restored).toContainText('待制作');
  });

  test('D3 日志页：Operation 查询 + 动作过滤 + 分页信息 → Event 查询 + 含载荷', async ({ page }) => {
    await adminLogin(page, OWNER.user, OWNER.pass);
    await navTo(page, 'logs');

    // 默认 Operation：今日日志表可见 + 分页条
    await expect(page.locator('#lgTable')).toBeVisible();
    await expect(page.locator('#lgTotal')).toContainText(/共 \d+ 条/);
    await expect(page.locator('#lgPageInfo')).toContainText('/');
    await expect(page.locator('#lgTable tbody tr').first()).toBeVisible();

    // 跨日关闭日志的营业日 = 明细营业日（昨天）→ 区间取昨天~今天才能查到
    const yesterday = shiftDate(today, -1);
    const lgFrom = page.locator('#logsView input[data-sel="lg:from"]');
    const lgTo = page.locator('#logsView input[data-sel="lg:to"]');
    await lgFrom.fill(yesterday);
    await lgFrom.dispatchEvent('change');
    await lgTo.fill(today);
    await lgTo.dispatchEvent('change');

    // 动作过滤 = 跨日关闭 → 点「查询」→ 只剩 D2 写的那条（操作人 = 店长E2E，备注 = 手工关闭）
    await page.locator('#logsView select[data-sel="lg:action"]').selectOption('CrossDayClose');
    const opResp = page.waitForResponse(
      (res) => res.request().method() === 'GET' && res.url().includes('/api/Admin/Logs') && res.url().includes('action=CrossDayClose'),
    );
    await page.locator('#logsView [data-act="lg:query"]').click();
    expect((await opResp).status()).toBe(200);
    const opRows = page.locator('#lgTable tbody tr');
    await expect(opRows).toHaveCount(1);
    await expect(opRows.first()).toContainText('跨日关闭');
    await expect(opRows.first()).toContainText(OWNER.name);
    await expect(opRows.first()).toContainText('手工关闭');

    // 切事件日志 → 自动重查；事件表头含「事件类型 / 载荷」，结果含 Order.Create
    const evResp = page.waitForResponse(
      (res) => res.request().method() === 'GET' && res.url().includes('/api/Admin/Logs') && res.url().includes('kind=Event'),
    );
    await page.locator('#logsView select[data-sel="lg:kind"]').selectOption('Event');
    expect((await evResp).status()).toBe(200);
    await expect(page.locator('#lgTable')).toContainText('事件类型');
    await expect(page.locator('#lgTable')).toContainText('载荷');
    await expect(page.locator('#lgTable tbody tr').first()).toContainText('Order.Create');

    // 勾「含载荷」→ 点「查询」→ URL 带 includePayload=true，载荷列出现事件 JSON 内容
    await page.locator('#logsView input[data-act="lg:includePayload"]').check();
    const payloadResp = page.waitForResponse(
      (res) =>
        res.request().method() === 'GET' &&
        res.url().includes('/api/Admin/Logs') &&
        res.url().includes('includePayload=true'),
    );
    await page.locator('#logsView [data-act="lg:query"]').click();
    expect((await payloadResp).status()).toBe(200);
    await expect(page.locator('#lgTable tbody tr').first()).toContainText('PosOrderNo');
  });

  test('D4 诊断页：健康检查 5 类（Voice + 新 4 类）/ Db 状态卡 / 下载诊断包', async ({ page }) => {
    await adminLogin(page, OWNER.user, OWNER.pass);
    await navTo(page, 'diag');

    // 健康检查：Voice 既有类 + Archive / CrossDay / Logs / Database 新 4 类
    const health = page.locator('#diagHealth');
    for (const cat of ['Voice', 'Archive', 'CrossDay', 'Logs', 'Database']) {
      await expect(health.locator(`[data-cat="${cat}"]`)).toBeVisible();
    }
    // 卡13：健康页类别名改取语言包 adm.health.cat.*（Archive=归档、Logs=日志）
    await expect(health.locator('[data-cat="Archive"]')).toContainText('归档');
    await expect(health.locator('[data-cat="CrossDay"]')).toContainText('跨日未完成');
    await expect(health.locator('[data-cat="Logs"]')).toContainText('日志');
    await expect(health.locator('[data-cat="Database"]')).toContainText('数据库');

    // Db 状态卡：引擎 / 日志模式 / 文件大小等只读指标
    const dbCard = page.locator('#diagDbCard');
    await expect(dbCard).toBeVisible();
    await expect(dbCard).toContainText('数据库类型');
    await expect(dbCard).toContainText('Sqlite');
    await expect(dbCard).toContainText('日志模式');
    await expect(dbCard).toContainText('wal');
    await expect(dbCard).toContainText('最后备份时间');

    // 诊断包下载：GET /api/Admin/Diagnostics/Package → 浏览器下载 zip + 成功文案
    const downloadPromise = page.waitForEvent('download');
    await page.locator('#diagPkgBtn').click();
    const download = await downloadPromise;
    expect(download.suggestedFilename()).toMatch(/^kds-diag-\d{8}-\d{4}\.zip$/);
    const saved = await download.path();
    expect(saved).toBeTruthy();
    expect(fs.statSync(saved!).size).toBeGreaterThan(1000);
    await expect(page.locator('#diagPkgMsg')).toContainText('诊断包已下载');
  });

  test('D5 Viewer 权限：导航隐藏日志/诊断，跨日页只读黄条 + 关闭/恢复禁用，归档页可看', async ({ page }) => {
    await adminLogin(page, VIEWER.user, VIEWER.pass);

    // 导航：归档 / 跨日未完成可见；日志 / 诊断按权限隐藏
    await expect(page.locator('.adm-side [data-act="nav"][data-v="archive"]')).toBeVisible();
    await expect(page.locator('.adm-side [data-act="nav"][data-v="crossday"]')).toBeVisible();
    await expect(page.locator('.adm-side [data-act="nav"][data-v="logs"]')).toHaveCount(0);
    await expect(page.locator('.adm-side [data-act="nav"][data-v="diag"]')).toHaveCount(0);

    // 跨日未完成页：只读业务文案 + 关闭按钮禁用（列表仍可读）
    await navTo(page, 'crossday');
    const ro = page.locator('#cdReadOnly');
    await expect(ro).toBeVisible();
    await expect(ro).toContainText('当前账号只有查看权限，无法关闭或恢复跨日菜品');
    await expect(ro).not.toContainText('VOID_SOLD_OUT_RECOVER');
    const row = page.locator(`#cdTable tbody tr[data-detail="${crossDayDetailId}"]`);
    await expect(row).toBeVisible();
    await expect(row.locator('[data-act="cd:close"]')).toBeDisabled();

    // 归档页：Viewer 拥有查报表权限 → 可看列表、导出按钮可用，不出现无权提示
    await navTo(page, 'archive');
    await expect(page.locator('#arListPanel')).toBeVisible();
    await expect(page.locator('#arForbidden')).toHaveCount(0);
    await expect(page.locator('#arExportBtn')).toBeEnabled();
    await expect(page.locator(`#arVolTable tbody tr[data-month="${archive.month}"]`)).toBeVisible();
  });

  test.afterAll(() => {
    // 清掉跨日测试单（避免残留在库里）；主库历史查询单可留（不在大厅屏）。
    if (crossDayOrderId) {
      deleteOrderRows(crossDayOrderId);
    }
  });
});
