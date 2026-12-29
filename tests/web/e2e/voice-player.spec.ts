import { randomUUID } from 'node:crypto';
import { APIRequestContext, Page } from '@playwright/test';
import { test, expect } from './helpers/fixtures';
import { cancelOrderOnPos } from './helpers/admin';
import { DISH, TERMINAL_ID } from './helpers/ids';
import { createOrder, setSearch, syncTable, tableCard } from './helpers/pos';

/**
 * 语音播报-卡7（t_61c8d4ca）：屏端播放器 VoicePlayer（docs/ProtoType/app.html）+ 解锁提示条。
 *
 * 覆盖设计 §4.12 / §7（B19/B21/B24/B26/B27）：
 *   V1 正常播放：fetch(AudioUrl) 带 X-Kds-DeviceKey、<audio> 设 volume=Volume/100、顺序播 RepeatCount 次 → Ack Played；
 *      断线重连（onreconnected）不补播历史。
 *   V2 音频 404 → Ack Failed/AudioNotFound；其它非 200 → AudioFetchFailed；不播不重试。
 *   V3 自动播放被拦（play() reject NotAllowedError）→ Ack Failed/AutoplayBlocked + 提示条 #voiceUnlock 可见；
 *      用户点击 → 0 音量极短 blob 取得手势许可 → 提示条隐藏、unlocked=true；被拦的那条不补播；后续叫号正常。
 *   V4 同一 CallLogUid 重复投递 → 只播 1 次（不重复 Ack）。
 *   V5 队列容量 4：5 条连续到达 → 第 5 条立即 Ack Failed/PlayQueueFull；前 4 条 FIFO 串行播完。
 *   V6 /Config 新字段与 ConfigChanged：CurrentLang 决定页面语言；EnableCall/EnableVoice/CallRepeatCount 被消费。
 *
 * 桩：SignalR 客户端（js/signalr.min.js）替换成记录 on(...) 处理器的假连接（window.__kdsHubHandlers.VoicePlay 可手动触发）；
 *     <audio> 的 play() 在 init script 里包裹：按 window.__audioPolicy 模拟浏览器自动播放策略与 ended 事件，
 *     并记录每次 play 的 src/volume；音频拉取与 Voice/Ack 走 page.route 拦截，不发真请求。
 */

const DEVICE_KEY = 'e2e-voice-device-key-001';
const AUDIO_BASE = `/api/Terminal/${TERMINAL_ID}/Voice/Audio/`;
const APP_URL = `/app.html?terminal=${encodeURIComponent(TERMINAL_ID)}&deviceKey=${encodeURIComponent(DEVICE_KEY)}`;

/** 8 kHz / 8-bit / 单声道 / 8 采样静音 WAV（44 字节头 + 8 字节数据）。 */
function silentWav(): Buffer {
  const buf = Buffer.alloc(44 + 8);
  buf.write('RIFF', 0, 'ascii');
  buf.writeUInt32LE(36 + 8, 4);
  buf.write('WAVE', 8, 'ascii');
  buf.write('fmt ', 12, 'ascii');
  buf.writeUInt32LE(16, 16);
  buf.writeUInt16LE(1, 20);
  buf.writeUInt16LE(1, 22);
  buf.writeUInt32LE(8000, 24);
  buf.writeUInt32LE(8000, 28);
  buf.writeUInt16LE(1, 32);
  buf.writeUInt16LE(8, 34);
  buf.write('data', 36, 'ascii');
  buf.writeUInt32LE(8, 40);
  return buf;
}

const WAV = silentWav();

/** SignalR 桩：收集 conn.on 注册的处理器；start() 直接成功。 */
const SIGNALR_STUB = `
window.__kdsHubHandlers = {};
window.__kdsHubConn = null;
window.signalR = {
  LogLevel: { Warning: 3 },
  HubConnectionBuilder: function () {
    var handlers = window.__kdsHubHandlers;
    var conn = {
      on: function (name, cb) { handlers[name] = cb; return conn; },
      withUrl: function () { return conn; },
      withAutomaticReconnect: function () { return conn; },
      configureLogging: function () { return conn; },
      build: function () { window.__kdsHubConn = conn; return conn; },
      start: function () { return Promise.resolve(); },
      onreconnecting: function (cb) { conn.__reconnecting = cb; return conn; },
      onreconnected: function (cb) { conn.__reconnected = cb; return conn; },
      onclose: function (cb) { conn.__closed = cb; return conn; },
      fireReconnected: function () { if (conn.__reconnected) conn.__reconnected(); }
    };
    return conn;
  }
};
`;

