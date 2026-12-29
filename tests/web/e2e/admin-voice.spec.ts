import * as fs from 'node:fs';
import * as path from 'node:path';
import { APIRequestContext } from '@playwright/test';
import { test, expect } from './helpers/fixtures';
import { adminLogin, dbGet, dbRun, ensureAdminAccount, navTo, reloadBoardProjection } from './helpers/admin';
import { REPO_ROOT } from '../support/env';

/**
 * 语音播报-卡6（t_103a80b2）：管理端 UI（门店播报落点 + 终端语音开关）+ 三语语言包 + E2E。
 *
 * 覆盖：
 *   V0 语言包 docs/Design/lang/{zh-CN,zh-TW,en-US}.json 新增 §4.15 12 个 key，三语键集/占位符一致；
 *   V1 门店设置页：播报落点 Screen/Master + 指定播报屏（跟随发起屏 = null）→ PUT /api/Admin/StoreConfig/Voice → 刷新回显；
 *   V2 终端卡片：本屏语音开关 + 重复播报次数（1~5）→ PUT /api/Admin/terminals/{uid}/Voice → 刷新回显；
 *   V3 非法值 / 错误 Reason 映射成业务文案（不显示 ErrorCode / Reason 原文）；
 *   V4 三语切换无未译 key（新文案全部来自语言包）；
 *   V5 Viewer 只读（控件禁用 / 保存按钮禁用；终端管理导航按权限隐藏）。
 *
 * 只动种子屏 SCR-EXPO-01 的语音两列 + 门店 StoreConfig 两列，beforeAll/afterAll 复原并重载投影。
 */

const OWNER = { user: 'e2e_owner_voice', pass: 'E2e#Pass123', role: 'Owner', name: '店长语音E2E' };
const VIEWER = { user: 'e2e_viewer_voice', pass: 'E2e#Pass123', role: 'Viewer', name: '看数语音E2E' };
const TARGET_TERM = 'SCR-EXPO-01';

const VOICE_KEYS = [
  'scr.voice.tapToEnable',
  'scr.voice.muted',
  'adm.term.voiceEnable',
  'adm.term.callRepeat',
  'adm.voice.output',
  'adm.voice.output.Screen',
  'adm.voice.output.Master',
  'adm.voice.terminal',
  'adm.voice.terminal.follow',
  'adm.voice.err.invalidOutput',
  'adm.voice.err.terminalNotFound',
  'adm.voice.err.enableVoiceRequired',
] as const;

function loadPacks(): Record<string, Record<string, string>> {
  const dir = path.join(REPO_ROOT, 'docs', 'Design', 'lang');
  const out: Record<string, Record<string, string>> = {};
  for (const code of ['zh-CN', 'zh-TW', 'en-US']) {
    out[code] = JSON.parse(fs.readFileSync(path.join(dir, `${code}.json`), 'utf8')) as Record<string, string>;
  }
  return out;
}

const packs = loadPacks();

function storeVoiceRow(): { VoiceOutput: string; VoiceTerminalId: string | null } {
  return dbGet<{ VoiceOutput: string; VoiceTerminalId: string | null }>(
    'SELECT VoiceOutput, VoiceTerminalId FROM StoreConfig',
  )!;
}

function termVoiceRow(code = TARGET_TERM): { Uid: string; EnableVoice: number; CallRepeatCount: number } {
  return dbGet<{ Uid: string; EnableVoice: number; CallRepeatCount: number }>(
    'SELECT Uid, EnableVoice, CallRepeatCount FROM TerminalConfig WHERE TerminalCode = ?',
    [code],
  )!;
}

async function resetVoice(request: APIRequestContext): Promise<void> {
  dbRun("UPDATE StoreConfig SET VoiceOutput = 'Screen', VoiceTerminalId = NULL");
  dbRun('UPDATE TerminalConfig SET EnableVoice = 1, CallRepeatCount = 1 WHERE TerminalCode = ?', [TARGET_TERM]);
  await reloadBoardProjection(request);
}

