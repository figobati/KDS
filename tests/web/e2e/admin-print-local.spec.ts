import * as fs from 'node:fs';
import * as path from 'node:path';
import { APIRequestContext, Page } from '@playwright/test';
import { test, expect } from './helpers/fixtures';
import { adminLogin, dbAll, dbGet, dbRun, ensureAdminAccount, navTo, reloadBoardProjection } from './helpers/admin';
import { REPO_ROOT } from '../support/env';

/**
 * 本地打印-卡4（t_bed38be6）：管理端 UI（打印机 Tab 本地机 + 终端打印分区 + 自检 14 项）+ 三语语言包 + E2E。
 *
 * 设计依据：docs/Design/terminal-direct-printing.md §6.1–§6.6 / §5.5。
 * 覆盖：
 *   L0 语言包 docs/Design/lang/{zh-CN,zh-TW,en-US}.json 追加 §6.6 全部 adm.print.* key，三语键集/占位符一致；
 *   L1 打印机 Tab 本地机：ConnectionType 单选（Usb/Bluetooth 时标签改「Windows 打印队列名」+ 提示）、执行终端必选
 *      （只列启用终端、离线标离线、EnablePrint=false 标 ⚠ 仍可选）、Network 时执行终端置空+置灰、Encoding 只读 GB18030、
 *      保存 → DB/刷新回显；
 *   L2 备打按 ConnectionType 过滤（本地只列本地）+ 提示「V1 备打需与主打印机同连接类型」+ 跨类型被拦（后端 400）映射业务文案；
 *   L3 终端配置页「打印」分区：允许本地打印 / 允许补打 / 打印优先级（0..100）→ PUT /api/Admin/terminals/{uid}/Print；
 *      刷新回显；错误 Reason 映射业务文案（不露 ErrorCode / Reason 原文）；
 *   L4 测试页本地机：提交后轮询 A10 ≤15s，成功态显示「测试页已出纸」；
 *   L5 自检 Tab 14 项（含 EXECUTOR_WITHOUT_PRINTER 低 / PRINTER_NO_EXECUTOR 高）；
 *   L6 三语切换无未译 key；
 *   L7 Viewer 只读（打印页控件禁用 + 只读条；终端管理导航隐藏）。
 */

const OWNER = { user: 'e2e_owner_print4', pass: 'E2e#Pass123', role: 'Owner', name: '店长打印E2E4' };
const VIEWER = { user: 'e2e_viewer_print4', pass: 'E2e#Pass123', role: 'Viewer', name: '看数打印E2E4' };
const TERM_EXPO = 'SCR-EXPO-01';
const TERM_COOK = 'SCR-COOK-01';
const PRINTER_PREFIX = 'E2E-LP-';

/** §6.6 全部 21 个新 key（zh-CN 基准值逐条等于设计文档）。 */
const SECTION_66: Array<[string, string]> = [
  ['adm.print.printer.queueName', 'Windows 打印队列名'],
  ['adm.print.printer.queueNameHint', '与 Windows「打印机和扫描仪」中的队列名一致（大小写不敏感）；测试页可验证'],
  ['adm.print.printer.connectionType.network', '网络（TCP 9100，Master 执行）'],
  ['adm.print.printer.connectionType.usb', 'USB（执行终端本地出单）'],
  ['adm.print.printer.connectionType.bluetooth', '蓝牙（执行终端本地出单）'],
  ['adm.print.printer.executorTerminal', '执行终端'],
  ['adm.print.printer.executorTerminal.networkHint', '网络机由 Master 执行，无需指定终端'],
  ['adm.print.printer.executorTerminal.printDisabled', '未开启本地打印'],
  ['adm.print.printer.onlineHint', '本地机的「在线」只表示执行终端在线，不代表打印机已装好'],
  ['adm.print.printer.test.localEnqueued', '测试任务已发往终端，等待出纸…'],
  ['adm.print.printer.test.localSuccess', '测试页已出纸'],
  ['adm.print.printer.test.localFailed', '测试页失败：{code}（{message}）'],
  ['adm.print.printer.test.localPending', '执行终端未领取（终端离线 / 未开启本地打印）'],
  ['adm.terminal.print.section', '打印'],
  ['adm.terminal.enablePrint', '允许本地打印'],
  ['adm.terminal.enablePrintHint', '仅 Kds.App 作业屏壳可执行本地 USB/蓝牙打印；纯浏览器终端请保持关闭'],
  ['adm.terminal.enableReprint', '允许本屏补打'],
  ['adm.terminal.printPriority', '打印优先级'],
  ['adm.terminal.printPriorityHint', '同档口多台本地机且规则未绑定打印机时，数值大者优先'],
  ['adm.print.selfcheck.executorWithoutPrinter', '屏幕已开启本地打印，但没有绑定本地（USB/蓝牙）打印机'],
  ['adm.print.selfcheck.noExecutor.enablePrintOff', '执行屏幕未开启本地打印'],
];

function loadPacks(): Record<string, Record<string, string>> {
  const dir = path.join(REPO_ROOT, 'docs', 'Design', 'lang');
  const out: Record<string, Record<string, string>> = {};
  for (const code of ['zh-CN', 'zh-TW', 'en-US']) {
    out[code] = JSON.parse(fs.readFileSync(path.join(dir, `${code}.json`), 'utf8')) as Record<string, string>;
  }
  return out;
}