/**
 * <audio> 桩：
 *   window.__audioPolicy = 'allow'   → play() 立即 resolve，10ms 后派发 ended（顺序播 RepeatCount 次可观察）；
 *   window.__audioPolicy = 'gesture' → 未发生受信任点击前 reject NotAllowedError（模拟自动播放策略）；
 *   window.__audioHold = true        → play() resolve 但不派发 ended（占住单通道队列，用于队列满用例）。
 * 每次 play 记录 { src, volume }。
 */
const AUDIO_STUB = `
(function () {
  window.__audioLog = [];
  window.__audioPolicy = 'allow';
  window.__audioHold = false;
  window.__audioHeld = [];
  window.__userGestureSeen = false;
  document.addEventListener('click', function (ev) { if (ev && ev.isTrusted) { window.__userGestureSeen = true; } }, true);
  var origPlay = HTMLMediaElement.prototype.play;
  HTMLMediaElement.prototype.play = function () {
    window.__audioLog.push({ src: String(this.src || ''), volume: this.volume, at: Date.now() });
    var el = this;
    if (window.__audioHold) {
      window.__audioHeld.push(function () { try { el.dispatchEvent(new Event('ended')); } catch (e) {} });
      return Promise.resolve();
    }
    if (window.__audioPolicy === 'gesture' && !window.__userGestureSeen) {
      return Promise.reject(new DOMException('play() failed because the user did not interact with the document first.', 'NotAllowedError'));
    }
    setTimeout(function () { try { el.dispatchEvent(new Event('ended')); } catch (e) {} }, 10);
    return Promise.resolve();
  };
  window.__releaseHeldAudio = function () {
    window.__audioHold = false;
    var list = window.__audioHeld.splice(0);
    list.forEach(function (fn) { fn(); });
  };
})();
`;

interface AckBody {
  CallLogUid: string;
  Result: string;
  Error?: string | null;
}

interface AudioPlayRecord {
  src: string;
  volume: number;
  at: number;
}

interface AckAttempt {
  at: number;
  status: number;
  body: AckBody;
}

interface VoiceState {
  queue: string[];
  playing: string | null;
  seen: string[];
  unlocked: boolean;
  muted: boolean;
}

interface VoiceRoutes {
  acks: AckBody[];
  ackAttempts: AckAttempt[];
  audioRequests: { url: string; deviceKey: string | null }[];
  setAudioStatus: (status: number) => void;
  audioStatus: () => number;
  failNextAcks: (n: number) => void;
}

function configBody(over: Record<string, unknown> = {}): Record<string, unknown> {
  return {
    ErrorCode: 'OK',
    TerminalId: TERMINAL_ID,
    ConfigVersion: 1,
    IsEnabled: true,
    EnableScreenWindowControls: false,
    CardRows: 0,
    EnableOperate: false,
    SoldOutMode: 'PosConfirm',
    SupportsUnableToCook: true,
    SupportsSoldOut: true,
    EnableCall: true,
    EnableVoice: true,
    CurrentLang: 'zh-CN',
    CallRepeatCount: 1,
    VoiceOutput: 'Screen',
    VoiceTerminalId: null,
    ...over,
  };
}

