import { randomUUID } from 'node:crypto';
import { Page } from '@playwright/test';
import { test, expect } from './helpers/fixtures';
import { TERMINAL_ID } from './helpers/ids';

/**
 * 语音播报冲突策略-卡3（t_29dad2bd）：屏端 VoicePlayer 双策略（Queue FIFO / Preempt 抢占打断）。
 * 设计 docs/Design/voice-playback-conflict-policy.md §4.6 + §10.1 T8–T11。
 *
 * 覆盖：
 *   T8  抢占主流程（B2）：A(Queue) 在播（hold）→ B(Preempt) → Ack(A,Failed,Preempted) + B 起播 → 释放 → Ack(B,Played)；
 *       探针 lastPolicy/currentPolicy。
 *   T9  B3 循环中被抢（Repeat=3 第 2 次被抢不再续播）；B7 fetch 阶段被抢（只 Preempted，无 AudioFetchFailed/PlayError）；
 *       B4 清排队（A/Q1/Q2 各 Preempted）；B38 刚入队未起播被抢（Q1 不再起播）。
 *   T10 B6 Preempt 连发 6 条 → 0 条 PlayQueueFull，5 Preempted + 1 Played，queue 空。
 *   T11 B10 重推同 CallLogUid 不抢占自己（只 1 次 Played）；B33 缺 ConflictPolicy → Queue 行为。
 *
 * 桩与 voice-player.spec.ts 同思路：signalr 桩（window.__kdsHubHandlers.VoicePlay 手动触发）、
 * <audio>.play() 桩（__audioHold / __audioPlan 控制是否派发 ended）、Voice/Audio 与 Voice/Ack 走 page.route。
 */

const DEVICE_KEY = 'e2e-voice-preempt-key-001';
const AUDIO_BASE = `/api/Terminal/${TERMINAL_ID}/Voice/Audio/`;
const APP_URL = `/app.html?terminal=${encodeURIComponent(TERMINAL_ID)}&deviceKey=${encodeURIComponent(DEVICE_KEY)}`;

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
 *   window.__audioHold = true          → 之后所有 play() 占住（不派发 ended，直到 __releaseHeldAudio()）；
 *   window.__audioPlan = [false, true] → 按「第几次 play（0 起）」逐个指定：true=占住，false=10ms 后派发 ended；
 *   未命中 plan 的 play 回落到 __audioHold 口径（默认 10ms 后 ended）。
 *   window.__audioOnEndedHook(el)      → 派发 ended 后同一 task 内同步回调（造「刚结束、微任务未跑」的窗口）。
 */