const packs = loadPacks();

function placeholders(v: string): string[] {
  return Array.from(v.matchAll(/\{(\w+)\}/g), (m) => m[1]).sort();
}

interface TerminalRow {
  Uid: string;
  TerminalCode: string;
  EnablePrint: number;
  EnableReprint: number;
  PrintPriority: number;
  ConfigVersion: number;
  IsEnabled: number;
}

interface PrinterRow {
  Uid: string;
  PrinterName: string;
  Model: string | null;
  ConnectionType: string;
  PrinterHost: string | null;
  PrinterPort: number | null;
  ExecutorTerminalId: string | null;
  FallbackPrinterId: string | null;
  PaperWidth: string;
  Encoding: string;
  RenderMode: string;
  IsEnabled: number;
}

function terminalRow(code: string): TerminalRow {
  const row = dbGet<TerminalRow>(
    'SELECT Uid, TerminalCode, EnablePrint, EnableReprint, PrintPriority, ConfigVersion, IsEnabled FROM TerminalConfig WHERE TerminalCode = ?',
    [code],
  );
  if (!row) {
    throw new Error(`找不到终端 ${code}`);
  }
  return row;
}

function printerRow(name: string): PrinterRow | undefined {
  return dbGet<PrinterRow>('SELECT * FROM PrinterConfig WHERE PrinterName = ?', [name]);
}

function deletePrinterByName(name: string): void {
  const rows = dbAll<{ Uid: string }>('SELECT Uid FROM PrinterConfig WHERE PrinterName = ?', [name]);
  for (const row of rows) {
    dbRun('DELETE FROM PrintJob WHERE PrinterId = ?', [row.Uid]);
    dbRun('DELETE FROM PrinterConfig WHERE Uid = ?', [row.Uid]);
  }
}

function cleanupPrinters(): void {
  const rows = dbAll<{ Uid: string }>('SELECT Uid FROM PrinterConfig WHERE PrinterName LIKE ?', [`${PRINTER_PREFIX}%`]);
  for (const row of rows) {
    dbRun('DELETE FROM PrintJob WHERE PrinterId = ?', [row.Uid]);
    dbRun('DELETE FROM PrinterConfig WHERE Uid = ?', [row.Uid]);
  }
}

function resetTerminalPrint(): void {
  dbRun(
    "UPDATE TerminalConfig SET EnablePrint = 0, EnableReprint = 0, PrintPriority = 0 WHERE TerminalCode IN (?, ?)",
    [TERM_EXPO, TERM_COOK],
  );
}

function localPrinterPayload(name: string, executorUid: string, extra: Record<string, unknown> = {}) {
  return {
    PrinterName: name,
    Model: null,
    ConnectionType: 'Usb',
    PrinterHost: null,
    PrinterPort: null,
    ExecutorTerminalId: executorUid,
    OwnerStationId: null,
    PaperWidth: 'Mm58',
    Encoding: 'GB18030',
    RenderMode: 'Image',
    FallbackPrinterId: null,
    IsEnabled: true,
    ...extra,
  };
}

function netPrinterPayload(name: string, extra: Record<string, unknown> = {}) {
  return {
    PrinterName: name,
    Model: null,
    ConnectionType: 'Network',
    PrinterHost: '127.0.0.1',
    PrinterPort: 9101,
    ExecutorTerminalId: null,
    OwnerStationId: null,
    PaperWidth: 'Mm58',
    Encoding: 'GB18030',
    RenderMode: 'Image',
    FallbackPrinterId: null,
    IsEnabled: true,
    ...extra,
  };
}

/** 用已登录页面里的 admSendJson（带会话 + CSRF）直接建打印机，返回 API DTO。 */
async function createPrinterViaApi(page: Page, payload: Record<string, unknown>): Promise<{ Uid: string }> {
  const name = String(payload['PrinterName']);
  deletePrinterByName(name);
  const saved = await page.evaluate(
    async (p) => {
      const fn = (window as unknown as {
        admSendJson: (m: string, path: string, body?: unknown) => Promise<{ Item?: { Uid: string } }>;
      }).admSendJson;
      return await fn('POST', '/api/Admin/Print/Printers', p);
    },
    payload,
  );
  const uid = saved?.Item?.Uid;
  if (!uid) {
    throw new Error('createPrinterViaApi 未返回 Uid');
  }
  return { Uid: uid };
}

function isPrinterWritePost(r: { method(): string; url(): string }): boolean {
  return r.method() === 'POST' && r.url().endsWith('/api/Admin/Print/Printers');
}

function isPrinterWritePut(r: { method(): string; url(): string }): boolean {
  return r.method() === 'PUT' && /\/api\/Admin\/Print\/Printers\/[0-9a-f-]{36}$/i.test(r.url());
}

