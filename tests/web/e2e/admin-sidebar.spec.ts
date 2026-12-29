import { Page } from '@playwright/test';
import { test, expect } from './helpers/fixtures';

/**
 * 卡 t_6fd51d7e：管理端左侧菜单固定（外壳 100vh 应用框架，只有右侧内容区滚动）。
 *
 * 管理端真实登录态不好造，这里用隔离宿主上的一张静态壳（同一套 /css/tokens.css + /css/admin.css）：
 * .adm > .adm-top + .adm-body > .adm-side（多条目，需自己滚） + .adm-canvas（内容高 2000px）。
 * 验收点：滚动内容区后侧栏 / 顶栏的视口坐标不变、document 本身不产生滚动
 * （documentElement.scrollHeight === window.innerHeight、window.scrollY 恒 0）。
 */

const SHELL_PATH = '/e2e-admin-shell.html';

function navGroup(title: string, count: number): string {
  const items = Array.from(
    { length: count },
    (_, i) =>
      `<button class="adm-nav-item${i === 0 && title === '运营' ? ' on' : ''}"><span>${title}-${i + 1}</span></button>`,
  ).join('');
  return `<div class="adm-grp"><div class="adm-grp-hd">${title}</div>${items}</div>`;
}

const SHELL_HTML = `<!DOCTYPE html>
<html lang="zh-CN" data-theme="b">
<head>
<meta charset="UTF-8">
<meta name="viewport" content="width=device-width,initial-scale=1">
<title>KDS 管理端 · 外壳用例</title>
<link rel="stylesheet" href="css/tokens.css">
<link rel="stylesheet" href="css/admin.css">
</head>
<body>
<div class="adm">
  <header class="adm-top">
    <div class="adm-logo">KDS 管理端</div>
    <div class="store"><b>思乐餐厅朝阳店</b> · S001</div>
  </header>
  <div class="adm-body">
    <nav class="adm-side" aria-label="主导航">
      ${navGroup('运营', 14)}
      ${navGroup('配置', 14)}
      ${navGroup('系统', 12)}
    </nav>
    <main class="adm-canvas">
      <div class="adm-wrap">
        <div class="adm-hd"><div><h1>概览</h1><div class="sub">内容区独立滚动用例</div></div></div>
        <div style="height:2000px;background:var(--bg-surface);border:1px solid var(--border)">内容占位 2000px</div>
      </div>
    </main>
  </div>
</div>
</body>
</html>`;

async function openShell(page: Page): Promise<void> {
  await page.route(`**${SHELL_PATH}`, (route) =>
    route.fulfill({ status: 200, contentType: 'text/html; charset=utf-8', body: SHELL_HTML }),
  );
  await page.goto(SHELL_PATH);
  // 样式表就绪（admin.css 生效时 .adm 为 flex 列布局）
  await page.waitForFunction(() => {
    const adm = document.querySelector('.adm');
    return !!adm && getComputedStyle(adm).display === 'flex';
  });
}