const AUDIO_STUB = `
(function () {
  window.__audioLog = [];
  window.__audioPolicy = 'allow';
  window.__audioHold = false;
  window.__audioPlan = null;
  window.__audioPlayCount = 0;
  window.__audioHeld = [];
  window.__audioOnEndedHook = null;
  window.__userGestureSeen = false;
  document.addEventListener('click', function (ev) { if (ev && ev.isTrusted) { window.__userGestureSeen = true; } }, true);
  HTMLMediaElement.prototype.play = function () {
    var idx = window.__audioPlayCount++;
    window.__audioLog.push({ src: String(this.src || ''), volume: this.volume, at: Date.now() });
    var el = this;
    var hold = false;
    if (window.__audioPlan && idx < window.__audioPlan.length) { hold = !!window.__audioPlan[idx]; }
    else { hold = !!window.__audioHold; }
    if (hold) {
      window.__audioHeld.push(function () {
        try { el.dispatchEvent(new Event('ended')); } catch (e) {}
        if (typeof window.__audioOnEndedHook === 'function') { window.__audioOnEndedHook(el); }
      });
      return Promise.resolve();
    }
    if (window.__audioPolicy === 'gesture' && !window.__userGestureSeen) {
      return Promise.reject(new DOMException('play() failed because the user did not interact with the document first.', 'NotAllowedError'));
    }
    setTimeout(function () {
      try { el.dispatchEvent(new Event('ended')); } catch (e) {}
      if (typeof window.__audioOnEndedHook === 'function') { window.__audioOnEndedHook(el); }
    }, 10);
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

interface VoiceState {
  queue: string[];
  playing: string | null;
  seen: string[];
  unlocked: boolean;
  muted: boolean;
  lastPolicy: string | null;
  currentPolicy: string | null | undefined;
}

interface AudioBehavior {
  status?: number;
  delayMs?: number;
}

interface VoiceRoutes {
  acks: AckBody[];
  audioRequests: string[];
}

async function installVoiceRoutes(
  page: Page,
  opts: { audio?: (uid: string) => AudioBehavior | undefined } = {},
): Promise<VoiceRoutes> {
  const acks: AckBody[] = [];
  const audioRequests: string[] = [];

  await page.addInitScript({ content: AUDIO_STUB });
  await page.route('**/js/signalr.min.js', (route) =>
    route.fulfill({ status: 200, contentType: 'application/javascript', body: SIGNALR_STUB }),
  );
  await page.route('**/Voice/Audio/**', async (route) => {
    const url = route.request().url();
    audioRequests.push(url);
    const uid = url.split('/').pop()!.split('?')[0];
    const beh = opts.audio ? opts.audio(uid) : undefined;
    if (beh && beh.delayMs) {
      await new Promise((r) => setTimeout(r, beh.delayMs));
    }
    const code = beh && beh.status ? beh.status : 200;
    try {
      if (code !== 200) {
        await route.fulfill({
          status: code,
          contentType: 'application/json',
          body: JSON.stringify({ ErrorCode: 'ERR', ErrorMessage: 'stub' }),
        });
        return;
      }
      await route.fulfill({ status: 200, contentType: 'audio/wav', body: WAV });
    } catch {
      /* fetch 已被 AbortController 中止：请求已取消，忽略 */
    }
  });
  await page.route('**/Voice/Ack', async (route) => {
    const body = route.request().postDataJSON() as AckBody;
    acks.push(body);
    await route.fulfill({
      status: 200,
      contentType: 'application/json',
      body: JSON.stringify({ ErrorCode: 'OK', Item: { Accepted: true } }),
    });
  });
  return { acks, audioRequests };
}

async function gotoVoiceBoard(page: Page): Promise<void> {
  await page.goto(APP_URL);
  await expect(page.locator('.wk-top')).toBeVisible();
  await expect(page.locator('.kds-boot')).toHaveCount(0, { timeout: 30_000 });
  await expect(page.locator('.wk-kbdock .wk-q')).toBeVisible();
  await page.waitForFunction(() => {
    const h = (window as any).__kdsHubHandlers;
    return !!(h && typeof h.VoicePlay === 'function');
  });
}

function voiceDto(uid: string, policy: string | null | undefined, extra: Record<string, unknown> = {}): Record<string, unknown> {
  const dto: Record<string, unknown> = {
    CallLogUid: uid,
    Text: 'A05桌，菜品已好',
    Lang: 'zh-CN',
    AudioUrl: `${AUDIO_BASE}${uid}`,
    ContentType: 'audio/wav',
    DurationMs: 100,
    Volume: 60,
    RepeatCount: 1,
    ExpireAt: new Date(Date.now() + 60_000).toISOString(),
    ...extra,
  };
  if (policy !== null && policy !== undefined) {
    dto.ConflictPolicy = policy;
  }
  return dto;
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

async function setAudioHold(page: Page, hold: boolean): Promise<void> {
  await page.evaluate((h) => {
    (window as any).__audioHold = h;
  }, hold);
}

test.describe('屏端语音播报冲突策略：Preempt 抢占 / Queue 默认（t_29dad2bd）', () => {
  test('T8 抢占主流程（B2）：A(Queue) 在播被 B(Preempt) 打断 → Ack(A,Failed,Preempted) + B 起播 → 释放 → Ack(B,Played)', async ({
    page,
  }) => {
    const routes = await installVoiceRoutes(page);
    await gotoVoiceBoard(page);
    await setAudioHold(page, true);

    const uidA = randomUUID();
    const uidB = randomUUID();

    // ① A(Queue) 起播并占住在播（hold）
    await fireVoicePlay(page, voiceDto(uidA, 'Queue', { RepeatCount: 1 }));
    await expect.poll(async () => (await readAudioLog(page)).length).toBe(1);
    await expect.poll(async () => (await readVoiceState(page)).playing).toBe(uidA);
    let state = await readVoiceState(page);
    expect(state.lastPolicy).toBe('Queue');
    expect(state.currentPolicy).toBe('Queue');
    expect(routes.acks).toHaveLength(0);

    // ② B(Preempt) 到达：A 立即被停 + Ack Failed/Preempted；B 起播
    await fireVoicePlay(page, voiceDto(uidB, 'Preempt', { RepeatCount: 1 }));
    await expect.poll(() => routes.acks.length).toBe(1);
    expect(routes.acks[0]).toEqual({ CallLogUid: uidA, Result: 'Failed', Error: 'Preempted' });

    await expect.poll(async () => (await readAudioLog(page)).length).toBe(2);
    state = await readVoiceState(page);
    expect(state.playing).toBe(uidB);
    expect(state.lastPolicy).toBe('Preempt');
    expect(state.currentPolicy).toBe('Preempt');
    expect(state.queue).toEqual([]);

    // ③ 释放 B 的音频 → B 播完 Ack Played；A 不产生第二份 Ack
    await page.evaluate(() => (window as any).__releaseHeldAudio());
    await expect.poll(() => routes.acks.length).toBe(2);
    expect(routes.acks[1]).toEqual({ CallLogUid: uidB, Result: 'Played', Error: null });
    await page.waitForTimeout(200);
    expect(routes.acks).toHaveLength(2);
    expect(routes.acks.filter((a) => a.CallLogUid === uidA)).toHaveLength(1);
    state = await readVoiceState(page);
    expect(state.playing).toBeNull();
    expect(state.queue).toEqual([]);
    // 音频只拉过 A、B 两条（被抢的 A 不重拉）
    expect(routes.audioRequests).toHaveLength(2);
  });

  test('T9-B3 循环中被抢：A(Repeat=3) 第 2 次循环被 B(Preempt) 打断 → 不续播第 3 次；B(Repeat=2) 播满 2 次', async ({
    page,
  }) => {
    const routes = await installVoiceRoutes(page);
    await gotoVoiceBoard(page);
    // play#0（A 第 1 次）自动 ended；play#1（A 第 2 次）占住；之后的 play（B）自动 ended
    await page.evaluate(() => {
      (window as any).__audioPlan = [false, true];
    });

    const uidA = randomUUID();
    const uidB = randomUUID();
    await fireVoicePlay(page, voiceDto(uidA, 'Queue', { RepeatCount: 3 }));

    // 等 A 进入第 2 次循环（第 2 次 play 已被记录且占住）
    await expect.poll(async () => (await readAudioLog(page)).length).toBe(2);
    expect(routes.acks).toHaveLength(0);
    expect((await readVoiceState(page)).playing).toBe(uidA);

    await fireVoicePlay(page, voiceDto(uidB, 'Preempt', { RepeatCount: 2 }));
    await expect.poll(() => routes.acks.length).toBe(2);
    expect(routes.acks[0]).toEqual({ CallLogUid: uidA, Result: 'Failed', Error: 'Preempted' });
    expect(routes.acks[1]).toEqual({ CallLogUid: uidB, Result: 'Played', Error: null });

    // A 只播了 2 次（无第 3 次）；B 播满 2 次；不叠音（先 pause A 再起播 B）
    const log = await readAudioLog(page);
    expect(log).toHaveLength(4);
    expect(log[0].src).toBe(log[1].src);
    expect(log[2].src).not.toBe(log[1].src);
    expect(log[2].src).toBe(log[3].src);

    await page.waitForTimeout(300);
    expect(routes.acks).toHaveLength(2);
    expect(routes.acks.filter((a) => a.CallLogUid === uidA)).toHaveLength(1);
    expect(routes.acks.some((a) => a.Result === 'Played' && a.CallLogUid === uidA)).toBe(false);
  });

  test('T9-B7 fetch 阶段被抢：延迟音频 + Preempt → 只 Ack Failed/Preempted，无 AudioFetchFailed/PlayError；B 正常 Played', async ({
    page,
  }) => {
    const uidA = randomUUID();
    const uidB = randomUUID();
    const routes = await installVoiceRoutes(page, {
      audio: (uid) => (uid === uidA ? { delayMs: 800 } : undefined),
    });
    await gotoVoiceBoard(page);

    // ① A(Queue) 进入 fetch（路由延迟 800ms，尚未建 Audio）
    await fireVoicePlay(page, voiceDto(uidA, 'Queue', { RepeatCount: 1 }));
    await expect.poll(() => routes.audioRequests.length).toBe(1);
    expect(routes.audioRequests[0]).toContain(uidA);

    // ② B(Preempt) 到达：abort fetch → 只发 A Preempted；B 起播并 Played
    await fireVoicePlay(page, voiceDto(uidB, 'Preempt', { RepeatCount: 1 }));
    await expect.poll(() => routes.acks.length).toBe(2);
    expect(routes.acks[0]).toEqual({ CallLogUid: uidA, Result: 'Failed', Error: 'Preempted' });
    expect(routes.acks[1]).toEqual({ CallLogUid: uidB, Result: 'Played', Error: null });

    // ③ 被抢的 A 不得被误记 AudioFetchFailed / PlayError，也不得再起播
    await page.waitForTimeout(1000);
    expect(routes.acks.filter((a) => a.CallLogUid === uidA)).toEqual([
      { CallLogUid: uidA, Result: 'Failed', Error: 'Preempted' },
    ]);
    expect(routes.acks.some((a) => a.Error === 'AudioFetchFailed' || a.Error === 'PlayError')).toBe(false);
    const log = await readAudioLog(page);
    expect(log).toHaveLength(1);
    expect((await readVoiceState(page)).playing).toBeNull();
  });

  test('T9-B4 抢占清排队（混合态）：A 在播 + Q1/Q2 排队 → B(Preempt) → A/Q1/Q2 按 FIFO 各 Preempted；只有 B 播放', async ({
    page,
  }) => {
    const routes = await installVoiceRoutes(page);
    await gotoVoiceBoard(page);
    await setAudioHold(page, true);

    const uidA = randomUUID();
    const uidQ1 = randomUUID();
    const uidQ2 = randomUUID();
    const uidB = randomUUID();

    await fireVoicePlay(page, voiceDto(uidA, 'Queue', { RepeatCount: 1 }));
    await expect.poll(async () => (await readVoiceState(page)).playing).toBe(uidA);
    await fireVoicePlay(page, voiceDto(uidQ1, 'Queue', { RepeatCount: 1 }));
    await fireVoicePlay(page, voiceDto(uidQ2, 'Queue', { RepeatCount: 1 }));
    await expect.poll(async () => (await readVoiceState(page)).queue).toEqual([uidQ1, uidQ2]);

    await fireVoicePlay(page, voiceDto(uidB, 'Preempt', { RepeatCount: 1 }));
    await expect.poll(async () => (await readVoiceState(page)).playing).toBe(uidB);
    expect((await readVoiceState(page)).queue).toEqual([]);

    // A → Q1 → Q2 依次 Preempted（FIFO）
    await expect.poll(() => routes.acks.length).toBe(3);
    expect(routes.acks).toEqual([
      { CallLogUid: uidA, Result: 'Failed', Error: 'Preempted' },
      { CallLogUid: uidQ1, Result: 'Failed', Error: 'Preempted' },
      { CallLogUid: uidQ2, Result: 'Failed', Error: 'Preempted' },
    ]);

    // Q1/Q2 从未拉音频、从未起播
    expect(routes.audioRequests).toHaveLength(2);
    expect(routes.audioRequests.some((u) => u.includes(uidQ1) || u.includes(uidQ2))).toBe(false);

    await page.evaluate(() => (window as any).__releaseHeldAudio());
    await expect.poll(() => routes.acks.length).toBe(4);
    expect(routes.acks[3]).toEqual({ CallLogUid: uidB, Result: 'Played', Error: null });
    await page.waitForTimeout(300);
    expect(routes.acks).toHaveLength(4);
  });

  test('T9-B38 刚入队未起播被抢：Q1 被清 → Preempted 且不再起播；B 起播 Played', async ({ page }) => {
    const routes = await installVoiceRoutes(page);
    await gotoVoiceBoard(page);

    const uidA = randomUUID();
    const uidQ1 = randomUUID();
    const uidB = randomUUID();

    // 在 A 的 ended 派发后、微任务尚未跑完的同一 task 内推 Q1 + B(Preempt)
    await page.evaluate(
      (payload) => {
        (window as any).__b38Q = payload.q;
        (window as any).__b38B = payload.b;
        (window as any).__audioOnEndedHook = function () {
          const h = (window as any).__kdsHubHandlers;
          if (!(window as any).__b38Fired) {
            (window as any).__b38Fired = true;
            h.VoicePlay((window as any).__b38Q);
            h.VoicePlay((window as any).__b38B);
          }
        };
      },
      { q: voiceDto(uidQ1, 'Queue', { RepeatCount: 1 }), b: voiceDto(uidB, 'Preempt', { RepeatCount: 1 }) },
    );

    await fireVoicePlay(page, voiceDto(uidA, 'Queue', { RepeatCount: 1 }));

    await expect.poll(() => routes.acks.length).toBe(3);
    expect(routes.acks.filter((a) => a.CallLogUid === uidQ1)).toEqual([
      { CallLogUid: uidQ1, Result: 'Failed', Error: 'Preempted' },
    ]);
    expect(routes.acks[2]).toEqual({ CallLogUid: uidB, Result: 'Played', Error: null });

    // Q1 从未拉音频、从未起播
    expect(routes.audioRequests.some((u) => u.includes(uidQ1))).toBe(false);
    const log = await readAudioLog(page);
    expect(log).toHaveLength(2); // A 1 次 + B 1 次
    await page.waitForTimeout(300);
    expect(routes.acks).toHaveLength(3);
    expect((await readVoiceState(page)).queue).toEqual([]);
  });

  test('T10 连续 6 条 Preempt：0 条 PlayQueueFull，5 Preempted + 1 Played，queue 空', async ({ page }) => {
    const routes = await installVoiceRoutes(page);
    await gotoVoiceBoard(page);
    await setAudioHold(page, true);

    const uids = Array.from({ length: 6 }, () => randomUUID());
    for (const uid of uids) {
      await fireVoicePlay(page, voiceDto(uid, 'Preempt', { RepeatCount: 1 }));
      await page.waitForTimeout(80);
    }

    // 前 5 条各 Preempted（P6 仍在播，hold）
    await expect.poll(() => routes.acks.length).toBe(5);
    expect(routes.acks).toEqual(uids.slice(0, 5).map((u) => ({ CallLogUid: u, Result: 'Failed', Error: 'Preempted' })));
    let state = await readVoiceState(page);
    expect(state.playing).toBe(uids[5]);
    expect(state.queue).toEqual([]);

    // 释放 → P6 播完 Played
    await page.evaluate(() => (window as any).__releaseHeldAudio());
    await expect.poll(() => routes.acks.length).toBe(6);
    expect(routes.acks[5]).toEqual({ CallLogUid: uids[5], Result: 'Played', Error: null });
    expect(routes.acks.filter((a) => a.Error === 'PlayQueueFull')).toHaveLength(0);
    expect(routes.acks.filter((a) => a.Result === 'Played')).toHaveLength(1);
    expect(routes.acks.filter((a) => a.Error === 'Preempted')).toHaveLength(5);
    state = await readVoiceState(page);
    expect(state.queue).toEqual([]);
    expect(state.playing).toBeNull();
  });

  test('T11-B10 重推同 CallLogUid（Preempt）不抢占自己：忽略、不 pause、不二次 Ack、只 1 次 Played', async ({ page }) => {
    const routes = await installVoiceRoutes(page);
    await gotoVoiceBoard(page);
    await setAudioHold(page, true);

    const uidA = randomUUID();
    await fireVoicePlay(page, voiceDto(uidA, 'Queue', { RepeatCount: 1 }));
    await expect.poll(async () => (await readVoiceState(page)).playing).toBe(uidA);
    await expect.poll(async () => (await readAudioLog(page)).length).toBe(1);

    // 重推同一条（改为 Preempt）：seen 命中 → 忽略
    await fireVoicePlay(page, voiceDto(uidA, 'Preempt', { RepeatCount: 1 }));
    await page.waitForTimeout(200);
    expect(routes.acks).toHaveLength(0);
    expect(await readAudioLog(page)).toHaveLength(1);
    expect((await readVoiceState(page)).playing).toBe(uidA);
    expect(routes.audioRequests).toHaveLength(1);

    // A 继续播完 → 只一次 Ack Played
    await page.evaluate(() => (window as any).__releaseHeldAudio());
    await expect.poll(() => routes.acks.length).toBe(1);
    expect(routes.acks[0]).toEqual({ CallLogUid: uidA, Result: 'Played', Error: null });
    await page.waitForTimeout(200);
    expect(routes.acks).toHaveLength(1);
  });

  test('T11-B33 缺 ConflictPolicy / 空串 / null → 按 Queue：入队等 A 播完，不抢占', async ({ page }) => {
    const routes = await installVoiceRoutes(page);
    await gotoVoiceBoard(page);
    await setAudioHold(page, true);

    const uidA = randomUUID();
    const uidB = randomUUID();
    const uidC = randomUUID();

    await fireVoicePlay(page, voiceDto(uidA, null, { RepeatCount: 1 })); // 缺字段
    await expect.poll(async () => (await readVoiceState(page)).playing).toBe(uidA);
    expect((await readVoiceState(page)).lastPolicy).toBe('Queue');

    await fireVoicePlay(page, voiceDto(uidB, '', { RepeatCount: 1 })); // 空串
    await fireVoicePlay(page, voiceDto(uidC, undefined, { RepeatCount: 1 })); // undefined
    await expect.poll(async () => (await readVoiceState(page)).queue).toEqual([uidB, uidC]);
    expect((await readVoiceState(page)).playing).toBe(uidA);
    expect(routes.acks).toHaveLength(0);
    expect((await readVoiceState(page)).lastPolicy).toBe('Queue');

    // 释放：三条按 FIFO 依次播完，各一次 Played，无 Preempted
    await page.evaluate(() => (window as any).__releaseHeldAudio());
    await expect.poll(() => routes.acks.length).toBe(3);
    expect(routes.acks).toEqual([
      { CallLogUid: uidA, Result: 'Played', Error: null },
      { CallLogUid: uidB, Result: 'Played', Error: null },
      { CallLogUid: uidC, Result: 'Played', Error: null },
    ]);
  });
});