test.describe('本地打印-卡4：管理端打印机 Tab 本地机 / 终端打印分区 / 自检 14 项 / 三语', () => {
  test.beforeAll(async ({ request }) => {
    ensureAdminAccount(OWNER.user, OWNER.pass, OWNER.role, OWNER.name);
    ensureAdminAccount(VIEWER.user, VIEWER.pass, VIEWER.role, VIEWER.name);
    cleanupPrinters();
    resetTerminalPrint();
    await reloadBoardProjection(request);
  });

  test('L0 三语语言包：§6.6 全部 21 个 key 齐全，三语键集与占位符一致', () => {
    for (const [key, zh] of SECTION_66) {
      expect(packs['zh-CN'][key], `zh-CN 基准值不一致: ${key}`).toBe(zh);
      for (const code of ['zh-CN', 'zh-TW', 'en-US']) {
        const v = packs[code][key];
        expect(typeof v, `${code} 缺 key: ${key}`).toBe('string');
        expect(v.trim().length, `${code} ${key} 空值`).toBeGreaterThan(0);
        expect(v.length, `${code} ${key} 超过 200 字`).toBeLessThanOrEqual(200);
        expect(placeholders(v), `${code} ${key} 占位符不一致`).toEqual(placeholders(zh));
      }
    }
    const keys = (code: string): string[] => Object.keys(packs[code]).sort();
    expect(keys('zh-TW')).toEqual(keys('zh-CN'));
    expect(keys('en-US')).toEqual(keys('zh-CN'));
  });

  test('L1 打印机 Tab：本地机表单（队列名 / 执行终端 / 编码只读）保存落库并刷新回显', async ({ page }) => {
    const expo = terminalRow(TERM_EXPO);
    const name = `${PRINTER_PREFIX}USB-01`;
    deletePrinterByName(name);

    await adminLogin(page, OWNER.user, OWNER.pass);
    await navTo(page, 'print');
    await expect(page.locator('#prPrinters')).toBeVisible();

    await page.locator('#prAddBtn').click();
    await expect(page.locator('#prForm')).toBeVisible();

    // 缺省 Network：执行终端置灰 + 提示、IP/端口可见、名称标签 = 打印机名称
    await expect(page.locator('input[name="prConn"][value="Network"]')).toBeChecked();
    await expect(page.locator('#prExecutor')).toBeDisabled();
    await expect(page.locator('#prExecutorHint')).toContainText(
      packs['zh-CN']['adm.print.printer.executorTerminal.networkHint'],
    );
    await expect(page.locator('#prNetFields')).toBeVisible();
    await expect(page.locator('label[for="prName"]')).toHaveText(packs['zh-CN']['adm.print.printer.name']);

    // 切到 Usb：IP/端口隐藏；名称标签改「Windows 打印队列名」+ 提示；执行终端必选可编辑
    await page.locator('input[name="prConn"][value="Usb"]').check();
    await expect(page.locator('#prNetFields')).toHaveCount(0);
    await expect(page.locator('label[for="prName"]')).toHaveText(packs['zh-CN']['adm.print.printer.queueName']);
    await expect(page.locator('#prNameHint')).toHaveText(packs['zh-CN']['adm.print.printer.queueNameHint']);
    await expect(page.locator('#prExecutor')).toBeEnabled();

    // Encoding 只读 GB18030
    const enc = page.locator('#prEncoding');
    await expect(enc).toHaveValue('GB18030');
    await expect(enc).toHaveAttribute('readonly', '');

    // 执行终端下拉：只列启用终端；离线标离线；EnablePrint=false 标 ⚠ 未开启本地打印 仍可选
    const opts = page.locator('#prExecutor option');
    const optCount = await opts.count();
    expect(optCount).toBeGreaterThanOrEqual(5);
    const expoOpt = page.locator('#prExecutor option', { hasText: TERM_EXPO }).first();
    await expect(expoOpt).toContainText(TERM_EXPO);
    await expect(expoOpt).toContainText(packs['zh-CN']['adm.print.printer.executorTerminal.printDisabled']);
    const expoVal = await expoOpt.getAttribute('value');
    expect(expoVal, '执行终端下拉应有 SCR-EXPO-01').toBeTruthy();
    await expect(page.locator('#prExecutor option:has-text("SCR-ALL-01")')).toHaveCount(1);

    // 备打提示（V1 同连接类型）
    await expect(page.locator('#prFallbackHint')).toContainText(packs['zh-CN']['adm.print.printer.fallbackHint']);

    await page.locator('#prName').fill(name);
    await page.locator('#prModel').fill('XP-80C');
    await page.locator('#prExecutor').selectOption(expoVal!);

    const [req, res] = await Promise.all([
      page.waitForRequest((r) => isPrinterWritePost(r)),
      page.waitForResponse((r) => isPrinterWritePost(r.request())),
      page.locator('#prSaveBtn').click(),
    ]);
    const sent = req.postDataJSON() as Record<string, unknown>;
    expect(sent['PrinterName']).toBe(name);
    expect(sent['ConnectionType']).toBe('Usb');
    expect(String(sent['ExecutorTerminalId']).toLowerCase()).toBe(expo.Uid.toLowerCase());
    expect(sent['Encoding']).toBe('GB18030');
    expect(sent['PaperWidth']).toBe('Mm58');
    expect(sent['RenderMode']).toBe('Image');
    expect(sent['PrinterHost']).toBeNull();
    expect(sent['PrinterPort']).toBeNull();
    expect(res.status()).toBe(200);
    const resBody = (await res.json()) as { ErrorCode?: string; Item?: { Uid?: string } };
    expect(resBody.ErrorCode).toBe('OK');
    const savedUid = String(resBody.Item?.Uid || '').toLowerCase();
    expect(savedUid).toBeTruthy();

    // 落库：类型 / 执行终端 / 队列名 / 编码 GB18030 / 主机与端口为空
    await expect.poll(() => printerRow(name)?.ConnectionType).toBe('Usb');
    const row = printerRow(name)!;
    expect(String(row.ExecutorTerminalId).toLowerCase()).toBe(expo.Uid.toLowerCase());
    expect(row.Encoding).toBe('GB18030');
    expect(row.PrinterHost).toBeNull();
    // PrinterConfig.PrinterPort 列 DDL DEFAULT 9100（+ EF HasDefaultValue）→ 本地机未传端口时落库 9100；前端提交仍是 null
    expect(row.PrinterPort === null || row.PrinterPort === 9100).toBe(true);
    expect(row.Model).toBe('XP-80C');

    // 列表出现新行（连接 USB + 执行终端 TERM-EXPO-01 + 在线列提示）
    const tr = page.locator(`#prListTable tbody tr[data-printer-uid="${savedUid}"]`);
    await expect(tr).toBeVisible();
    await expect(tr).toContainText(name);
    await expect(tr.locator('[data-col="conn"]')).toContainText(packs['zh-CN']['adm.print.printer.connectionType.usb']);
    await expect(tr.locator('[data-col="executor"]')).toContainText(TERM_EXPO);
    await expect(tr.locator('[data-col="encoding"]')).toContainText('GB18030');

    // 刷新回显：仍是本地机，编辑时标签 = 队列名
    await page.reload();
    await navTo(page, 'print');
    const tr2 = page.locator(`#prListTable tbody tr[data-printer-uid="${savedUid}"]`);
    await expect(tr2).toBeVisible();
    await tr2.locator('button[data-act="pr:edit"]').click();
    await expect(page.locator('input[name="prConn"][value="Usb"]')).toBeChecked();
    await expect(page.locator('label[for="prName"]')).toHaveText(packs['zh-CN']['adm.print.printer.queueName']);
    await expect(page.locator('#prName')).toHaveValue(name);
    await expect(page.locator('#prExecutor')).toHaveValue(expoVal!);

    // 编辑里切回 Network：执行终端被置空 + 置灰；IP/端口出现
    await page.locator('input[name="prConn"][value="Network"]').check();
    await expect(page.locator('#prExecutor')).toBeDisabled();
    await expect(page.locator('#prExecutor')).toHaveValue('');
    await expect(page.locator('#prNetFields')).toBeVisible();
    await page.locator('#prCancelBtn').click();
  });

  test('L2 备打按 ConnectionType 过滤 + 跨类型被拦（后端 400 → 业务文案）', async ({ page }) => {
    const expo = terminalRow(TERM_EXPO);
    const cook = terminalRow(TERM_COOK);
    const localA = `${PRINTER_PREFIX}USB-A`;
    const localB = `${PRINTER_PREFIX}USB-B`;
    const netC = `${PRINTER_PREFIX}NET-C`;
    const netD = `${PRINTER_PREFIX}NET-D`;

    await adminLogin(page, OWNER.user, OWNER.pass);
    const a = await createPrinterViaApi(page, localPrinterPayload(localA, expo.Uid));
    const b = await createPrinterViaApi(page, localPrinterPayload(localB, cook.Uid));
    const c = await createPrinterViaApi(page, netPrinterPayload(netC));
    await createPrinterViaApi(page, netPrinterPayload(netD));

    await navTo(page, 'print');
    const trA = page.locator(`#prListTable tbody tr[data-printer-uid="${a.Uid}"]`);
    await expect(trA).toBeVisible();
    await trA.locator('button[data-act="pr:edit"]').click();

    // 本地机的备打下拉只列本地机：含 localB、不含网络机 netC、不含自身 localA
    const fb = page.locator('#prFallback');
    await expect(fb).toContainText(localB);
    await expect(fb).not.toContainText(netC);
    await expect(fb.locator(`option[value="${a.Uid}"]`)).toHaveCount(0);
    await expect(page.locator('#prFallbackHint')).toContainText(packs['zh-CN']['adm.print.printer.fallbackHint']);

    // 网络机的备打下拉只列网络机
    await page.locator('#prCancelBtn').click();
    const trC = page.locator(`#prListTable tbody tr[data-printer-uid="${c.Uid}"]`);
    await expect(trC).toBeVisible();
    await trC.locator('button[data-act="pr:edit"]').click();
    const fbNet = page.locator('#prFallback');
    await expect(fbNet).toContainText(netD);
    await expect(fbNet.locator(`option[value="${c.Uid}"]`)).toHaveCount(0);
    await expect(fbNet).not.toContainText(localA);
    await expect(fbNet).not.toContainText(localB);
    await page.locator('#prCancelBtn').click();

    // 后端真拦截：跨类型备打（本地机挂网络机）→ 400 VALIDATION_FAILED Reason=FallbackConnectionTypeMismatch
    const cross = await page.evaluate(
      async (p) => {
        const fn = (window as unknown as {
          admSendJson: (m: string, path: string, body?: unknown) => Promise<unknown>;
        }).admSendJson;
        try {
          await fn('PUT', `/api/Admin/Print/Printers/${p.uid}`, p.body);
          return { ok: true, reason: '' };
        } catch (err) {
          const e = err as { Reason?: string; ErrorCode?: string };
          return { ok: false, reason: String(e.Reason || ''), code: String(e.ErrorCode || '') };
        }
      },
      { uid: a.Uid, body: localPrinterPayload(localA, expo.Uid, { FallbackPrinterId: c.Uid }) },
    );
    expect(cross.ok).toBe(false);
    expect(cross.reason).toBe('FallbackConnectionTypeMismatch');
    expect(String(printerRow(localA)?.FallbackPrinterId || '')).toBe('');

    // UI 侧：模拟后端返回跨类型被拦 → 表单错误条显示业务文案，不出现 Reason / ErrorCode 原文
    await trA.locator('button[data-act="pr:edit"]').click();
    await page.route('**/api/Admin/Print/Printers/*', (route) => {
      if (route.request().method() !== 'PUT') {
        return route.continue();
      }
      return route.fulfill({
        status: 400,
        contentType: 'application/json',
        body: JSON.stringify({
          ErrorCode: 'VALIDATION_FAILED',
          ErrorMessage: 'validation failed',
          Reason: 'FallbackConnectionTypeMismatch',
        }),
      });
    });
    await page.locator('#prFallback').selectOption(b.Uid);
    await page.locator('#prSaveBtn').click();
    const errBox = page.locator('#prFormErr');
    await expect(errBox).toBeVisible();
    await expect(errBox).toContainText(packs['zh-CN']['adm.print.err.fallbackConnectionTypeMismatch']);
    const errTxt = await errBox.innerText();
    expect(errTxt).not.toContain('FallbackConnectionTypeMismatch');
    expect(errTxt).not.toContain('VALIDATION_FAILED');
    await page.unroute('**/api/Admin/Print/Printers/*');
    await page.locator('#prCancelBtn').click();
    expect(String(printerRow(localA)?.FallbackPrinterId || '')).toBe('');
  });

  test('L3 终端打印分区：允许本地打印 / 允许补打 / 优先级保存回显；错误 Reason 映射业务文案', async ({
    page,
    request,
  }) => {
    const expo = terminalRow(TERM_EXPO);
    const expoName = `${PRINTER_PREFIX}USB-EXP`;
    deletePrinterByName(expoName);

    await adminLogin(page, OWNER.user, OWNER.pass);
    await createPrinterViaApi(page, localPrinterPayload(expoName, expo.Uid));

    // 让出站终端在线口径与快照一致（DB 已改由 API 写入投影）
    await navTo(page, 'terminals');
    const card = page.locator('article.adm-term', { hasText: TERM_EXPO }).first();
    await expect(card).toBeVisible();
    await card.locator('button[data-act="term:edit"]').click();

    const sec = page.locator('#termPrintSec');
    await expect(sec).toBeVisible();
    await expect(sec).toContainText(packs['zh-CN']['adm.terminal.print.section']);
    await expect(sec).toContainText(packs['zh-CN']['adm.terminal.enablePrintHint']);
    await expect(sec).toContainText(packs['zh-CN']['adm.terminal.printPriorityHint']);

    const swPrint = sec.locator('[data-act="term:printEnable"]');
    const swReprint = sec.locator('[data-act="term:printReprint"]');
    const prio = page.locator('#termPrintPriority');
    await expect(swPrint).toHaveAttribute('aria-pressed', 'false');
    await expect(swReprint).toHaveAttribute('aria-pressed', 'false');
    await expect(prio).toHaveValue('0');

    // 已绑本地打印机列表显示该队列名
    await expect(page.locator('#termPrintBound')).toContainText(expoName);

    await swPrint.click();
    await expect(swPrint).toHaveAttribute('aria-pressed', 'true');
    await swReprint.click();
    await expect(swReprint).toHaveAttribute('aria-pressed', 'true');
    await prio.fill('35');

    const [req, res] = await Promise.all([
      page.waitForRequest(
        (r) => r.method() === 'PUT' && /\/api\/Admin\/terminals\/[0-9a-f-]{36}\/Print$/i.test(r.url()),
      ),
      page.waitForResponse(
        (r) =>
          r.request().method() === 'PUT' &&
          /\/api\/Admin\/terminals\/[0-9a-f-]{36}\/Print$/i.test(r.url()),
      ),
      page.locator('#termPrintSave').click(),
    ]);
    expect(req.postDataJSON()).toEqual({ EnablePrint: true, EnableReprint: true, PrintPriority: 35 });
    expect(res.status()).toBe(200);
    expect(((await res.json()) as { ErrorCode?: string }).ErrorCode).toBe('OK');
    await expect(page.locator('#termPrintMsg')).toContainText(packs['zh-CN']['adm.print.terminal.saved']);

    await expect.poll(() => terminalRow(TERM_EXPO).EnablePrint).toBe(1);
    await expect.poll(() => terminalRow(TERM_EXPO).EnableReprint).toBe(1);
    await expect.poll(() => terminalRow(TERM_EXPO).PrintPriority).toBe(35);

    // 刷新回显：重新打开抽屉，三个值都在
    await page.reload();
    await navTo(page, 'terminals');
    await page.locator('article.adm-term', { hasText: TERM_EXPO }).first().locator('button[data-act="term:edit"]').click();
    const sec2 = page.locator('#termPrintSec');
    await expect(sec2.locator('[data-act="term:printEnable"]')).toHaveAttribute('aria-pressed', 'true');
    await expect(sec2.locator('[data-act="term:printReprint"]')).toHaveAttribute('aria-pressed', 'true');
    await expect(page.locator('#termPrintPriority')).toHaveValue('35');

    // 客户端预检：优先级 101（越界）→ 不发请求，业务文案提示
    let p101Called = false;
    const onReq = (r: { method(): string; url(): string }): void => {
      if (r.method() === 'PUT' && /\/Print$/i.test(r.url())) {
        p101Called = true;
      }
    };
    page.on('request', onReq);
    await page.locator('#termPrintPriority').fill('101');
    await page.locator('#termPrintSave').click();
    await expect(page.locator('#termPrintMsg')).toContainText(packs['zh-CN']['adm.print.err.printPriorityOutOfRange']);
    expect(p101Called).toBe(false);
    const msg101 = await page.locator('#termPrintMsg').innerText();
    expect(msg101).not.toContain('PrintPriorityOutOfRange');

    // 服务端 Reason 映射：模拟 PrintPriorityOutOfRange → 业务文案，不露原文
    await page.locator('#termPrintPriority').fill('20');
    await page.route('**/api/Admin/terminals/*/Print', (route) =>
      route.fulfill({
        status: 400,
        contentType: 'application/json',
        body: JSON.stringify({
          ErrorCode: 'VALIDATION_FAILED',
          ErrorMessage: 'validation failed',
          Reason: 'PrintPriorityOutOfRange',
        }),
      }),
    );
    await page.locator('#termPrintSave').click();
    await expect(page.locator('#termPrintMsg')).toContainText(packs['zh-CN']['adm.print.err.printPriorityOutOfRange']);
    const msgSrv = await page.locator('#termPrintMsg').innerText();
    expect(msgSrv).not.toContain('PrintPriorityOutOfRange');
    expect(msgSrv).not.toContain('VALIDATION_FAILED');
    await page.unroute('**/api/Admin/terminals/*/Print');
    page.off('request', onReq);

    // 未绑本地打印机告警（对应自检 EXECUTOR_WITHOUT_PRINTER）：换一台没有绑定本地机的终端，开打印开关即提示
    // 先清掉前面用例绑到 SCR-COOK-01 的本地打印机（L2 的 USB-B），刷新页面让打印机列表缓存同步
    const cook = terminalRow(TERM_COOK);
    for (const row of dbAll<{ Uid: string }>('SELECT Uid FROM PrinterConfig WHERE ExecutorTerminalId = ?', [cook.Uid])) {
      dbRun('DELETE FROM PrintJob WHERE PrinterId = ?', [row.Uid]);
      dbRun('DELETE FROM PrinterConfig WHERE Uid = ?', [row.Uid]);
    }
    await page.locator('.adm-drawer .adm-x').click();
    await page.reload();
    await navTo(page, 'terminals');
    await page.locator('article.adm-term', { hasText: TERM_COOK }).first().locator('button[data-act="term:edit"]').click();
    const secCook = page.locator('#termPrintSec');
    await expect(secCook).toBeVisible();
    if ((await secCook.locator('[data-act="term:printEnable"]').getAttribute('aria-pressed')) !== 'true') {
      await secCook.locator('[data-act="term:printEnable"]').click();
    }
    await expect(page.locator('#termPrintNoPrinter')).toContainText(
      packs['zh-CN']['adm.print.terminal.noPrinterWarn'],
    );
    await page.locator('.adm-drawer .adm-x').click();
    await reloadBoardProjection(request);
  });

  test('L4 测试页（本地机）：提交后轮询 A10，终态 Success 显示「测试页已出纸」', async ({ page, request }) => {
    const expo = terminalRow(TERM_EXPO);
    const name = `${PRINTER_PREFIX}USB-TEST`;

    dbRun('UPDATE TerminalConfig SET EnablePrint = 1, EnableReprint = 0, PrintPriority = 0 WHERE TerminalCode = ?', [
      TERM_EXPO,
    ]);
    await reloadBoardProjection(request);

    await adminLogin(page, OWNER.user, OWNER.pass);
    const created = await createPrinterViaApi(page, localPrinterPayload(name, expo.Uid));

    let polls = 0;
    page.on('request', (r) => {
      if (r.method() === 'GET' && /\/api\/Admin\/Print\/Jobs\/[0-9a-f-]{36}$/i.test(r.url())) {
        polls += 1;
      }
    });

    await navTo(page, 'print');
    const tr = page.locator(`#prListTable tbody tr[data-printer-uid="${created.Uid}"]`);
    await expect(tr).toBeVisible();

    const testBtn = tr.locator('button[data-act="pr:test"]');
    const [a3res] = await Promise.all([
      page.waitForResponse((r) => r.request().method() === 'POST' && /\/Test$/i.test(r.url())),
      testBtn.click(),
    ]);
    const a3 = (await a3res.json()) as { ErrorCode?: string; Reachable?: boolean; PrintJobId?: string };
    expect(a3.ErrorCode).toBe('OK');
    expect(a3.Reachable).toBe(true);
    expect(a3.PrintJobId, 'A3 应返回 PrintJobId').toBeTruthy();

    // 排队中：先显示「测试任务已发往终端，等待出纸…」并开始轮询 A10
    const resBox = page.locator(`#prPrinters [data-test-for="${created.Uid}"]`);
    await expect(resBox).toContainText(packs['zh-CN']['adm.print.printer.test.localEnqueued']);

    // E1 claim + E3 成功回执 → A10 终态 Success
    const e1 = await request.get(`/api/Print/Jobs?terminalId=${expo.Uid}&max=1`);
    expect(e1.status()).toBe(200);
    const e1Body = (await e1.json()) as { Jobs?: Array<{ JobId: string }> };
    expect((e1Body.Jobs || []).some((j) => j.JobId.toLowerCase() === a3.PrintJobId!.toLowerCase())).toBe(true);
    const e3 = await request.post(`/api/Print/Jobs/${a3.PrintJobId}/Result`, {
      data: { TerminalId: expo.Uid, Success: true, ElapsedMs: 12 },
    });
    expect(e3.status()).toBe(200);
    expect(((await e3.json()) as { ErrorCode?: string }).ErrorCode).toBe('OK');

    await expect(resBox).toContainText(packs['zh-CN']['adm.print.printer.test.localSuccess'], { timeout: 20_000 });
    await expect(resBox).toContainText('Image');
    expect(polls, '应至少轮询一次 A10').toBeGreaterThanOrEqual(1);
  });

  test('L5 自检 Tab：14 项（含 EXECUTOR_WITHOUT_PRINTER 低 / PRINTER_NO_EXECUTOR 高）', async ({ page }) => {
    await adminLogin(page, OWNER.user, OWNER.pass);
    const resp = page.waitForResponse((r) => r.url().includes('/api/Admin/Print/SelfCheck'));
    await navTo(page, 'print');
    expect((await resp).status()).toBe(200);

    const tab = page.locator('#prView [data-tab="selfcheck"]');
    await expect(tab).toBeVisible();
    await tab.click();
    await expect(page.locator('#prSelfCheck')).toBeVisible();
    await expect(page.locator('#prTable tbody tr[data-print-code]')).toHaveCount(14);

    const codes = [
      'PRINTER_UNREACHABLE',
      'PRINTER_NO_EXECUTOR',
      'RULE_WITHOUT_PRINTER',
      'TEMPLATE_RENDER_FAIL',
      'ENCODING_MISMATCH',
      'QUEUE_BACKLOG',
      'DEAD_LETTER',
      'RULE_WITHOUT_TEMPLATE',
      'TEMPLATE_NODE_UNSUPPORTED',
      'FONT_MISSING',
      'FONT_LANG_UNSUPPORTED',
      'RENDER_MODE_DOWNGRADED',
      'SECONDARY_LANG_MISSING',
      'EXECUTOR_WITHOUT_PRINTER',
    ];
    for (const code of codes) {
      await expect(page.locator(`#prTable tr[data-print-code="${code}"]`)).toBeVisible();
    }
    const exRow = page.locator('#prTable tr[data-print-code="EXECUTOR_WITHOUT_PRINTER"]');
    await expect(exRow).toContainText(packs['zh-CN']['adm.health.print.EXECUTOR_WITHOUT_PRINTER']);
    await expect(exRow.locator('[data-col="level"]')).toHaveText(packs['zh-CN']['adm.print.selfcheck.level.low']);
    const noExecRow = page.locator('#prTable tr[data-print-code="PRINTER_NO_EXECUTOR"]');
    await expect(noExecRow.locator('[data-col="level"]')).toHaveText(packs['zh-CN']['adm.print.selfcheck.level.high']);
  });

  test('L6 三语切换（zh-CN / zh-TW / en-US）：打印机 Tab / 终端打印分区 / 自检无未译 key', async ({ page }) => {
    const expo = terminalRow(TERM_EXPO);
    await adminLogin(page, OWNER.user, OWNER.pass);
    await navTo(page, 'print');
    await expect(page.locator('#prPrinters')).toBeVisible();

    for (const [lang, code] of [
      ['yue', 'zh-TW'],
      ['en', 'en-US'],
      ['zh', 'zh-CN'],
    ] as Array<[string, string]>) {
      await page.locator('.adm-lang').selectOption(lang);
      await navTo(page, 'print');
      await expect(page.locator('#prView [data-tab="printers"]')).toHaveText(packs[code]['adm.print.printer']);
      await expect(page.locator('#prView [data-tab="selfcheck"]')).toHaveText(packs[code]['adm.print.selfCheck']);

      // 上一轮切到过自检 Tab：每轮先回打印机 Tab 再开新增表单
      await page.locator('#prView [data-tab="printers"]').click();
      await page.locator('#prAddBtn').click();
      await expect(page.locator('label[for="prName"]')).toHaveText(packs[code]['adm.print.printer.name']);
      await expect(page.locator('label[for="prConn"]')).toHaveText(packs[code]['adm.print.printer.connectionType']);
      await expect(page.locator('label[for="prFallback"]')).toHaveText(packs[code]['adm.print.printer.fallback']);
      await expect(page.locator('#prFallbackHint')).toContainText(packs[code]['adm.print.printer.fallbackHint']);
      await expect(page.locator('label[for="prExecutor"]')).toHaveText(packs[code]['adm.print.printer.executorTerminal']);
      await page.locator('input[name="prConn"][value="Usb"]').check();
      await expect(page.locator('label[for="prName"]')).toHaveText(packs[code]['adm.print.printer.queueName']);
      await expect(page.locator('#prNameHint')).toHaveText(packs[code]['adm.print.printer.queueNameHint']);
      const formTxt = await page.locator('#prForm').innerText();
      expect(formTxt, `${code} 打印机表单出现未译 key`).not.toMatch(/adm\.print\./);
      await page.locator('#prCancelBtn').click();

      // 自检 Tab：14 项标题走语言包
      await page.locator('#prView [data-tab="selfcheck"]').click();
      await expect(page.locator('#prTable tr[data-print-code="EXECUTOR_WITHOUT_PRINTER"]')).toContainText(
        packs[code]['adm.health.print.EXECUTOR_WITHOUT_PRINTER'],
      );
      const scTxt = await page.locator('#prSelfCheck').innerText();
      expect(scTxt, `${code} 自检 Tab 出现未译 key`).not.toMatch(/adm\.(print|health)\./);

      // 终端打印分区
      await navTo(page, 'terminals');
      await page.locator('article.adm-term', { hasText: TERM_EXPO }).first().locator('button[data-act="term:edit"]').click();
      const sec = page.locator('#termPrintSec');
      await expect(sec).toContainText(packs[code]['adm.terminal.print.section']);
      await expect(sec).toContainText(packs[code]['adm.terminal.enablePrint']);
      await expect(sec).toContainText(packs[code]['adm.terminal.enablePrintHint']);
      await expect(sec).toContainText(packs[code]['adm.terminal.enableReprint']);
      await expect(sec).toContainText(packs[code]['adm.terminal.printPriority']);
      await expect(sec).toContainText(packs[code]['adm.terminal.printPriorityHint']);
      const secTxt = await sec.innerText();
      expect(secTxt, `${code} 终端打印分区出现未译 key`).not.toMatch(/adm\.(print|terminal)\./);
      await page.locator('.adm-drawer .adm-x').click();
    }

    const used = (await page.evaluate(
      () => (window as unknown as { ADM_USED_KEYS?: string[] }).ADM_USED_KEYS || [],
    )) as string[];
    const missing = (await page.evaluate(
      () => (window as unknown as { ADM_MISSING_KEYS?: string[] }).ADM_MISSING_KEYS || [],
    )) as string[];
    expect(missing).toEqual([]);
    for (const key of used) {
      for (const code of ['zh-CN', 'zh-TW', 'en-US']) {
        expect(typeof packs[code][key], `${code} 缺 key: ${key}`).toBe('string');
      }
    }
  });

  test('L7 Viewer 只读：打印页只读（不可新增/改/测）+ 终端管理导航隐藏', async ({ page }) => {
    const expo = terminalRow(TERM_EXPO);
    await adminLogin(page, OWNER.user, OWNER.pass);
    const created = await createPrinterViaApi(page, localPrinterPayload(`${PRINTER_PREFIX}USB-VIEW`, expo.Uid));

    await page.locator('[data-act="logout"]').click();
    await expect(page.locator('#lgUser')).toBeVisible();
    await adminLogin(page, VIEWER.user, VIEWER.pass);

    await expect(page.locator('.adm-side [data-act="nav"][data-v="print"]')).toBeVisible();
    await expect(page.locator('.adm-side [data-act="nav"][data-v="terminals"]')).toHaveCount(0);

    await navTo(page, 'print');
    await expect(page.locator('#prReadOnly')).toContainText(packs['zh-CN']['adm.settings.readonly']);
    await expect(page.locator('#prAddBtn')).toBeDisabled();
    const tr = page.locator(`#prListTable tbody tr[data-printer-uid="${created.Uid}"]`);
    await expect(tr).toBeVisible();
    await expect(tr.locator('button[data-act="pr:edit"]')).toBeDisabled();
    await expect(tr.locator('button[data-act="pr:test"]')).toBeDisabled();
    await expect(tr.locator('button[data-act="pr:clear"]')).toBeDisabled();
    await expect(tr.locator('button[data-act="pr:del"]')).toBeDisabled();

    // 自检 Tab 只读可看
    await page.locator('#prView [data-tab="selfcheck"]').click();
    await expect(page.locator('#prTable tbody tr[data-print-code]')).toHaveCount(14);
  });

  test.afterAll(async ({ request }) => {
    cleanupPrinters();
    resetTerminalPrint();
    await reloadBoardProjection(request);
  });
});
