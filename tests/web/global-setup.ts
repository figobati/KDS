import { spawn, spawnSync, ChildProcess } from 'node:child_process';
import * as fs from 'node:fs';
import * as net from 'node:net';
import * as path from 'node:path';
import {
  API_EXE,
  API_PROJECT,
  DATA_ROOT,
  DEFAULT_TERMINAL_ID,
  HOST_BASE_URL,
  HOST_PORT,
  HOST_STATE_FILE,
  HOST_STDERR_LOG,
  HOST_STDOUT_LOG,
  REPO_ROOT,
  STATIC_ROOT,
  TMP_DIR,
} from './support/env';

/**
 * 前端测试的隔离宿主（t_e1ec3e80）：
 *   清空 tests/web/.tmp → 确保 Kds.Api Release 产物最新 → 以独立端口 5177 + 独立 SQLite（.tmp/data/kds.db）
 *   起一个 Kds.Api（Console profile、静态根指向 docs/ProtoType）→ 等 /ActiveItems 就绪。
 * 不碰 :5000、不碰仓库根 data/kds.db。进程由 global-teardown 结束。
 */

const READY_TIMEOUT_MS = 180_000;
const log = (msg: string): void => console.log(`[kds-web-host] ${msg}`);

/** 端口是否已被监听（能连上 = 被占用）。 */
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

/** 找 src/ 下最新的源文件时间（跳过 bin / obj / node_modules）。 */
function newestSourceMtime(dir: string): number {
  let newest = 0;
  const skip = new Set(['bin', 'obj', 'node_modules', '.git']);
  const stack = [dir];
  while (stack.length > 0) {
    const cur = stack.pop()!;
    let entries: fs.Dirent[];
    try {
      entries = fs.readdirSync(cur, { withFileTypes: true });
    } catch {
      continue;
    }
    for (const entry of entries) {
      const full = path.join(cur, entry.name);
      if (entry.isDirectory()) {
        if (!skip.has(entry.name)) {
          stack.push(full);
        }
        continue;
      }
      if (/\.(cs|csproj|json|props|targets)$/i.test(entry.name)) {
        try {
          newest = Math.max(newest, fs.statSync(full).mtimeMs);
        } catch {
          /* ignore */
        }
      }
    }
  }
  return newest;
}

/** 保证 Release 产物存在且不旧于 src/ 源码；否则先 dotnet build。 */
function ensureHostBinary(): void {
  const exeMtime = fs.existsSync(API_EXE) ? fs.statSync(API_EXE).mtimeMs : 0;
  const srcMtime = newestSourceMtime(path.join(REPO_ROOT, 'src'));
  const force = process.env.KDS_WEB_REBUILD === '1';
  if (!force && exeMtime > 0 && exeMtime >= srcMtime) {
    log(`复用已有 Release 产物：${API_EXE}`);
    return;
  }
  log(`构建 Kds.Api（Release）→ ${API_PROJECT}`);
  const result = spawnSync('dotnet', ['build', API_PROJECT, '-c', 'Release', '--nologo', '-v', 'minimal'], {
    cwd: REPO_ROOT,
    stdio: 'inherit',
  });
  if (result.error) {
    throw new Error(`无法执行 dotnet build：${result.error.message}`);
  }
  if (result.status !== 0) {
    throw new Error(`dotnet build 失败（exit=${result.status}）`);
  }
  if (!fs.existsSync(API_EXE)) {
    throw new Error(`构建完成但找不到 ${API_EXE}`);
  }
}

/** 轮询 /ActiveItems 直到宿主就绪；中途退出立即失败并带日志尾巴。 */
async function waitForReady(child: ChildProcess): Promise<void> {
  const url = `${HOST_BASE_URL}/api/Terminal/${DEFAULT_TERMINAL_ID}/ActiveItems`;
  const deadline = Date.now() + READY_TIMEOUT_MS;
  let last = '';
  while (Date.now() < deadline) {
    if (child.exitCode !== null) {
      throw new Error(`Kds.Api 启动后提前退出（exit=${child.exitCode}）\n${tailLogs()}`);
    }
    try {
      const res = await fetch(url, { signal: AbortSignal.timeout(3000) });
      if (res.ok) {
        const body = (await res.json()) as { ErrorCode?: string };
        if (body.ErrorCode === 'OK') {
          return;
        }
        last = `ErrorCode=${body.ErrorCode}`;
      } else {
        last = `HTTP ${res.status}`;
      }
    } catch (err) {
      last = (err as Error).message;
    }
    await new Promise((resolve) => setTimeout(resolve, 400));
  }
  throw new Error(`Kds.Api 在 ${READY_TIMEOUT_MS}ms 内未就绪（最后一次：${last}）\n${tailLogs()}`);
}