function isStoreVoicePut(r: { method(): string; url(): string }): boolean {
  return r.method() === 'PUT' && r.url().endsWith('/api/Admin/StoreConfig/Voice');
}

function isTermVoicePut(r: { method(): string; url(): string }): boolean {
  return r.method() === 'PUT' && /\/api\/Admin\/terminals\/.+\/Voice$/.test(r.url());
}

test.describe('语音播报-卡6：管理端播报落点 / 终端语音开关 / 三语', () => {
  test.beforeAll(async ({ request }) => {
    ensureAdminAccount(OWNER.user, OWNER.pass, OWNER.role, OWNER.name);
    ensureAdminAccount(VIEWER.user, VIEWER.pass, VIEWER.role, VIEWER.name);
    await resetVoice(request);
  });

  test('V0 三语语言包：§4.15 12 个 key 齐全，三语键集与占位符一致', () => {
    for (const key of VOICE_KEYS) {
      for (const code of ['zh-CN', 'zh-TW', 'en-US']) {
        const v = packs[code][key];
        expect(typeof v, `${code} 缺 key: ${key}`).toBe('string');
        expect(v.trim().length, `${code} ${key} 空值`).toBeGreaterThan(0);
        expect(v.length, `${code} ${key} 超过 200 字`).toBeLessThanOrEqual(200);
      }
    }
    // zh-CN 基准值逐条等于设计 §4.15
    expect(packs['zh-CN']['scr.voice.tapToEnable']).toBe('点击任意处开启语音播报');
    expect(packs['zh-CN']['scr.voice.muted']).toBe('本屏静音');
    expect(packs['zh-CN']['adm.term.voiceEnable']).toBe('本屏语音播报');
    expect(packs['zh-CN']['adm.term.callRepeat']).toBe('重复播报次数');
    expect(packs['zh-CN']['adm.voice.output']).toBe('播报落点');
    expect(packs['zh-CN']['adm.voice.output.Screen']).toBe('作业屏本地播放');
    expect(packs['zh-CN']['adm.voice.output.Master']).toBe('主机音箱播报');
    expect(packs['zh-CN']['adm.voice.terminal']).toBe('指定播报屏');
    expect(packs['zh-CN']['adm.voice.terminal.follow']).toBe('跟随发起屏');
    expect(packs['zh-CN']['adm.voice.err.invalidOutput']).toBe('播报落点取值非法');
    expect(packs['zh-CN']['adm.voice.err.terminalNotFound']).toBe('指定的播报屏不存在');
    expect(packs['zh-CN']['adm.voice.err.enableVoiceRequired']).toBe('请指定本屏语音开关');

    // 三语键集全等
    const keys = (code: string): string[] => Object.keys(packs[code]).sort();
    expect(keys('zh-TW')).toEqual(keys('zh-CN'));
    expect(keys('en-US')).toEqual(keys('zh-CN'));
  });

  test('V1 门店播报落点：改 Master 保存 → 刷新回显；指定播报屏落库并回显', async ({ page }) => {
    await adminLogin(page, OWNER.user, OWNER.pass);
    await navTo(page, 'store');

    const out = page.locator('#voiceOutput');
    const termSel = page.locator('#voiceTerminal');
    await expect(out).toBeVisible();
    await expect(page.locator('#voiceSaveBtn')).toBeEnabled();
    await expect(out).toHaveValue('Screen');
    await expect(termSel).toHaveValue('');

    // ① 落点改 Master → PUT /api/Admin/StoreConfig/Voice
    await out.selectOption('Master');
    const [req1, res1] = await Promise.all([
      page.waitForRequest((r) => isStoreVoicePut(r)),
      page.waitForResponse((r) => isStoreVoicePut(r.request())),
      page.locator('#voiceSaveBtn').click(),
    ]);
    expect(req1.postDataJSON()).toEqual({ VoiceOutput: 'Master', VoiceTerminalId: null });
    expect(res1.status()).toBe(200);
    expect(((await res1.json()) as { ErrorCode?: string }).ErrorCode).toBe('OK');
    await expect(page.locator('#voiceMsg')).toContainText(packs['zh-CN']['adm.settings.saved']);
    await expect.poll(() => storeVoiceRow().VoiceOutput).toBe('Master');
    await expect.poll(() => storeVoiceRow().VoiceTerminalId).toBeNull();

    // ② 刷新回显 Master
    await page.reload();
    await expect(page.locator('#voiceOutput')).toHaveValue('Master');
    await expect(page.locator('#voiceTerminal')).toHaveValue('');

    // ③ 切回 Screen + 指定播报屏（种子屏 SCR-EXPO-01）
    const expoUid = termVoiceRow().Uid;
    await page.locator('#voiceOutput').selectOption('Screen');
    const expoVal = await page
      .locator('#voiceTerminal option', { hasText: TARGET_TERM })
      .first()
      .getAttribute('value');
    expect(expoVal, '指定播报屏下拉应包含终端列表').toBeTruthy();
    await page.locator('#voiceTerminal').selectOption(expoVal!);
    const [req2, res2] = await Promise.all([
      page.waitForRequest((r) => isStoreVoicePut(r)),
      page.waitForResponse((r) => isStoreVoicePut(r.request())),
      page.locator('#voiceSaveBtn').click(),
    ]);
    expect((req2.postDataJSON() as { VoiceOutput: string }).VoiceOutput).toBe('Screen');
    expect(
      String((req2.postDataJSON() as { VoiceTerminalId: string | null }).VoiceTerminalId).toLowerCase(),
    ).toBe(expoVal!.toLowerCase());
    expect(res2.status()).toBe(200);
    expect(((await res2.json()) as { ErrorCode?: string }).ErrorCode).toBe('OK');
    await expect.poll(() => storeVoiceRow().VoiceOutput).toBe('Screen');
    await expect
      .poll(() => String(storeVoiceRow().VoiceTerminalId || '').toLowerCase())
      .toBe(expoUid.toLowerCase());

    // ④ 刷新回显指定播报屏
    await page.reload();
    await expect(page.locator('#voiceOutput')).toHaveValue('Screen');
    await expect
      .poll(async () => (await page.locator('#voiceTerminal').inputValue()).toLowerCase())
      .toBe(expoVal!.toLowerCase());
  });

  test('V2 终端语音开关 + 重复播报次数：即时保存落库，刷新回显', async ({ page }) => {
    await adminLogin(page, OWNER.user, OWNER.pass);
    await navTo(page, 'terminals');

    const card = page.locator('article.adm-term', { hasText: TARGET_TERM }).first();
    await expect(card).toBeVisible();
    const swBtn = card.locator('[data-act="term:voiceEnable"]');
    const rep = card.locator('select[data-sel="term:callRepeat"]');
    await expect(swBtn).toHaveAttribute('aria-pressed', 'true');
    await expect(rep).toHaveValue('1');
    expect(await rep.locator('option').allTextContents()).toEqual(['1', '2', '3', '4', '5']);

    // ① 关闭本屏语音 → PUT {EnableVoice:false}
    const [req1, res1] = await Promise.all([
      page.waitForRequest((r) => isTermVoicePut(r)),
      page.waitForResponse((r) => isTermVoicePut(r.request())),
      swBtn.click(),
    ]);
    expect(req1.postDataJSON()).toEqual({ EnableVoice: false });
    expect(res1.status()).toBe(200);
    expect(((await res1.json()) as { ErrorCode?: string }).ErrorCode).toBe('OK');
    await expect.poll(() => termVoiceRow().EnableVoice).toBe(0);
    await expect(card.locator('[data-act="term:voiceEnable"]')).toHaveAttribute('aria-pressed', 'false');

    // ② 重复播报次数改 3 → PUT {EnableVoice:false, CallRepeatCount:3}
    const [req2, res2] = await Promise.all([
      page.waitForRequest((r) => isTermVoicePut(r)),
      page.waitForResponse((r) => isTermVoicePut(r.request())),
      card.locator('select[data-sel="term:callRepeat"]').selectOption('3'),
    ]);
    expect(req2.postDataJSON()).toEqual({ EnableVoice: false, CallRepeatCount: 3 });
    expect(res2.status()).toBe(200);
    expect(((await res2.json()) as { ErrorCode?: string }).ErrorCode).toBe('OK');
    await expect.poll(() => termVoiceRow().CallRepeatCount).toBe(3);

    // ③ 刷新回显（开关关 + 次数 3）
    await page.reload();
    const card2 = page.locator('article.adm-term', { hasText: TARGET_TERM }).first();
    await expect(card2).toBeVisible();
    await expect(card2.locator('[data-act="term:voiceEnable"]')).toHaveAttribute('aria-pressed', 'false');
    await expect(card2.locator('select[data-sel="term:callRepeat"]')).toHaveValue('3');
  });

  test('V3 非法值 / 错误 Reason：映射成业务文案，不显示 ErrorCode / Reason 原文', async ({ page, request }) => {
    // 与 V2 解耦：先把目标屏语音开关复原（V2 已把 SCR-EXPO-01 关掉）
    dbRun('UPDATE TerminalConfig SET EnableVoice = 1, CallRepeatCount = 1 WHERE TerminalCode = ?', [TARGET_TERM]);
    await reloadBoardProjection(request);

    await adminLogin(page, OWNER.user, OWNER.pass);

    // ① 门店落点：InvalidVoiceOutput
    await page.route('**/api/Admin/StoreConfig/Voice', (route) =>
      route.fulfill({
        status: 400,
        contentType: 'application/json',
        body: JSON.stringify({
          ErrorCode: 'VALIDATION_FAILED',
          ErrorMessage: 'validation failed',
          Reason: 'InvalidVoiceOutput',
        }),
      }),
    );
    await navTo(page, 'store');
    await expect(page.locator('#voiceOutput')).toBeVisible();
    await expect(page.locator('#voiceSaveBtn')).toBeEnabled();
    await page.locator('#voiceOutput').selectOption('Master');
    await page.locator('#voiceSaveBtn').click();
    const msg = page.locator('#voiceMsg');
    await expect(msg).toContainText(packs['zh-CN']['adm.voice.err.invalidOutput']);
    const txt1 = await msg.innerText();
    expect(txt1).not.toContain('InvalidVoiceOutput');
    expect(txt1).not.toContain('VALIDATION_FAILED');
    expect(storeVoiceRow().VoiceOutput).toBe('Screen');

    // ② 门店落点：VoiceTerminalNotFound
    await page.unroute('**/api/Admin/StoreConfig/Voice');
    await page.route('**/api/Admin/StoreConfig/Voice', (route) =>
      route.fulfill({
        status: 400,
        contentType: 'application/json',
        body: JSON.stringify({
          ErrorCode: 'VALIDATION_FAILED',
          ErrorMessage: 'validation failed',
          Reason: 'VoiceTerminalNotFound',
        }),
      }),
    );
    await page.locator('#voiceSaveBtn').click();
    await expect(msg).toContainText(packs['zh-CN']['adm.voice.err.terminalNotFound']);
    const txt2 = await msg.innerText();
    expect(txt2).not.toContain('VoiceTerminalNotFound');
    expect(txt2).not.toContain('VALIDATION_FAILED');

    // ③ 终端语音：EnableVoiceRequired
    await page.route('**/api/Admin/terminals/*/Voice', (route) =>
      route.fulfill({
        status: 400,
        contentType: 'application/json',
        body: JSON.stringify({
          ErrorCode: 'VALIDATION_FAILED',
          ErrorMessage: 'validation failed',
          Reason: 'EnableVoiceRequired',
        }),
      }),
    );
    await navTo(page, 'terminals');
    const card = page.locator('article.adm-term', { hasText: TARGET_TERM }).first();
    await expect(card).toBeVisible();
    const swBtn = card.locator('[data-act="term:voiceEnable"]');
    await expect(swBtn).toHaveAttribute('aria-pressed', 'true');
    await swBtn.click();
    const toast = page.locator('#admToast');
    await expect(toast).toContainText(packs['zh-CN']['adm.voice.err.enableVoiceRequired']);
    const txt3 = await toast.innerText();
    expect(txt3).not.toContain('EnableVoiceRequired');
    expect(txt3).not.toContain('VALIDATION_FAILED');
    // 失败不改界面状态
    await expect(card.locator('[data-act="term:voiceEnable"]')).toHaveAttribute('aria-pressed', 'true');
    await expect.poll(() => termVoiceRow().EnableVoice).toBe(1);
  });

  test('V4 三语切换（zh-CN / zh-TW / en-US）：新文案全部走语言包，无未译 key', async ({ page }) => {
    await adminLogin(page, OWNER.user, OWNER.pass);
    for (const [lang, code] of [
      ['yue', 'zh-TW'],
      ['en', 'en-US'],
      ['zh', 'zh-CN'],
    ] as Array<[string, string]>) {
      await page.locator('.adm-lang').selectOption(lang);
      await navTo(page, 'store');
      await expect(page.locator('label[for="voiceOutput"]')).toHaveText(packs[code]['adm.voice.output']);
      await expect(page.locator('#voiceOutput option[value="Screen"]')).toHaveText(
        packs[code]['adm.voice.output.Screen'],
      );
      await expect(page.locator('#voiceOutput option[value="Master"]')).toHaveText(
        packs[code]['adm.voice.output.Master'],
      );
      await expect(page.locator('label[for="voiceTerminal"]')).toHaveText(packs[code]['adm.voice.terminal']);
      await expect(page.locator('#voiceTerminal option[value=""]')).toHaveText(
        packs[code]['adm.voice.terminal.follow'],
      );
      await expect(page.locator('#voiceSaveBtn')).toHaveText(packs[code]['common.action.save']);
      const storeTxt = await page.locator('.adm-wrap').innerText();
      expect(storeTxt, `${code} 门店设置页出现未译 key`).not.toMatch(/adm\.(voice|term)\./);

      await navTo(page, 'terminals');
      const card = page.locator('article.adm-term', { hasText: TARGET_TERM }).first();
      await expect(card).toContainText(packs[code]['adm.term.voiceEnable']);
      await expect(card).toContainText(packs[code]['adm.term.callRepeat']);
      const termTxt = await page.locator('.adm-wrap').innerText();
      expect(termTxt, `${code} 终端页出现未译 key`).not.toMatch(/adm\.(voice|term)\./);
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

  test('V5 Viewer 只读：门店播报页可看但控件禁用、保存不可用；终端管理导航隐藏', async ({ page }) => {
    await adminLogin(page, VIEWER.user, VIEWER.pass);
    await expect(page.locator('.adm-side [data-act="nav"][data-v="store"]')).toBeVisible();
    await expect(page.locator('.adm-side [data-act="nav"][data-v="terminals"]')).toHaveCount(0);

    await navTo(page, 'store');
    await expect(page.locator('#voiceReadOnly')).toContainText(packs['zh-CN']['adm.settings.readonly']);
    await expect(page.locator('#voiceReadOnly')).not.toContainText('CONFIG_EDIT');
    await expect(page.locator('#voiceOutput')).toBeDisabled();
    await expect(page.locator('#voiceTerminal')).toBeDisabled();
    await expect(page.locator('#voiceSaveBtn')).toBeDisabled();
    // 只读仍能回显当前落点
    await expect(page.locator('#voiceOutput')).toHaveValue('Screen');
  });

  test.afterAll(async ({ request }) => {
    await resetVoice(request);
  });
});