test.describe('管理端外壳固定（t_6fd51d7e）', () => {
  test('A1 侧栏固定、顶栏固定、内容区独立滚动', async ({ page }) => {
    await openShell(page);

    const before = await page.evaluate(() => {
      const adm = document.querySelector('.adm') as HTMLElement;
      const side = document.querySelector('.adm-side') as HTMLElement;
      const top = document.querySelector('.adm-top') as HTMLElement;
      const canvas = document.querySelector('.adm-canvas') as HTMLElement;
      const sRect = side.getBoundingClientRect();
      const tRect = top.getBoundingClientRect();
      const cRect = canvas.getBoundingClientRect();
      return {
        admOverflow: getComputedStyle(adm).overflow,
        sideTop: sRect.top,
        sideLeft: sRect.left,
        sideWidth: sRect.width,
        sideScrollH: side.scrollHeight,
        sideClientH: side.clientHeight,
        topTop: tRect.top,
        topH: tRect.height,
        canvasLeft: cRect.left,
        canvasTop: cRect.top,
        canvasScrollH: canvas.scrollHeight,
        canvasClientH: canvas.clientHeight,
        docScrollH: document.documentElement.scrollHeight,
        winH: window.innerHeight,
        winW: window.innerWidth,
      };
    });

    // 默认视口 1366×768：侧栏在左，内容区在右，内容区可滚
    expect(before.canvasScrollH).toBeGreaterThan(before.canvasClientH);
    expect(before.sideLeft).toBe(0);
    expect(before.sideWidth).toBeGreaterThan(150);
    expect(before.canvasLeft).toBeGreaterThanOrEqual(before.sideWidth - 1);
    expect(before.canvasTop).toBeCloseTo(before.topH, 0);
    // 菜单项多 → 侧栏自身可滚（不带动右侧）
    expect(before.sideScrollH).toBeGreaterThan(before.sideClientH);

    // 滚内容区 500px
    const after = await page.evaluate(() => {
      const side = document.querySelector('.adm-side') as HTMLElement;
      const top = document.querySelector('.adm-top') as HTMLElement;
      const canvas = document.querySelector('.adm-canvas') as HTMLElement;
      canvas.scrollTop = 500;
      return {
        canvasScrollTop: canvas.scrollTop,
        sideTop: side.getBoundingClientRect().top,
        topTop: top.getBoundingClientRect().top,
        docScrollH: document.documentElement.scrollHeight,
        winH: window.innerHeight,
        winScrollY: window.scrollY,
        docScrollTop: document.documentElement.scrollTop,
      };
    });

    expect(after.canvasScrollTop).toBe(500);
    // 侧栏 / 顶栏在视口里的位置纹丝不动
    expect(Math.abs(after.sideTop - before.sideTop)).toBeLessThan(1);
    expect(Math.abs(after.sideTop - before.topH)).toBeLessThan(1);
    expect(Math.abs(after.topTop)).toBeLessThan(1);
    // document 不产生滚动：整页高度就是视口高度，window 未滚
    expect(after.docScrollH).toBe(after.winH);
    expect(after.winScrollY).toBe(0);
    expect(after.docScrollTop).toBe(0);

    // 菜单自身滚动不影响内容区 / document
    const sideScrolled = await page.evaluate(() => {
      const side = document.querySelector('.adm-side') as HTMLElement;
      const canvas = document.querySelector('.adm-canvas') as HTMLElement;
      side.scrollTop = 200;
      return {
        sideScrollTop: side.scrollTop,
        sideTop: side.getBoundingClientRect().top,
        canvasScrollTop: canvas.scrollTop,
        winScrollY: window.scrollY,
        docScrollH: document.documentElement.scrollHeight,
        winH: window.innerHeight,
      };
    });
    expect(sideScrolled.sideScrollTop).toBeGreaterThan(0);
    expect(Math.abs(sideScrolled.sideTop - before.sideTop)).toBeLessThan(1);
    expect(sideScrolled.canvasScrollTop).toBe(500);
    expect(sideScrolled.winScrollY).toBe(0);
    expect(sideScrolled.docScrollH).toBe(sideScrolled.winH);
  });

  test('A2 窄屏 ≤900 顶部菜单条固定，仅内容区滚动', async ({ page }) => {
    await page.setViewportSize({ width: 800, height: 600 });
    await openShell(page);

    const before = await page.evaluate(() => {
      const side = document.querySelector('.adm-side') as HTMLElement;
      const top = document.querySelector('.adm-top') as HTMLElement;
      const canvas = document.querySelector('.adm-canvas') as HTMLElement;
      const sRect = side.getBoundingClientRect();
      const tRect = top.getBoundingClientRect();
      const cRect = canvas.getBoundingClientRect();
      return {
        sideTop: sRect.top,
        sideLeft: sRect.left,
        sideWidth: sRect.width,
        sideBottom: sRect.bottom,
        sideDisplay: getComputedStyle(side).display,
        topTop: tRect.top,
        topH: tRect.height,
        canvasLeft: cRect.left,
        canvasTop: cRect.top,
        canvasScrollH: canvas.scrollHeight,
        canvasClientH: canvas.clientHeight,
        docScrollH: document.documentElement.scrollHeight,
        winH: window.innerHeight,
        winW: window.innerWidth,
      };
    });

    // 窄屏：侧栏折成顶部横向分组条（占满宽度、位于顶栏之下、内容区之上）
    expect(before.sideLeft).toBe(0);
    expect(before.sideWidth).toBe(before.winW);
    expect(Math.abs(before.sideTop - before.topH)).toBeLessThan(1);
    expect(before.sideDisplay).toBe('flex');
    expect(before.canvasLeft).toBe(0);
    expect(before.canvasTop).toBeGreaterThanOrEqual(before.sideBottom - 1);
    expect(before.canvasScrollH).toBeGreaterThan(before.canvasClientH);

    const after = await page.evaluate(() => {
      const side = document.querySelector('.adm-side') as HTMLElement;
      const top = document.querySelector('.adm-top') as HTMLElement;
      const canvas = document.querySelector('.adm-canvas') as HTMLElement;
      canvas.scrollTop = 500;
      return {
        canvasScrollTop: canvas.scrollTop,
        sideTop: side.getBoundingClientRect().top,
        topTop: top.getBoundingClientRect().top,
        docScrollH: document.documentElement.scrollHeight,
        winH: window.innerHeight,
        winScrollY: window.scrollY,
        docScrollTop: document.documentElement.scrollTop,
      };
    });

    expect(after.canvasScrollTop).toBe(500);
    // 顶部菜单条 + 顶栏固定不动
    expect(Math.abs(after.sideTop - before.sideTop)).toBeLessThan(1);
    expect(Math.abs(after.topTop)).toBeLessThan(1);
    expect(after.docScrollH).toBe(after.winH);
    expect(after.winScrollY).toBe(0);
    expect(after.docScrollTop).toBe(0);
  });
});