/** 安装 SignalR / <audio> / Voice/Audio / Voice/Ack /（可选）Config 桩。必须在 page.goto 之前调用。 */
async function installVoiceRoutes(
  page: Page,
  opts: { config?: () => Record<string, unknown>; audioStatus?: () => number } = {},
): Promise<VoiceRoutes> {
  const acks: AckBody[] = [];
  const ackAttempts: AckAttempt[] = [];
  const audioRequests: { url: string; deviceKey: string | null }[] = [];
  let status = opts.audioStatus ? opts.audioStatus() : 200;
  let ackFailRemaining = 0;

  await page.addInitScript({ content: AUDIO_STUB });
  await page.route('**/js/signalr.min.js', (route) =>
    route.fulfill({ status: 200, contentType: 'application/javascript', body: SIGNALR_STUB }),
  );
  await page.route('**/Voice/Audio/**', async (route) => {
    const req = route.request();
    audioRequests.push({ url: req.url(), deviceKey: req.headers()['x-kds-devicekey'] ?? null });
    const code = opts.audioStatus ? opts.audioStatus() : status;
    if (code !== 200) {
      await route.fulfill({
        status: code,
        contentType: 'application/json',
        body: JSON.stringify({ ErrorCode: code === 404 ? 'VOICE_AUDIO_NOT_FOUND' : 'ERR', ErrorMessage: 'stub' }),
      });
      return;
    }
    await route.fulfill({ status: 200, contentType: 'audio/wav', body: WAV });
  });
  await page.route('**/Voice/Ack', async (route) => {
    const body = route.request().postDataJSON() as AckBody;
    if (ackFailRemaining > 0) {
      ackFailRemaining--;
      ackAttempts.push({ at: Date.now(), status: 500, body });
      await route.fulfill({
        status: 500,
        contentType: 'application/json',
        body: JSON.stringify({ ErrorCode: 'INTERNAL_ERROR', ErrorMessage: 'stub' }),
      });
      return;
    }
    ackAttempts.push({ at: Date.now(), status: 200, body });
    acks.push(body);
    await route.fulfill({
      status: 200,
      contentType: 'application/json',
      body: JSON.stringify({ ErrorCode: 'OK', Item: { Accepted: true } }),
    });
  });
  if (opts.config) {
    await page.route(`**/api/Terminal/${TERMINAL_ID}/Config`, (route) =>
      route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify(opts.config!()) }),
    );
  }
  return {
    acks,
    ackAttempts,
    audioRequests,
    setAudioStatus: (s: number) => {
      status = s;
    },
    audioStatus: () => status,
    failNextAcks: (n: number) => {
      ackFailRemaining = n;
    },
  };
}

/** 打开作业屏并等首帧数据落地 + VoicePlay 处理器注册完成（桩连接）。 */
async function gotoVoiceBoard(page: Page, stage?: string): Promise<void> {
  const url = APP_URL + (stage ? `&stage=${encodeURIComponent(stage)}` : '');
  await page.goto(url);
  await expect(page.locator('.wk-top')).toBeVisible();
  await expect(page.locator('.kds-boot')).toHaveCount(0, { timeout: 30_000 });
  await expect(page.locator('.wk-kbdock .wk-q')).toBeVisible();
  await page.waitForFunction(() => {
    const h = (window as any).__kdsHubHandlers;
    return !!(h && typeof h.VoicePlay === 'function');
  });
}

function voiceDto(uid: string, extra: Record<string, unknown> = {}): Record<string, unknown> {
  return {
    CallLogUid: uid,
    Text: 'A05桌，菜品已好',
    Lang: 'zh-CN',
    AudioUrl: `${AUDIO_BASE}${uid}`,
    ContentType: 'audio/wav',
    DurationMs: 100,
    Volume: 60,
    RepeatCount: 3,
    ExpireAt: new Date(Date.now() + 60_000).toISOString(),
    ...extra,
  };
}

async function fireVoicePlay(page: Page, dto: Record<string, unknown>): Promise<void> {
  await page.evaluate((d) => {
    (window as any).__kdsHubHandlers.VoicePlay(d);
  }, dto);
}

async function readAudioLog(page: Page): Promise<AudioPlayRecord[]> {
  return page.evaluate(() => (window as any).__audioLog as AudioPlayRecord[]);
}

async function readVoiceState(page: Page): Promise<VoiceState> {
  return page.evaluate(() => (window as any).KDS_CLIENT.voice() as VoiceState);
}