function tailLogs(): string {
  const read = (file: string): string => {
    try {
      return fs.readFileSync(file, 'utf8').split(/\r?\n/).slice(-25).join('\n');
    } catch {
      return '';
    }
  };
  return `--- host.stdout.log ---\n${read(HOST_STDOUT_LOG)}\n--- host.stderr.log ---\n${read(HOST_STDERR_LOG)}`;
}

export default async function globalSetup(): Promise<void> {
  if (await isPortListening(HOST_PORT)) {
    throw new Error(
      `端口 ${HOST_PORT} 已被占用：被测宿主必须独占该端口（不是 :5000）。` +
        `请先停掉占用进程（netstat -ano | findstr :${HOST_PORT}）或用 KDS_WEB_PORT 换端口。`,
    );
  }

  // 每次运行都从空数据目录开始：全新 SQLite + 自动迁移 + 种子
  try {
    fs.rmSync(TMP_DIR, { recursive: true, force: true });
  } catch (err) {
    throw new Error(`清空 ${TMP_DIR} 失败（上一次的宿主进程可能还占着数据库？）：${(err as Error).message}`);
  }
  fs.mkdirSync(DATA_ROOT, { recursive: true });

  ensureHostBinary();

  const env: NodeJS.ProcessEnv = {
    ...process.env,
    // 独立端口 + 独立数据根；:5000 与 data/kds.db 一概不碰
    KDS_Kds__Port: String(HOST_PORT),
    // 只绑 127.0.0.1（HOST_BASE_URL 本来就是 127.0.0.1），省得 playwright 宿主在 Windows 防火墙弹授权
    KDS_Kds__ListenLoopbackOnly: 'true',
    KDS_Kds__RuntimeProfile: 'Console',
    KDS_Kds__UseWindowsService: 'false',
    KDS_Kds__DataRoot: DATA_ROOT,
    KDS_Kds__DatabasePath: path.join(DATA_ROOT, 'kds.db'),
    KDS_Kds__LogsPath: path.join(DATA_ROOT, 'logs'),
    KDS_Kds__BackupPath: path.join(DATA_ROOT, 'backup'),
    KDS_Kds__SiteConfigPath: path.join(DATA_ROOT, 'config', 'kds.json'),
    KDS_Kds__StaticRoot: STATIC_ROOT,
    KDS_Kds__ServeStaticFiles: 'true',
    // 演示订单关闭：数据全由用例 POST /api/Pos/Events 造，避免与种子演示单抢桌台
    KDS_Kds__SeedDemoOrders: 'false',
  };

  const stdoutFd = fs.openSync(HOST_STDOUT_LOG, 'a');
  const stderrFd = fs.openSync(HOST_STDERR_LOG, 'a');
  log(`启动 Kds.Api：port=${HOST_PORT} dataRoot=${DATA_ROOT} staticRoot=${STATIC_ROOT}`);
  const child = spawn(API_EXE, [], {
    cwd: REPO_ROOT,
    env,
    stdio: ['ignore', stdoutFd, stderrFd],
    windowsHide: true,
  });
  fs.closeSync(stdoutFd);
  fs.closeSync(stderrFd);

  const spawnError = new Promise<never>((_, reject) => {
    child.once('error', (err) => reject(new Error(`启动 Kds.Api 失败：${err.message}`)));
  });

  try {
    await Promise.race([waitForReady(child), spawnError]);
  } catch (err) {
    try {
      child.kill();
    } catch {
      /* ignore */
    }
    throw err;
  }

  fs.writeFileSync(
    HOST_STATE_FILE,
    JSON.stringify({ pid: child.pid, port: HOST_PORT, dataRoot: DATA_ROOT, startedAt: new Date().toISOString() }, null, 2),
  );
  log(`Kds.Api 就绪：pid=${child.pid} baseURL=${HOST_BASE_URL}（fresh SQLite：${path.join(DATA_ROOT, 'kds.db')}）`);
}
