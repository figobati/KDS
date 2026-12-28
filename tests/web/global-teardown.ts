import { spawnSync } from 'node:child_process';
import * as fs from 'node:fs';
import * as net from 'node:net';
import { DATA_ROOT, HOST_PORT, HOST_STATE_FILE } from './support/env';

/**
 * 结束被测宿主（global-setup 起的 Kds.Api），并等 :5177 释放。
 * 数据目录 tests/web/.tmp 保留供排查，下次运行由 global-setup 清空重建。
 */

function isPortListening(port: number): Promise<boolean> {
  return new Promise((resolve) => {
    const socket = net.connect({ host: '127.0.0.1', port });
    const done = (listening: boolean): void => {
      socket.destroy();
      resolve(listening);
    };
    socket.setTimeout(800);
    socket.once('connect', () => done(true));
    socket.once('timeout', () => done(false));
    socket.once('error', () => done(false));
  });
}

async function waitPortClosed(port: number, timeoutMs: number): Promise<boolean> {
  const deadline = Date.now() + timeoutMs;
  while (Date.now() < deadline) {
    if (!(await isPortListening(port))) {
      return true;
    }
    await new Promise((resolve) => setTimeout(resolve, 200));
  }
  return !(await isPortListening(port));
}

export default async function globalTeardown(): Promise<void> {
  if (!fs.existsSync(HOST_STATE_FILE)) {
    return;
  }
  const state = JSON.parse(fs.readFileSync(HOST_STATE_FILE, 'utf8')) as { pid?: number; port?: number };
  const pid = Number(state.pid);
  const port = Number(state.port ?? HOST_PORT);

  if (Number.isInteger(pid) && pid > 0) {
    try {
      process.kill(pid);
    } catch {
      /* 已退出 */
    }
  }

  let closed = await waitPortClosed(port, 15_000);
  if (!closed && Number.isInteger(pid) && pid > 0) {
    // 兜底：Windows 上强杀整棵进程树
    try {
      spawnSync('taskkill', ['/PID', String(pid), '/T', '/F'], { stdio: 'ignore' });
    } catch {
      /* ignore */
    }
    closed = await waitPortClosed(port, 8_000);
  }

  console.log(
    `[kds-web-host] ${closed ? '已停止' : '未停止（端口仍被占用）'} Kds.Api pid=${pid} port=${port}；` +
      `数据目录保留在 ${DATA_ROOT}（下次运行自动清空）`,
  );
  if (!closed) {
    throw new Error(`Kds.Api 未能停止：端口 ${port} 仍在监听（pid=${pid}）`);
  }
}