test.describe('屏端语音播放器 VoicePlayer（t_61c8d4ca）', () => {
  test('V1 正常播放：fetch 带 X-Kds-DeviceKey、volume=Volume/100、RepeatCount 次 → Ack Played；重连不补播', async ({
    page,
  }) => {
    const routes = await installVoiceRoutes(page);
    await gotoVoiceBoard(page);
    const uid = randomUUID();
    await fireVoicePlay(page, voiceDto(uid, { Volume: 60, RepeatCount: 3 }));

    await expect.poll(() => routes.acks.length).toBe(1);
    expect(routes.acks[0]).toEqual({ CallLogUid: uid, Result: 'Played', Error: null });

    // fetch(AudioUrl) 只拉一次，且带 X-Kds-DeviceKey
    expect(routes.audioRequests).toHaveLength(1);
    expect(routes.audioRequests[0].deviceKey).toBe(DEVICE_KEY);
    expect(routes.audioRequests[0].url).toContain(`/Voice/Audio/${uid}`);

    // <audio> 设了 volume=0.6，同一 blob 顺序播 3 次
    const log = await readAudioLog(page);
    expect(log).toHaveLength(3);
    for (const rec of log) {
      expect(rec.volume).toBeCloseTo(0.6, 5);
    }
    expect(new Set(log.map((r) => r.src)).size).toBe(1);

    const state = await readVoiceState(page);
    expect(state.queue).toEqual([]);
    expect(state.playing).toBeNull();
    expect(state.seen).toContain(uid.toLowerCase());

    // 断线重连回调不补播历史 VoicePlay
    await page.evaluate(() => (window as any).__kdsHubConn.fireReconnected());
    await page.waitForTimeout(500);
    expect(await readAudioLog(page)).toHaveLength(3);
    expect(routes.audioRequests).toHaveLength(1);
    expect(routes.acks).toHaveLength(1);
  });

  test('V2 音频 404 → Ack Failed/AudioNotFound；其它非 200 → AudioFetchFailed；不播不重试', async ({ page }) => {
    const routes = await installVoiceRoutes(page);
    routes.setAudioStatus(404);
    await gotoVoiceBoard(page);

    const uid404 = randomUUID();
    await fireVoicePlay(page, voiceDto(uid404));
    await expect.poll(() => routes.acks.length).toBe(1);
    expect(routes.acks[0]).toEqual({ CallLogUid: uid404, Result: 'Failed', Error: 'AudioNotFound' });
    expect(await readAudioLog(page)).toHaveLength(0);
    expect(routes.audioRequests).toHaveLength(1);

    routes.setAudioStatus(500);
    const uid500 = randomUUID();
    await fireVoicePlay(page, voiceDto(uid500));
    await expect.poll(() => routes.acks.length).toBe(2);
    expect(routes.acks[1]).toEqual({ CallLogUid: uid500, Result: 'Failed', Error: 'AudioFetchFailed' });
    expect(await readAudioLog(page)).toHaveLength(0);
    expect(routes.audioRequests).toHaveLength(2);
  });

  test('V3 play() 被拦（NotAllowedError）→ Ack Failed/AutoplayBlocked + 提示条可见；点击解锁后不补播、后续正常', async ({
    page,
  }) => {
    const routes = await installVoiceRoutes(page);
    await gotoVoiceBoard(page);
    await page.evaluate(() => {
      (window as any).__audioPolicy = 'gesture';
    });

    const blockedUid = randomUUID();
    await fireVoicePlay(page, voiceDto(blockedUid, { Volume: 50, RepeatCount: 2 }));

    await expect.poll(() => routes.acks.length).toBe(1);
    expect(routes.acks[0]).toEqual({ CallLogUid: blockedUid, Result: 'Failed', Error: 'AutoplayBlocked' });

    const bar = page.locator('#voiceUnlock');
    await expect(bar).toBeVisible();
    await expect(bar).toHaveText('点击任意处开启语音播报');
    expect((await readVoiceState(page)).unlocked).toBe(false);
    expect(routes.audioRequests).toHaveLength(1);
    const blockedLog = await readAudioLog(page);
    expect(blockedLog).toHaveLength(1);
    expect(blockedLog[0].volume).toBeCloseTo(0.5, 5);

    // 被拦期间不补播：未再拉取、未再 play、未发 Played 回执
    await page.waitForTimeout(300);
    expect(routes.acks).toHaveLength(1);
    expect(routes.audioRequests).toHaveLength(1);
    expect(await readAudioLog(page)).toHaveLength(1);

    // 用户点击（真实输入事件 = 手势）→ 播 0 音量极短 blob 取得许可 → 提示条隐藏
    await bar.click();
    await expect(bar).toBeHidden();
    await expect.poll(async () => (await readVoiceState(page)).unlocked).toBe(true);
    const afterUnlock = await readAudioLog(page);
    expect(afterUnlock).toHaveLength(2);
    expect(afterUnlock[1].volume).toBe(0);

    // 被拦那一条仍未补播
    await page.waitForTimeout(300);
    expect(routes.acks).toHaveLength(1);
    expect(routes.audioRequests).toHaveLength(1);

    // 解锁后后续叫号正常播放
    const nextUid = randomUUID();
    await fireVoicePlay(page, voiceDto(nextUid, { Volume: 80, RepeatCount: 1 }));
    await expect.poll(() => routes.acks.length).toBe(2);
    expect(routes.acks[1]).toEqual({ CallLogUid: nextUid, Result: 'Played', Error: null });
    expect(routes.audioRequests).toHaveLength(2);
  });

  test('V4 同一 CallLogUid 重复（连发 / 播完后再发）只播 1 次、只 Ack 一次', async ({ page }) => {
    const routes = await installVoiceRoutes(page);
    await gotoVoiceBoard(page);
    const uid = randomUUID();
    const dto = voiceDto(uid, { Volume: 100, RepeatCount: 3 });

    // 连发两次：第二次命中 seenCallLogUids → 忽略
    await page.evaluate((d) => {
      const h = (window as any).__kdsHubHandlers;
      h.VoicePlay(d);
      h.VoicePlay(d);
    }, dto);
    await expect.poll(() => routes.acks.length).toBe(1);
    await page.waitForTimeout(200);
    expect(routes.acks).toHaveLength(1);
    expect(routes.audioRequests).toHaveLength(1);
    expect(await readAudioLog(page)).toHaveLength(3);

    // 播完后再投一次：仍忽略（不播不 Ack）
    await fireVoicePlay(page, dto);
    await page.waitForTimeout(300);
    expect(routes.acks).toHaveLength(1);
    expect(routes.audioRequests).toHaveLength(1);
    expect(await readAudioLog(page)).toHaveLength(3);
  });

  test('V5 队列容量 4：5 条连续到达 → 第 5 条立即 Ack Failed/PlayQueueFull；前 4 条 FIFO 串行播完', async ({
    page,
  }) => {
    const routes = await installVoiceRoutes(page);
    await gotoVoiceBoard(page);
    await page.evaluate(() => {
      (window as any).__audioHold = true;
    });

    const uids = [randomUUID(), randomUUID(), randomUUID(), randomUUID(), randomUUID()];
    await page.evaluate((list) => {
      const h = (window as any).__kdsHubHandlers;
      list.forEach((d) => h.VoicePlay(d));
    }, uids.map((uid) => voiceDto(uid, { Volume: 70, RepeatCount: 1 })));

    // 第 5 条：队列满 → 立即 Failed/PlayQueueFull，且不拉音频
    await expect.poll(() => routes.acks.length).toBe(1);
    expect(routes.acks[0]).toEqual({ CallLogUid: uids[4], Result: 'Failed', Error: 'PlayQueueFull' });
    await expect.poll(async () => (await readAudioLog(page)).length).toBe(1);
    await page.waitForTimeout(150);
    expect(routes.audioRequests).toHaveLength(1);
    expect(routes.audioRequests[0].url.endsWith(`${AUDIO_BASE}${uids[0]}`)).toBe(true);
    expect(routes.audioRequests.some((r) => r.url.includes(uids[4]))).toBe(false);

    // 放行：前 4 条按 FIFO 串行播完并依次 Ack Played
    await page.evaluate(() => (window as any).__releaseHeldAudio());
    await expect.poll(() => routes.acks.length).toBe(5);
    const played = routes.acks.filter((a) => a.Result === 'Played');
    expect(played.map((a) => a.CallLogUid)).toEqual(uids.slice(0, 4));
    const fetched = routes.audioRequests.map((r) => r.url);
    expect(fetched).toHaveLength(4);
    uids.slice(0, 4).forEach((uid, i) => expect(fetched[i]).toContain(`/Voice/Audio/${uid}`));
  });

  test('V7 Ack 网络失败重试 1 次（间隔 1s）、仍失败放弃；重试等待不阻塞下一条播放', async ({ page }) => {
    const routes = await installVoiceRoutes(page);
    await gotoVoiceBoard(page);

    // ① 首次 Ack 失败 → 1s 后重试成功
    routes.failNextAcks(1);
    const uidA = randomUUID();
    const uidB = randomUUID();
    await fireVoicePlay(page, voiceDto(uidA, { Volume: 100, RepeatCount: 1 }));
    await expect.poll(() => routes.ackAttempts.length).toBe(1);
    expect(routes.ackAttempts[0].status).toBe(500);
    expect(routes.ackAttempts[0].body).toEqual({ CallLogUid: uidA, Result: 'Played', Error: null });

    // 重试等待期间下一条照播（Ack 不阻塞播放）
    await fireVoicePlay(page, voiceDto(uidB, { Volume: 100, RepeatCount: 1 }));
    await expect.poll(async () => (await readAudioLog(page)).length).toBe(2);
    const log = await readAudioLog(page);
    expect(log[1].at).toBeLessThan(routes.ackAttempts[1] ? routes.ackAttempts[1].at : Date.now() + 1);
    expect(routes.ackAttempts.length).toBe(1);

    await expect.poll(() => routes.ackAttempts.length).toBe(3);
    const retryGap = routes.ackAttempts[1].at - routes.ackAttempts[0].at;
    expect(retryGap).toBeGreaterThanOrEqual(900);
    expect(routes.ackAttempts[1].body).toEqual({ CallLogUid: uidA, Result: 'Played', Error: null });
    expect(routes.ackAttempts[2].body).toEqual({ CallLogUid: uidB, Result: 'Played', Error: null });
    expect(routes.acks).toHaveLength(2);

    // ② 连续两次失败（首失败 + 重试 1 次）→ 放弃，不再重试
    routes.failNextAcks(2);
    const uidC = randomUUID();
    await fireVoicePlay(page, voiceDto(uidC, { Volume: 100, RepeatCount: 1 }));
    await expect.poll(() => routes.ackAttempts.filter((a) => a.body.CallLogUid === uidC).length).toBe(2);
    await page.waitForTimeout(1600);
    const cAttempts = routes.ackAttempts.filter((a) => a.body.CallLogUid === uidC);
    expect(cAttempts).toHaveLength(2);
    expect(cAttempts.every((a) => a.status === 500)).toBe(true);
    expect(routes.acks.filter((a) => a.CallLogUid === uidC)).toHaveLength(0);
  });

  test('V6a /Config.CurrentLang 决定页面文案语言（提示条按该语言渲染）', async ({ page }) => {
    await installVoiceRoutes(page, { config: () => configBody({ CurrentLang: 'en-US' }) });
    await gotoVoiceBoard(page);

    await expect
      .poll(async () => page.evaluate(() => (window as any).KDS_CLIENT.chrome().uiConfig.currentLang))
      .toBe('en-US');
    await expect(page.locator('html')).toHaveAttribute('lang', 'en');
    await expect(page.locator('#voiceUnlock')).toHaveText('Tap anywhere to enable voice announcements');
  });

  test('V6b ConfigChanged 消费 EnableCall/EnableVoice/CallRepeatCount：隐藏叫号按钮 + 显示本屏静音标记', async ({
    page,
    request,
  }) => {
    await syncTable(request, 'v701');
    const order = await createOrder(request, 'v701', [
      { ItemCode: DISH.kungpao.ItemCode, DishName: DISH.kungpao.DishName, Qty: 1 },
    ]);
    try {
      let cfg = configBody();
      await installVoiceRoutes(page, { config: () => cfg });
      await gotoVoiceBoard(page, '待切配');
      await setSearch(page, 'v701');
      await expect(tableCard(page, 'v701')).toBeVisible();
      await expect(page.locator('.wk-call').first()).toBeVisible();
      await expect(page.locator('#voiceMuted')).toBeHidden();

      cfg = configBody({ ConfigVersion: 2, EnableCall: false, EnableVoice: false, CallRepeatCount: 4 });
      await page.evaluate((payload) => {
        (window as any).__kdsHubHandlers.ConfigChanged(payload);
      }, { TerminalId: TERMINAL_ID, ConfigVersion: 2, EnableScreenWindowControls: false, CardRows: 0, EnableCall: false, EnableVoice: false, CallRepeatCount: 4 });

      await expect(page.locator('#voiceMuted')).toBeVisible();
      await expect(page.locator('.wk-call')).toHaveCount(0);
      const ui = await page.evaluate(() => (window as any).KDS_CLIENT.chrome().uiConfig);
      expect(ui.enableCall).toBe(false);
      expect(ui.enableVoice).toBe(false);
      expect(ui.callRepeatCount).toBe(4);
      expect((await readVoiceState(page)).muted).toBe(true);
    } finally {
      await cancelOrderOnPos(request, order.posOrderNo);
    }
  });
});
